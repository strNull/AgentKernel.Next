using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerifiedContinuationContractTests
{
    private const string LegacyPolicyJson = "{\"AuthorizationRef\":\"verification\",\"AuthorizationRevision\":\"v1\",\"CriteriaAuthority\":\"host\",\"CriteriaId\":\"criteria\",\"CriteriaRevision\":\"v1\",\"CriteriaContentIdentity\":\"criteria-hash\",\"VerifierAuthority\":\"verifier\",\"VerifierRevision\":\"v1\",\"ObservationGrantRef\":\"observations\",\"ObservationGrantRevision\":\"v1\"}";
    private static readonly AgentExecutionScope Scope = new("session", "agent");
    private static readonly ExecutionVerificationFeedbackPolicy LegacyPolicy = new("verification", "v1", "host", "criteria",
        "v1", "criteria-hash", "verifier", "v1", "observations", "v1");

    [Fact]
    public void LegacyPolicyBytesAndIdentityRemainFrozen()
    {
        Assert.Equal("budget-exhausted-terminal-verification-v1", ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema);
        Assert.Equal(ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema,
            ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1.Schema);
        Assert.Equal(LegacyPolicyJson, JsonSerializer.Serialize(LegacyPolicy));
        Assert.Equal("5c0b8d5ba8259b6a480a8ee6b58ac6b8d302761e147ea459b62e47cbcf02509c",
            ExecutionVerificationFeedbackRules.PolicyIdentity(LegacyPolicy));
        Assert.Equal(LegacyPolicyJson[..^1] + ",\"BudgetExhaustedVerification\":{\"Schema\":\"budget-exhausted-terminal-verification-v1\"}}",
            JsonSerializer.Serialize(Policy(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbsentReadinessPreservesLegacyFeedbackWireShapeAndHash(bool terminalOnly)
    {
        ExecutionVerificationFeedback feedback = Feedback(terminalOnly
            ? Policy(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1) : LegacyPolicy);
        // The former seven-member wire envelope, in its original serialization order.
        string original = JsonSerializer.Serialize(new PriorWireFeedback(feedback.Request, feedback.Conclusion,
            feedback.VerificationRef, feedback.Manifest, feedback.ObservationIdentity, feedback.GapSummary, feedback.Schema));
        Assert.DoesNotContain("ContinuationReadiness", original);
        Assert.Equal(original, JsonSerializer.Serialize(feedback));
        ExecutionVerificationFeedback restored = JsonSerializer.Deserialize<ExecutionVerificationFeedback>(original)!;
        Assert.Null(restored.ContinuationReadiness);
        Assert.Equal(original, JsonSerializer.Serialize(restored));
        Assert.Equal(original, JsonSerializer.Serialize(feedback with { ContinuationReadiness = null }));
        Assert.Equal(ExecutionVerificationFeedbackRules.FeedbackIdentity(feedback),
            ExecutionVerificationFeedbackRules.FeedbackIdentity(restored));
    }

    [Fact]
    public void NewPolicyChangesStartAndVerificationIdentitiesWithoutChangingCriteriaOrOuterSchemas()
    {
        ExecutionVerificationFeedbackPolicy terminalOnly = Policy(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1);
        ExecutionVerificationFeedbackPolicy enabled = Policy(ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1);
        Assert.Equal("budget-exhausted-verify-then-continue-v1", enabled.BudgetExhaustedVerification!.Schema);
        Assert.True(ExecutionVerificationFeedbackRules.ValidatePolicy(enabled));
        ExecutionIterationBudgetPolicy previousBudget = new(24, "authorization", "1") { VerificationFeedbackPolicy = terminalOnly };
        ExecutionIterationBudgetPolicy enabledBudget = previousBudget with { VerificationFeedbackPolicy = enabled };
        AgentProfile agent = AgentProfile.CreateBasic("agent", "Agent", "System", new(MaxToolIterations: 8));
        AgentRunRequest previousRun = new("session", null!, "thread", Options: new() { ExecutionIterationBudget = previousBudget });
        Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(agent, previousRun),
            AgentExecutionActivationPayloadIdentity.ForRun(agent,
                previousRun with { Options = previousRun.Options! with { ExecutionIterationBudget = enabledBudget } }));
        Assert.NotEqual(ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", previousBudget),
            ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", enabledBudget));
        Assert.NotEqual(ExecutionVerificationFeedbackRules.PolicyIdentity(terminalOnly), ExecutionVerificationFeedbackRules.PolicyIdentity(enabled));
        Assert.NotEqual(Feedback(terminalOnly).Request.VerificationRequestId, Feedback(enabled).Request.VerificationRequestId);
        Assert.Equal(ExecutionVerificationFeedbackRules.CriteriaIdentity(terminalOnly), ExecutionVerificationFeedbackRules.CriteriaIdentity(enabled));
        Assert.Equal(ExecutionVerificationFeedbackRules.StartSchema, ExecutionIterationBudgetRules.GetStartSchema(enabledBudget));
        Assert.Equal(ExecutionVerificationFeedbackRules.StateSchema, ExecutionIterationBudgetRules.GetStateSchema(enabledBudget));
        Assert.Equal(ExecutionVerificationFeedbackRules.FeedbackSchema, Feedback(enabled).Schema);
    }

    [Fact]
    public void PositiveReadinessRoundTripsAndChangesOnlyFeedbackIdentity()
    {
        ExecutionVerificationFeedback absent = Feedback(Policy(ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1));
        ExecutionVerificationFeedback ready = absent with
        { ContinuationReadiness = ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue };
        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(absent));
        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(ready));
        Assert.Equal(absent.Request.VerificationRequestId, ready.Request.VerificationRequestId);
        Assert.Equal(absent.Manifest.ManifestIdentity, ready.Manifest.ManifestIdentity);
        Assert.NotEqual(ExecutionVerificationFeedbackRules.FeedbackIdentity(absent), ExecutionVerificationFeedbackRules.FeedbackIdentity(ready));
        string json = JsonSerializer.Serialize(ready);
        Assert.Contains("\"ContinuationReadiness\":1", json);
        ExecutionVerificationFeedback restored = JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json)!;
        Assert.Equal(ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue, restored.ContinuationReadiness);
        Assert.Equal(json, JsonSerializer.Serialize(restored));
        Assert.Equal(ExecutionVerificationFeedbackRules.FeedbackIdentity(ready), ExecutionVerificationFeedbackRules.FeedbackIdentity(restored));
    }

    [Theory]
    [InlineData(ExecutionVerificationConclusion.Satisfied)]
    [InlineData(ExecutionVerificationConclusion.Indeterminate)]
    public void ReadinessCannotConvertAnotherConclusionIntoContinuation(ExecutionVerificationConclusion conclusion)
    {
        ExecutionVerificationFeedback invalid = ReadyFeedback() with { Conclusion = conclusion };
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(invalid));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(invalid)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadinessCannotUpgradeLegacyOrTerminalOnlyPolicy(bool terminalOnly)
    {
        ExecutionVerificationFeedback invalid = Feedback(terminalOnly
            ? Policy(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1) : LegacyPolicy) with
        { ContinuationReadiness = ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue };
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(invalid));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(invalid)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void UnsupportedReadinessValuesAreNeverAnAffirmation(int value)
    {
        ExecutionVerificationFeedback invalid = ReadyFeedback() with { ContinuationReadiness = (ExecutionVerificationContinuationReadiness)value };
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(invalid));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(invalid)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"SameStageIncompleteCanContinue\"")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void StrictFeedbackCodecRejectsMalformedAndExplicitNullReadiness(string value)
    {
        // Absence is compatible. Explicit JSON null is corrupt, as for other optional authority members.
        string json = JsonSerializer.Serialize(ReadyFeedback()).Replace("\"ContinuationReadiness\":1",
            "\"ContinuationReadiness\":" + value, StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json));
    }

    [Fact]
    public void StrictFeedbackCodecRejectsDuplicateUnknownAndWrongCaseReadiness()
    {
        string json = JsonSerializer.Serialize(ReadyFeedback());
        const string marker = "\"ContinuationReadiness\":1";
        foreach (string replacement in new[] { marker + "," + marker, marker + ",\"AllowContinuation\":true", "\"continuationReadiness\":1" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json.Replace(marker, replacement, StringComparison.Ordinal)));
    }

    [Fact]
    public void ReadinessCannotSurviveStrippedOrUnknownPolicyOrRequestIdentity()
    {
        string json = JsonSerializer.Serialize(ReadyFeedback());
        foreach (string corruption in new[] { "strip-policy", "unknown-policy", "request-identity" })
        {
            JsonObject node = JsonNode.Parse(json)!.AsObject();
            JsonObject request = node["Request"]!.AsObject();
            if (corruption == "strip-policy") request["Policy"]!.AsObject().Remove("BudgetExhaustedVerification");
            else if (corruption == "unknown-policy") request["Policy"]!["BudgetExhaustedVerification"]!["Schema"] = "future-mode";
            else request["VerificationRequestId"] = "different-request";
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(node.ToJsonString()));
        }
    }

    [Fact]
    public void PriorStrictEnvelopeReaderRejectsNewReadinessInsteadOfDroppingItsMeaning()
    {
        JsonSerializerOptions oldOptions = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        Assert.NotNull(JsonSerializer.Deserialize<PriorWireFeedback>(JsonSerializer.Serialize(Feedback(LegacyPolicy)), oldOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PriorWireFeedback>(JsonSerializer.Serialize(ReadyFeedback()), oldOptions));
    }

    [Fact]
    public void NewPolicyRoundTripsExistingStrictBudgetStateCodec()
    {
        ExecutionIterationBudgetPolicy policy = new(24, "authorization", "1")
        { VerificationFeedbackPolicy = Policy(ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1) };
        ExecutionIterationBudgetState state = new(policy,
            ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", policy), 8,
            new("profile", new("provider", "model", "capability", "model-v1", "runtime"), "goal", "1", "permissions", "environment"),
            new("isolated", "epoch", "evidence", ExecutionBudgetWriterReadinessKind.IsolatedNewStore),
            [new("start", "run", "admission", "activation", 8, ExecutionBudgetActivationOrigin.InitialStart, "start", null,
                new("start", "run", "control", "1", "chain"), 2)])
        { Schema = ExecutionIterationBudgetRules.GetStateSchema(policy) };
        string json = JsonSerializer.Serialize(state);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionIterationBudgetState>(json)));
    }

    private static ExecutionVerificationFeedbackPolicy Policy(ExecutionBudgetExhaustedVerificationPolicy policy) =>
        LegacyPolicy with { BudgetExhaustedVerification = policy };

    private static ExecutionVerificationFeedback ReadyFeedback() =>
        Feedback(Policy(ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1)) with
        { ContinuationReadiness = ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue };

    private static ExecutionVerificationFeedback Feedback(ExecutionVerificationFeedbackPolicy policy)
    {
        ExecutionVerificationRequest request = new(Scope, "execution", "start", 9, "exit", "policy", policy, "control", "run", "admission", "activation", 5, "entry");
        ExecutionVerificationEvidenceManifest manifest = new(request.VerificationRequestId, "", ExecutionVerificationFeedbackRules.CriteriaIdentity(policy), "control",
            [new("producer", "observation", "1", Scope, "execution", "run", "target", "source-v1", "content", "coverage", "observations", "v1")]);
        manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
        return new(request, ExecutionVerificationConclusion.NotSatisfied, new("verifier", "verification", "v1", "record-content"), manifest, "semantic-observation", "Stored result differs.");
    }

    // Captured seven-member wire shape before ContinuationReadiness was introduced.
    private sealed record PriorWireFeedback(ExecutionVerificationRequest Request, ExecutionVerificationConclusion Conclusion,
        AgentExecutionVerificationReference VerificationRef, ExecutionVerificationEvidenceManifest Manifest,
        string ObservationIdentity, string GapSummary, string Schema);
}
