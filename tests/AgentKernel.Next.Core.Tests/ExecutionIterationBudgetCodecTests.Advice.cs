using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class ExecutionIterationBudgetCodecTests
{
    private static readonly ExecutionEvaluationAdvicePolicy AdvicePolicy = new(
        "evidence-advice", "v1", "evaluate-frozen-evidence", "synthetic", "consent", "v1");
    private static readonly ExecutionVerificationFeedbackPolicy FeedbackPolicy = new(
        "verification", "v1", "host", "criteria", "v1", "criteria-hash", "verifier", "v1", "observations", "v1");
    private static readonly JsonSerializerOptions DurableAdviceOptions = new()
    { Converters = { new ExecutionIterationBudgetStateConverter(true) } };

    private static ExecutionIterationBudgetPolicy EnrolledAdvicePolicy(int total = 24) =>
        new(total, "initial-admission", "authorization-v1")
        { VerificationFeedbackPolicy = FeedbackPolicy, EvaluationAdvicePolicy = AdvicePolicy };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdviceStartEnrollment_RequiresProducerConfigurationInAuthority(bool configured)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(
            configureBudget: policy => policy with { EvaluationAdvicePolicy = AdvicePolicy });
        ExecutionBudgetAuthority authority = new((IAgentExecutionIterationBudgetStore)f.Store,
            (IAgentRunJobStore)f.Store, (IToolExecutionStateStore)f.Store, f.Host, f.Host,
            f.Model, f.RuntimeBinding, f.Readiness, f.Host, f.Host,
            verificationJointAuthorityAvailable: true, evaluationAdviceConfigured: configured);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Task<ExecutionBudgetBinding?> Bind() => authority.BindStartAsync(before, f.Start,
            new("admission", "activation", "run"), "fingerprint", default);
        if (configured)
            Assert.NotNull(await Bind());
        else
            await Assert.ThrowsAsync<InvalidOperationException>(Bind);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(before.Record, after.Record);
        Assert.Null(after.Start);
        Assert.Null(after.IterationBudget);
        Assert.Empty(await f.JobsAsync());
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task AdviceStartEnrollment_WithoutProducerRegistration_CannotCreateDurableStart()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(
            configureBudget: policy => policy with { EvaluationAdvicePolicy = AdvicePolicy });
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionStartResult result = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(before.Record, after.Record);
        Assert.Null(after.Start);
        Assert.Null(after.IterationBudget);
        Assert.Empty(await f.JobsAsync());
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public void AdviceReservation_IsInsideOriginalTotal_24By8HasTwoWholeRunSegments()
    {
        var snapshot = EnrolledSnapshot(EnrolledAdvicePolicy());
        var initial = snapshot.IterationBudget!;
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(initial));
        Assert.Equal(ExecutionEvaluationAdviceRecord.Unused, initial.EvaluationAdviceSlot);
        Assert.Equal(ExecutionIterationBudgetRules.AdviceStartSchema, snapshot.Start!.Schema);
        Assert.Equal(ExecutionIterationBudgetRules.AdviceStateSchema, initial.Schema);
        var first = initial.Reservations[0];
        ExecutionRunBudgetReservation Next(int i) => first with
        {
            ReservationId = $"next-{i}", SourceRequestId = $"next-{i}",
            RunId = $"run-{i}", AdmissionId = $"admission-{i}", ActivationId = $"activation-{i}",
            SourceKind = ExecutionBudgetActivationOrigin.ExplicitNormalResume,
            PredecessorExitReceiptId = $"exit-{i}", BoundExecutionVersion = 2 + i,
            RealControl = first.RealControl with { SourceRequestId = $"next-{i}", SourceRunId = $"run-{i}" }
        };
        var two = initial with { Reservations = [first, Next(1)] };
        Assert.True(ExecutionIterationBudgetRules.ValidateState(two));
        Assert.Equal(17, ExecutionIterationBudgetRules.ReservedIterationSlots(two));
        Assert.Equal(7, two.Policy.MaxTotalIterationSlots - ExecutionIterationBudgetRules.ReservedIterationSlots(two));
        var three = two with { Reservations = [first, Next(1), Next(2)] };
        Assert.Equal(25, ExecutionIterationBudgetRules.ReservedIterationSlots(three));
        Assert.False(ExecutionIterationBudgetRules.ValidateState(three));
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    public void AdviceReservation_InitialRunRequiresOneMoreSlot(int total, bool valid)
    {
        var state = EnrolledSnapshot(EnrolledAdvicePolicy()).IterationBudget!;
        Assert.Equal(valid, ExecutionIterationBudgetRules.ValidateState(state with
        { Policy = state.Policy with { MaxTotalIterationSlots = total } }));
    }

    [Fact]
    public void AdviceOptIn_ChangesPolicyAndActivationIdentity_OrdinaryVerificationRemainsV2()
    {
        var budgetOnly = EnrolledSnapshot();
        var verification = EnrolledSnapshot(EnrolledAdvicePolicy() with { EvaluationAdvicePolicy = null });
        var advice = EnrolledSnapshot(EnrolledAdvicePolicy());
        Assert.Equal(ExecutionVerificationFeedbackRules.StateSchema, verification.IterationBudget!.Schema);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(verification.IterationBudget));
        Assert.Equal(3, new[] { budgetOnly, verification, advice }.Select(s => s.IterationBudget!.PolicyFingerprint).Distinct().Count());
        var original = verification.StartPayload!.Payload;
        var updated = original.RunRequest! with
        { Options = original.RunRequest.Options! with { ExecutionIterationBudget = advice.IterationBudget!.Policy } };
        Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(original.Agent, original.RunRequest),
            AgentExecutionActivationPayloadIdentity.ForRun(original.Agent, updated));
        string oldJson = JsonSerializer.Serialize(verification.IterationBudget);
        Assert.DoesNotContain("EvaluationAdvice", oldJson);
        Assert.Equal(oldJson, JsonSerializer.Serialize(JsonSerializer.Deserialize<ExecutionIterationBudgetState>(oldJson)));
    }

    [Fact]
    public void AdviceState_DurableCodecReopensExplicitUnused_PublicCodecCannotExposeOrRestoreIt()
    {
        var snapshot = EnrolledSnapshot(EnrolledAdvicePolicy());
        string persisted = JsonSerializer.Serialize(snapshot, DurableAdviceOptions);
        var reopened = JsonSerializer.Deserialize<AgentExecutionSnapshot>(persisted, DurableAdviceOptions)!;
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(reopened));
        Assert.Equal(ExecutionEvaluationAdviceRecord.Unused, reopened.IterationBudget!.EvaluationAdviceSlot);
        Assert.Equal(persisted, JsonSerializer.Serialize(reopened, DurableAdviceOptions));
        string publicJson = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("EvaluationAdviceSlot", publicJson);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentExecutionSnapshot>(publicJson, DurableAdviceOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentExecutionSnapshot>(persisted));
    }

    [Theory]
    [InlineData("EvaluationAdviceSlot")]
    [InlineData("Policy.EvaluationAdvicePolicy")]
    [InlineData("Policy.VerificationFeedbackPolicy")]
    [InlineData("EvaluationAdviceSlot.Version")]
    [InlineData("EvaluationAdviceSlot.State")]
    [InlineData("EvaluationAdviceSlot.Context")]
    [InlineData("EvaluationAdviceSlot.FromModel")]
    [InlineData("EvaluationAdviceSlot.AdviceDigest")]
    [InlineData("Policy.EvaluationAdvicePolicy.AuthorizationRevision")]
    public void AdviceState_RequiredMembersCannotFallBackToUnusedDefaults(string path)
    {
        JsonNode node = AdviceNode();
        var (parent, name) = Parent(node.AsObject(), path);
        Assert.True(parent.Remove(name));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(node.ToJsonString(), DurableAdviceOptions));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Policy.EvaluationAdvicePolicy")]
    [InlineData("EvaluationAdviceSlot")]
    public void AdviceState_UnknownMembersAreRejected(string path)
    {
        var node = AdviceNode();
        At(node, path).AsObject()["IgnoredByOldWriter"] = 1;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(node.ToJsonString(), DurableAdviceOptions));
    }

    [Fact]
    public void AdviceState_DuplicateMembersAndLegacyDowngradesAreRejected()
    {
        var state = EnrolledSnapshot(EnrolledAdvicePolicy()).IterationBudget!;
        string json = JsonSerializer.Serialize(state, DurableAdviceOptions);
        Assert.Contains("\"Version\":1", json);
        string duplicate = json.Replace("\"Version\":1", "\"Version\":1,\"Version\":1", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(duplicate, DurableAdviceOptions));
        foreach (string schema in new[] { ExecutionIterationBudgetRules.StateSchema, ExecutionVerificationFeedbackRules.StateSchema })
        {
            var node = AdviceNode();
            node["Schema"] = schema;
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(node.ToJsonString(), DurableAdviceOptions));
        }
        Assert.False(ExecutionIterationBudgetRules.ValidateState(state with { EvaluationAdviceSlot = null }));
        Assert.False(ExecutionIterationBudgetRules.ValidateState(state with { Policy = state.Policy with { VerificationFeedbackPolicy = null } }));
        var old = EnrolledSnapshot().IterationBudget!;
        Assert.False(ExecutionIterationBudgetRules.ValidateState(old with { EvaluationAdviceSlot = ExecutionEvaluationAdviceRecord.Unused }));
    }

    private static JsonNode AdviceNode() => JsonNode.Parse(
        JsonSerializer.Serialize(EnrolledSnapshot(EnrolledAdvicePolicy()).IterationBudget, DurableAdviceOptions))!;
}
