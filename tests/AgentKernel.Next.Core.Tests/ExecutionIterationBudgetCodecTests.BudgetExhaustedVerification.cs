using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class ExecutionIterationBudgetCodecTests
{
    private const string LegacyVerificationPolicyJson = "{\"AuthorizationRef\":\"verification\",\"AuthorizationRevision\":\"v1\",\"CriteriaAuthority\":\"host\",\"CriteriaId\":\"criteria\",\"CriteriaRevision\":\"v1\",\"CriteriaContentIdentity\":\"criteria-hash\",\"VerifierAuthority\":\"verifier\",\"VerifierRevision\":\"v1\",\"ObservationGrantRef\":\"observations\",\"ObservationGrantRevision\":\"v1\"}";

    [Fact]
    public void TerminalVerification_AbsentOrNullPolicyPreservesLegacyBytesAndIdentity()
    {
        ExecutionVerificationFeedbackPolicy explicitNull = FeedbackPolicy with { BudgetExhaustedVerification = null };
        Assert.Equal(LegacyVerificationPolicyJson, JsonSerializer.Serialize(FeedbackPolicy));
        Assert.Equal(LegacyVerificationPolicyJson, JsonSerializer.Serialize(explicitNull));
        Assert.Equal("5c0b8d5ba8259b6a480a8ee6b58ac6b8d302761e147ea459b62e47cbcf02509c",
            ExecutionVerificationFeedbackRules.PolicyIdentity(explicitNull));
        Assert.True(ExecutionVerificationFeedbackRules.ValidatePolicy(explicitNull));
        Assert.Equal(FeedbackPolicy, JsonSerializer.Deserialize<ExecutionVerificationFeedbackPolicy>(LegacyVerificationPolicyJson));
        foreach (string codec in new[] { "budget", "advice", "feedback" })
        {
            string absent = TerminalVerificationJson(codec, FeedbackPolicy);
            Assert.DoesNotContain("BudgetExhaustedVerification", absent);
            Assert.Equal(absent, TerminalVerificationJson(codec, explicitNull));
            Assert.Equal(absent, RoundTripTerminalVerification(codec, absent));
        }
    }

    [Fact]
    public void TerminalVerification_OptInChangesAuthorizationAndRequestIdentitiesWithoutChangingCriteria()
    {
        ExecutionVerificationFeedbackPolicy optedIn = TerminalVerificationPolicy();
        Assert.True(ExecutionVerificationFeedbackRules.ValidatePolicy(optedIn));
        Assert.NotEqual(ExecutionVerificationFeedbackRules.PolicyIdentity(FeedbackPolicy), ExecutionVerificationFeedbackRules.PolicyIdentity(optedIn));
        Assert.Equal(ExecutionVerificationFeedbackRules.CriteriaIdentity(FeedbackPolicy), ExecutionVerificationFeedbackRules.CriteriaIdentity(optedIn));
        ExecutionVerificationFeedback legacy = TerminalVerificationFeedback(FeedbackPolicy);
        ExecutionVerificationFeedback enabled = TerminalVerificationFeedback(optedIn);
        Assert.NotEqual(legacy.Request.VerificationRequestId, enabled.Request.VerificationRequestId);
        Assert.NotEqual(ExecutionVerificationFeedbackRules.FeedbackIdentity(legacy), ExecutionVerificationFeedbackRules.FeedbackIdentity(enabled));
        Assert.NotEqual(EnrolledSnapshot(TerminalVerificationBudget(FeedbackPolicy, false)).IterationBudget!.PolicyFingerprint,
            EnrolledSnapshot(TerminalVerificationBudget(optedIn, false)).IterationBudget!.PolicyFingerprint);
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("advice")]
    [InlineData("feedback")]
    public void TerminalVerification_ValidOptInRoundTripsExistingOuterSchemas(string codec)
    {
        string json = TerminalVerificationJson(codec, TerminalVerificationPolicy());
        Assert.Contains(ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema, json);
        Assert.Equal(json, RoundTripTerminalVerification(codec, json));
        string expectedOuterSchema = codec switch
        {
            "budget" => ExecutionVerificationFeedbackRules.StateSchema,
            "advice" => ExecutionIterationBudgetRules.AdviceStateSchema,
            _ => ExecutionVerificationFeedbackRules.FeedbackSchema
        };
        Assert.Equal(expectedOuterSchema, JsonNode.Parse(json)!["Schema"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("advice")]
    [InlineData("feedback")]
    public void TerminalVerification_StrictCodecsRejectNullUnknownMissingAndDuplicateMembers(string codec)
    {
        string json = TerminalVerificationJson(codec, TerminalVerificationPolicy());
        foreach (string corruption in new[] { "null", "missing-schema", "unknown-schema", "null-schema", "unknown-member", "wrong-case" })
        {
            JsonObject node = JsonNode.Parse(json)!.AsObject();
            JsonObject policy = TerminalVerificationPolicyNode(codec, node);
            JsonObject mode = policy[nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification)]!.AsObject();
            switch (corruption)
            {
                case "null": policy[nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification)] = null; break;
                case "missing-schema": mode.Remove("Schema"); break;
                case "unknown-schema": mode["Schema"] = "future-mode"; break;
                case "null-schema": mode["Schema"] = null; break;
                case "unknown-member": mode["AllowContinuation"] = true; break;
                case "wrong-case": mode["schema"] = mode["Schema"]!.DeepClone(); mode.Remove("Schema"); break;
            }
            Assert.Throws<JsonException>(() => RoundTripTerminalVerification(codec, node.ToJsonString()));
        }
        string schemaMember = "\"Schema\":\"" + ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema + "\"";
        string modeMember = "\"BudgetExhaustedVerification\":{" + schemaMember + "}";
        Assert.Contains(modeMember, json);
        Assert.Throws<JsonException>(() => RoundTripTerminalVerification(codec, json.Replace(modeMember, modeMember + "," + modeMember, StringComparison.Ordinal)));
        Assert.Throws<JsonException>(() => RoundTripTerminalVerification(codec, json.Replace(schemaMember, schemaMember + "," + schemaMember, StringComparison.Ordinal)));
    }

    [Fact]
    public void TerminalVerification_StrippedPolicyCannotRetainOriginalAuthorityIdentities()
    {
        string feedbackJson = TerminalVerificationJson("feedback", TerminalVerificationPolicy());
        JsonObject feedback = JsonNode.Parse(feedbackJson)!.AsObject();
        Assert.True(TerminalVerificationPolicyNode("feedback", feedback).Remove(nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification)));
        Assert.Throws<JsonException>(() => RoundTripTerminalVerification("feedback", feedback.ToJsonString()));

        AgentExecutionSnapshot snapshot = EnrolledSnapshot(TerminalVerificationBudget(TerminalVerificationPolicy(), false));
        ExecutionIterationBudgetState state = snapshot.IterationBudget!;
        AgentExecutionSnapshot stripped = snapshot with
        {
            IterationBudget = state with { Policy = state.Policy with { VerificationFeedbackPolicy = FeedbackPolicy } }
        };
        // A standalone state codec has no execution/start scope to recompute the fingerprint.
        // Aggregate validation owns that comparison against the immutable original Start.
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(stripped));
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(stripped with
        {
            IterationBudget = stripped.IterationBudget! with
            {
                PolicyFingerprint = ExecutionIterationBudgetRules.PolicyFingerprint(snapshot.Scope,
                    snapshot.Record.AgentExecutionId, snapshot.Start!.RequestId, stripped.IterationBudget.Policy)
            }
        }));
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("advice")]
    [InlineData("feedback")]
    public void TerminalVerification_FrozenPriorPolicyReaderRejectsNewMember(string codec)
    {
        JsonSerializerOptions oldStrictOptions = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        string oldPolicy = TerminalVerificationPolicyNode(codec,
            JsonNode.Parse(TerminalVerificationJson(codec, FeedbackPolicy))!.AsObject()).ToJsonString();
        Assert.NotNull(JsonSerializer.Deserialize<PriorVerificationPolicy>(oldPolicy, oldStrictOptions));
        string newPolicy = TerminalVerificationPolicyNode(codec,
            JsonNode.Parse(TerminalVerificationJson(codec, TerminalVerificationPolicy()))!.AsObject()).ToJsonString();
        // Frozen ten-member policy shape shared by the prior strict state and feedback readers.
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PriorVerificationPolicy>(newPolicy, oldStrictOptions));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("budget-exhausted-terminal-verification-v2")]
    public void TerminalVerification_UnknownModeNeverBecomesLegacyPolicy(string? schema)
    {
        ExecutionVerificationFeedbackPolicy invalid = FeedbackPolicy with { BudgetExhaustedVerification = new(schema!) };
        Assert.False(ExecutionVerificationFeedbackRules.ValidatePolicy(invalid));
    }

    [Fact]
    public void TerminalVerification_NewDispositionIsAppendedWithoutChangingPriorOrdinals()
    {
        ExecutionVerificationAdvanceDisposition[] previous =
        [
            ExecutionVerificationAdvanceDisposition.JobSubmitted, ExecutionVerificationAdvanceDisposition.Succeeded,
            ExecutionVerificationAdvanceDisposition.Indeterminate, ExecutionVerificationAdvanceDisposition.NotOptedIn,
            ExecutionVerificationAdvanceDisposition.IneligibleBoundary, ExecutionVerificationAdvanceDisposition.BudgetLimitReached,
            ExecutionVerificationAdvanceDisposition.NoProgress, ExecutionVerificationAdvanceDisposition.AuthorizationDenied,
            ExecutionVerificationAdvanceDisposition.NeedReconciliation, ExecutionVerificationAdvanceDisposition.Conflict,
            ExecutionVerificationAdvanceDisposition.Unknown
        ];
        Assert.Equal(Enumerable.Range(0, 11), previous.Select(value => (int)value));
        Assert.Equal(11, (int)ExecutionVerificationAdvanceDisposition.NotSatisfied);
    }

    private static ExecutionVerificationFeedbackPolicy TerminalVerificationPolicy() => FeedbackPolicy with
    { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1 };

    private static ExecutionIterationBudgetPolicy TerminalVerificationBudget(ExecutionVerificationFeedbackPolicy policy, bool advice) =>
        new(24, "initial-admission", "authorization-v1")
        { VerificationFeedbackPolicy = policy, EvaluationAdvicePolicy = advice ? AdvicePolicy : null };

    private static string TerminalVerificationJson(string codec, ExecutionVerificationFeedbackPolicy policy) => codec == "feedback"
        ? JsonSerializer.Serialize(TerminalVerificationFeedback(policy))
        : JsonSerializer.Serialize(EnrolledSnapshot(TerminalVerificationBudget(policy, codec == "advice")).IterationBudget,
            codec == "advice" ? DurableAdviceOptions : null);

    private static string RoundTripTerminalVerification(string codec, string json) => codec == "feedback"
        ? JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json))
        : JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionIterationBudgetState>(json,
            codec == "advice" ? DurableAdviceOptions : null), codec == "advice" ? DurableAdviceOptions : null);

    private static JsonObject TerminalVerificationPolicyNode(string codec, JsonObject root) => codec == "feedback"
        ? root["Request"]!["Policy"]!.AsObject()
        : root["Policy"]!["VerificationFeedbackPolicy"]!.AsObject();

    private static ExecutionVerificationFeedback TerminalVerificationFeedback(ExecutionVerificationFeedbackPolicy policy)
    {
        AgentExecutionScope scope = new("codec-session", "codec-agent");
        ExecutionVerificationRequest request = new(scope, "execution", "start", 9, "exit", "policy", policy, "control", "run", "admission", "activation", 5, "entry");
        ExecutionVerificationEvidenceManifest manifest = new(request.VerificationRequestId, "", ExecutionVerificationFeedbackRules.CriteriaIdentity(policy), "control",
            [new("producer", "observation", "1", scope, "execution", "run", "target", "source-v1", "content", "coverage", "observations", "v1")]);
        manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
        return new(request, ExecutionVerificationConclusion.Satisfied, new("verifier", "verification", "v1", "record-content"), manifest, "semantic-observation", "");
    }

    // Captured from the policy contract before the terminal-only opt-in existed.
    private sealed record PriorVerificationPolicy(string AuthorizationRef, string AuthorizationRevision,
        string CriteriaAuthority, string CriteriaId, string CriteriaRevision, string CriteriaContentIdentity,
        string VerifierAuthority, string VerifierRevision, string ObservationGrantRef, string ObservationGrantRevision);
}
