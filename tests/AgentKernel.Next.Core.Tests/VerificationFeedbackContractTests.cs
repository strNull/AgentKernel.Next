using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationFeedbackContractTests
{
    private static readonly AgentExecutionScope Scope = new("session", "agent");
    private static readonly ExecutionIterationBudgetPolicy LegacyPolicy = new(24, "authorization", "1");
    private static readonly ExecutionVerificationFeedbackPolicy Policy = new("consent", "1", "criteria-authority", "criteria", "1",
        "criteria-content", "verifier", "1", "grant", "1");
    private static readonly AgentProfile Agent = AgentProfile.CreateBasic("agent", "Agent", "System", new(MaxToolIterations: 8));

    [Theory]
    [InlineData("empty", "4F53CDA18C2BAA0C0354BB5F9A3ECBE5ED12AB4D8E11BA873C2F11161202B945")]
    [InlineData("text", "E0B315B1CF2096A7AC22F786F54A2BA2502ECAEF6E0E0427811858F9B7241520")]
    [InlineData("multimodal", "CE3B68DCF0084C7A6D4FA3F0795981DC1DE3FCF68CFDAF50A4336A856C102732")]
    public void ControlChainIdentityPreservesOriginalByteVectors(string variant, string expected)
    {
        // Captured from the private authority method before extraction; fixed IDs/time, no live source reads.
        Assert.Equal(expected, ExecutionVerificationFeedbackRules.ControlChainIdentity(ControlChain(variant)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void ControlChainIdentityIncludesEveryConcretePartPayload(int partIndex)
    {
        GoalContinuityControlSource[] original = ControlChain("multimodal");
        MessagePart[] parts = original[0].UserMessage.Parts.ToArray();
        parts[partIndex] = parts[partIndex] switch
        {
            TextMessagePart text => text with { Text = "changed" },
            ImageMessagePart image => image with { Data = [9] },
            BinaryMessagePart binary => binary with { Data = [9] },
            FileReferenceMessagePart file => file with { Path = "test://changed" },
            StructuredDataMessagePart structured => structured with { Content = "changed" },
            ArtifactMessagePart artifact => artifact with { Artifact = artifact.Artifact with { Uri = "test://changed" } },
            _ => throw new InvalidOperationException()
        };
        GoalContinuityControlSource[] changed = [original[0] with { UserMessage = original[0].UserMessage with { Parts = parts } }];
        Assert.NotEqual(ExecutionVerificationFeedbackRules.ControlChainIdentity(original), ExecutionVerificationFeedbackRules.ControlChainIdentity(changed));
    }

    [Fact]
    public void ControlChainIdentityPreservesCausalOrderAndSourceIdentity()
    {
        GoalContinuityControlSource first = ControlChain("multimodal")[0];
        GoalContinuityControlSource second = first with { RequestId = "resume", RunId = "run-2" };
        string original = ExecutionVerificationFeedbackRules.ControlChainIdentity([first, second]);
        Assert.NotEqual(original, ExecutionVerificationFeedbackRules.ControlChainIdentity([second, first]));
        Assert.NotEqual(original, ExecutionVerificationFeedbackRules.ControlChainIdentity([first, second with { RequestId = "other" }]));
        Assert.NotEqual(original, ExecutionVerificationFeedbackRules.ControlChainIdentity([first, second with { RunId = "other" }]));
        Assert.NotEqual(original, ExecutionVerificationFeedbackRules.ControlChainIdentity([first, second with
        { UserMessage = second.UserMessage with { Parts = second.UserMessage.Parts.Reverse().ToArray() } }]));
        Assert.NotEqual(original, ExecutionVerificationFeedbackRules.ControlChainIdentity([first, second with
        { UserMessage = second.UserMessage with { MessageId = "other" } }]));
    }

    private static GoalContinuityControlSource[] ControlChain(string variant)
    {
        MessagePart[] parts = variant == "multimodal"
            ? [new TextMessagePart("核对 <value>\n"), new ImageMessagePart("image/png", [0, 1, 255], "picture"),
                new BinaryMessagePart("application/octet-stream", [2, 3], "data", "binary"),
                new FileReferenceMessagePart("test://resource", "file"),
                new StructuredDataMessagePart("application/json", "{\"b\":2,\"a\":1}"),
                new ArtifactMessagePart(new("artifact", "test://artifact", "file", "name", "text/plain", 7), "artifact")]
            : [new TextMessagePart("Keep the original goal.")];
        return variant == "empty" ? [] : [new("request", "run", new("message", MessageRole.User, parts, DateTimeOffset.UnixEpoch))];
    }

    [Fact]
    public void AbsentPolicyPreservesOriginalCanonicalBytesAndIdentityVectors()
    {
        // Frozen original field order and identity algorithms, independently encoded before the V2 extension.
        const string original = "{\"MaxTotalIterationSlots\":24,\"AuthorizationSourceRef\":\"authorization\",\"AuthorizationRevision\":\"1\"}";
        Assert.Equal(original, JsonSerializer.Serialize(LegacyPolicy));
        const string originalState = """
            {"Policy":{"MaxTotalIterationSlots":24,"AuthorizationSourceRef":"authorization","AuthorizationRevision":"1"},"PolicyFingerprint":"8b47743403b6182a0c19661729b52abf03f0b11812c49c91a6e87ec0375bf188","RunIterationLimit":8,"Environment":{"AgentProfileIdentity":"profile","Runtime":{"ProviderName":"provider","ModelName":"model","CapabilityIdentity":"capability","ModelConfigurationRevision":"model-v1","RuntimeIdentity":"runtime"},"GoalSourceId":"goal","GoalRevision":"1","BasePermissionPolicyRevision":"permissions","EnvironmentRevision":"environment"},"StorageReadiness":{"StorageIdentity":"isolated","DeploymentEpoch":"epoch","EvidenceRef":"evidence","Kind":2},"Reservations":[{"ReservationId":"start","RunId":"run","AdmissionId":"admission","ActivationId":"activation","AllocatedIterationSlots":8,"SourceKind":0,"SourceRequestId":"start","PredecessorExitReceiptId":null,"RealControl":{"SourceRequestId":"start","SourceRunId":"run","ControlSourceId":"control","ControlRevision":"1","ControlChainIdentity":"chain"},"BoundExecutionVersion":2,"PredecessorObservationFingerprints":[]}],"Schema":"execution-iteration-budget-v1"}
            """;
        Assert.Equal(originalState, JsonSerializer.Serialize(State(LegacyPolicy)));
        Assert.Equal("8b47743403b6182a0c19661729b52abf03f0b11812c49c91a6e87ec0375bf188",
            ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", LegacyPolicy));
        AgentRunRequest run = new("session", null!, "thread", Options: new()
        { GoalContinuity = new(), ExecutionIterationBudget = LegacyPolicy });
        Assert.Equal("sha256:46214469291326048D810BD2DB9FFA862CFCA13C172B76ED028D92777D7D70E9",
            AgentExecutionActivationPayloadIdentity.ForRun(Agent, run));
        Assert.Equal("sha256:F5E9987738C1069A6B7795077C8AF1262D695740B256F65BC964685233A82A92",
            AgentExecutionActivationPayloadIdentity.ForApprovalResume(Agent, new("session", "thread", "approval", ApprovalDecisionKind.Approved)));
        Assert.Equal(3, (int)ExecutionBudgetActivationOrigin.BudgetSegment);
        Assert.Equal(2, (int)ExecutionContinuationIntent.BudgetSegment);
    }

    [Fact]
    public void EveryPolicyFieldChangesBudgetAndRunAndApprovalIdentities()
    {
        ExecutionIterationBudgetPolicy policy = LegacyPolicy with { VerificationFeedbackPolicy = Policy };
        AgentRunRequest run = new("session", null!, "thread", Options: new() { ExecutionIterationBudget = policy });
        ApprovalResumeRequest approval = new("session", "thread", "approval", ApprovalDecisionKind.Approved)
        { VerificationFeedbackPolicy = Policy };
        foreach (PropertyInfo property in typeof(ExecutionVerificationFeedbackPolicy).GetProperties())
        {
            JsonObject changed = JsonSerializer.SerializeToNode(Policy)!.AsObject();
            changed[property.Name] = property.Name == nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification)
                ? JsonSerializer.SerializeToNode(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1)
                : JsonValue.Create("changed");
            ExecutionVerificationFeedbackPolicy mutated = changed.Deserialize<ExecutionVerificationFeedbackPolicy>()!;
            Assert.NotEqual(ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", policy),
                ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", policy with { VerificationFeedbackPolicy = mutated }));
            Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(Agent, run), AgentExecutionActivationPayloadIdentity.ForRun(Agent,
                run with { Options = run.Options! with { ExecutionIterationBudget = policy with { VerificationFeedbackPolicy = mutated } } }));
            Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForApprovalResume(Agent, approval),
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(Agent, approval with { VerificationFeedbackPolicy = mutated }));
        }
    }

    [Fact]
    public void OriginalTwoParameterClrSignaturesRemainCallableWithGoldenIdentities()
    {
        MethodInfo? forRun = typeof(AgentExecutionActivationPayloadIdentity).GetMethod("ForRun",
            BindingFlags.Public | BindingFlags.Static, binder: null,
            types: [typeof(AgentProfile), typeof(AgentRunRequest)], modifiers: null);
        MethodInfo? forApproval = typeof(AgentExecutionActivationPayloadIdentity).GetMethod("ForApprovalResume",
            BindingFlags.Public | BindingFlags.Static, binder: null,
            types: [typeof(AgentProfile), typeof(ApprovalResumeRequest)], modifiers: null);
        Assert.NotNull(forRun);
        Assert.NotNull(forApproval);
        AgentRunRequest run = new("session", null!, "thread", Options: new()
        { GoalContinuity = new(), ExecutionIterationBudget = LegacyPolicy });
        ApprovalResumeRequest approval = new("session", "thread", "approval", ApprovalDecisionKind.Approved);
        Assert.Equal("sha256:46214469291326048D810BD2DB9FFA862CFCA13C172B76ED028D92777D7D70E9",
            Assert.IsType<string>(forRun.Invoke(null, [Agent, run])));
        Assert.Equal("sha256:F5E9987738C1069A6B7795077C8AF1262D695740B256F65BC964685233A82A92",
            Assert.IsType<string>(forApproval.Invoke(null, [Agent, approval])));
    }

    [Fact]
    public void StrictBudgetV1RejectsExtensionAndV2RequiresCompletePolicy()
    {
        ExecutionIterationBudgetState legacy = State(LegacyPolicy);
        string original = JsonSerializer.Serialize(legacy);
        Assert.DoesNotContain("VerificationFeedbackPolicy", original);
        Assert.Equal(original, JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionIterationBudgetState>(original)));
        JsonObject promoted = JsonNode.Parse(original)!.AsObject();
        promoted["Policy"]!["VerificationFeedbackPolicy"] = JsonSerializer.SerializeToNode(Policy);
        Assert.Throws<JsonException>(() => promoted.Deserialize<ExecutionIterationBudgetState>());
        promoted["Schema"] = ExecutionVerificationFeedbackRules.StateSchema;
        Assert.IsType<ExecutionIterationBudgetState>(promoted.Deserialize<ExecutionIterationBudgetState>());
        promoted["Policy"]!["VerificationFeedbackPolicy"]!.AsObject().Remove("ObservationGrantRevision");
        Assert.Throws<JsonException>(() => promoted.Deserialize<ExecutionIterationBudgetState>());
        promoted["Policy"]!.AsObject().Remove("VerificationFeedbackPolicy");
        Assert.Throws<JsonException>(() => promoted.Deserialize<ExecutionIterationBudgetState>());
    }

    [Fact]
    public void FeedbackCodecRejectsMissingDuplicateUnknownOrChangedManifest()
    {
        ExecutionVerificationFeedback feedback = Feedback();
        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback));
        string json = JsonSerializer.Serialize(feedback);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json)));
        const string member = "\"ProducerRevision\":\"1\"";
        Assert.Contains(member, json);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(json.Replace(member, member + "," + member)));
        JsonObject node = JsonNode.Parse(json)!.AsObject();
        node["Manifest"]!["Evidence"]![0]!["UnknownAuthority"] = "value";
        Assert.Throws<JsonException>(() => node.Deserialize<ExecutionVerificationFeedback>());
        node = JsonNode.Parse(json)!.AsObject();
        node["Manifest"]!["Evidence"]![0]!.AsObject().Remove("CausalCoverageIdentity");
        Assert.Throws<JsonException>(() => node.Deserialize<ExecutionVerificationFeedback>());
        node = JsonNode.Parse(json)!.AsObject();
        node["Manifest"]!["Evidence"]![0]!["SourceVersion"] = "later";
        Assert.Throws<JsonException>(() => node.Deserialize<ExecutionVerificationFeedback>());
    }

    [Fact]
    public void CrossScopeEvidenceAndOversizedProjectionAreRejected()
    {
        ExecutionVerificationFeedback original = Feedback();
        ExecutionVerificationEvidenceManifest manifest = original.Manifest with
        { Evidence = [original.Manifest.Evidence[0] with { Scope = new("foreign", "agent") }] };
        manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(original with { Manifest = manifest }));
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(original with { GapSummary = new string('x', 4097) }));
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(original with { VerificationRef = original.VerificationRef with { Authority = "untrusted" } }));
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(original with { Manifest = original.Manifest with { Evidence = [] } }));
    }

    [Fact]
    public void ActualToolExecutionReferenceNeedsNoInventedModelInvocationLink()
    {
        ToolExecutionPreparation preparation = new(ToolExecutionIdentity.Create("thread", "run", 1, 0, null),
            ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId, "run", 1, 0,
            "read-target", "provider-call", "{}", DateTimeOffset.UnixEpoch);
        ExecutionVerificationFeedback original = Feedback();
        ExecutionVerificationFeedback feedback = WithEvidence(original, original.Manifest.Evidence[0] with
        { ToolExecutionId = preparation.ExecutionId, InvocationId = null });

        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback));
        ExecutionVerificationFeedback restored = JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(feedback))!;
        Assert.Equal(preparation.ExecutionId, restored.Manifest.Evidence[0].ToolExecutionId);
        Assert.Null(restored.Manifest.Evidence[0].InvocationId);
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback with { Schema = "unknown-feedback-schema" }));
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback with
        { VerificationRef = feedback.VerificationRef with { Schema = "unknown-reference-schema" } }));
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(WithEvidence(feedback,
            feedback.Manifest.Evidence[0] with { Scope = new("foreign", Scope.AgentId) })));
    }

    [Theory]
    [InlineData("InvocationId", "")]
    [InlineData("InvocationId", " ")]
    [InlineData("ToolExecutionId", "")]
    [InlineData("ToolExecutionId", " ")]
    [InlineData("ApprovalId", "")]
    [InlineData("ApprovalId", " ")]
    public void OptionalEvidenceReferencesRejectSuppliedBlankIdentity(string member, string value)
    {
        ExecutionVerificationFeedback original = Feedback();
        ExecutionVerificationEvidenceReference evidence = original.Manifest.Evidence[0];
        evidence = member switch
        {
            "InvocationId" => evidence with { InvocationId = value },
            "ToolExecutionId" => evidence with { ToolExecutionId = value },
            _ => evidence with { ApprovalId = value }
        };
        ExecutionVerificationFeedback feedback = WithEvidence(original, evidence);
        Assert.False(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(feedback)));
    }

    [Fact]
    public void SameSemanticGapCannotBuyAnotherRunByChangingRecordIdentity()
    {
        ExecutionVerificationFeedback original = Feedback();
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        AgentExecutionSnapshot empty = new(new("execution", 10, "goal", "thread", null,
            AgentExecutionLifecycleState.Active, now, now), Scope, AgentExecutionReferences.Empty);
        Assert.True(ExecutionVerificationFeedbackRules.HasNovelFeedback(empty, original));
        AgentExecutionSnapshot used = empty with { Continuations = [new("feedback", Scope, "execution", 9, "exit", "fingerprint",
            ExecutionVerificationFeedbackRules.ContinuationSchema, ExecutionContinuationIntent.VerificationFeedback,
            new("next-admission", "next-activation", "next-run"), 10, now) { VerificationFeedback = original }] };
        ExecutionVerificationFeedback sameGap = original with { VerificationRef = original.VerificationRef with { Id = "new-record" }, GapSummary = "same mismatch" };
        Assert.NotEqual(ExecutionVerificationFeedbackRules.FeedbackIdentity(original), ExecutionVerificationFeedbackRules.FeedbackIdentity(sameGap));
        Assert.False(ExecutionVerificationFeedbackRules.HasNovelFeedback(used, sameGap));
        Assert.True(ExecutionVerificationFeedbackRules.HasNovelFeedback(used, sameGap with { ObservationIdentity = "actually-changed" }));
    }

    [Fact]
    public void FeedbackAndPreparedContextBindFullOriginalPayload()
    {
        ExecutionVerificationFeedback feedback = Feedback();
        ExecutionVerificationFeedbackRef reference = ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
        AgentRunRequest run = new("session", null!, "thread", Options: new() { VerificationFeedbackRef = reference });
        Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(Agent, run), AgentExecutionActivationPayloadIdentity.ForRun(Agent,
            run with { Options = run.Options! with { VerificationFeedbackRef = reference with { CanonicalFeedbackIdentity = "changed" } } }));
        AgentExecutionTerminalizationRequest terminal = new(Scope, "execution", "host-request", 9, "exit",
            new(AgentExecutionTerminalOutcome.Succeeded, "goal", feedback.VerificationRef, "satisfied"));
        PreparedTerminalizationAuthorizationContext context = new(new("host-operation", "binding-generation", feedback, terminal));
        Assert.NotEqual(context.ContextIdentity, (context with { Outcome = context.Outcome with { HostBindingIdentity = "new-generation" } }).ContextIdentity);
        Assert.NotEqual(context.ContextIdentity, (context with { Outcome = context.Outcome with { Request = terminal with
        { HostVerdict = terminal.HostVerdict with { ReasonCode = "changed" } } } }).ContextIdentity);
    }

    private static ExecutionVerificationFeedback Feedback()
    {
        ExecutionVerificationRequest request = new(Scope, "execution", "start", 9, "exit", "policy", Policy, "control", "run", "admission", "activation", 5, "entry");
        ExecutionVerificationEvidenceManifest manifest = new(request.VerificationRequestId, "", ExecutionVerificationFeedbackRules.CriteriaIdentity(Policy), "control",
            [new("producer", "observation", "1", Scope, "execution", "run", "target", "source-v1", "content", "coverage", "grant", "1")]);
        manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
        return new(request, ExecutionVerificationConclusion.NotSatisfied, new("verifier", "verification", "1", "record-content"), manifest, "semantic-observation", "Expected value differs.");
    }

    private static ExecutionVerificationFeedback WithEvidence(ExecutionVerificationFeedback feedback, ExecutionVerificationEvidenceReference evidence)
    {
        ExecutionVerificationEvidenceManifest manifest = feedback.Manifest with { Evidence = [evidence] };
        return feedback with { Manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) } };
    }

    private static ExecutionIterationBudgetState State(ExecutionIterationBudgetPolicy policy) => new(policy,
        ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", policy), 8,
        new("profile", new("provider", "model", "capability", "model-v1", "runtime"), "goal", "1", "permissions", "environment"),
        new("isolated", "epoch", "evidence", ExecutionBudgetWriterReadinessKind.IsolatedNewStore),
        [new("start", "run", "admission", "activation", 8, ExecutionBudgetActivationOrigin.InitialStart, "start", null,
            new("start", "run", "control", "1", "chain"), 2)]) { Schema = ExecutionIterationBudgetRules.GetStateSchema(policy) };
}
