using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ExecutionStageHandoffEnrollmentTests
{
    private static readonly AgentExecutionScope Scope = new("handoff-enrollment", "agent");
    private static readonly AgentProfile Agent = AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System", new(MaxToolIterations: 8));
    private static readonly DateTimeOffset Timestamp = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AbsentPolicy_PreservesLegacyOptionsBytesAndActivationIdentity()
    {
        const string legacy = "{\"RunId\":\"r\",\"Timeout\":null,\"ResponseFormat\":null,\"Metadata\":null,\"ExecutionAdmission\":null}";
        AgentRunOptions original = JsonSerializer.Deserialize<AgentRunOptions>(legacy)!;
        AgentRunOptions explicitNull = original with { StageHandoff = null };
        Assert.Equal(legacy, JsonSerializer.Serialize(original));
        Assert.Equal(legacy, JsonSerializer.Serialize(explicitNull));
        Assert.Equal(AgentExecutionActivationPayloadIdentity.ForRun(Agent, Run(original)),
            AgentExecutionActivationPayloadIdentity.ForRun(Agent, Run(explicitNull)));
    }

    [Fact]
    public void OptIn_IsBoundToActivationIdentityAndDurablePayload()
    {
        AgentRunRequest enrolled = Run(Options());
        string identity = AgentExecutionActivationPayloadIdentity.ForRun(Agent, enrolled);
        Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(Agent,
            enrolled with { Options = enrolled.Options! with { StageHandoff = null } }));
        Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(Agent,
            enrolled with { Options = enrolled.Options! with { StageHandoff = new("future-policy") } }));
        ExecutionContinuationPayload source = new("start", new("start", AgentRunJobKind.Run, Agent, enrolled));
        ExecutionContinuationPayload restored = JsonSerializer.Deserialize<ExecutionContinuationPayload>(JsonSerializer.Serialize(source))!;
        Assert.Equal(identity, AgentExecutionActivationPayloadIdentity.ForRun(restored.Payload.Agent, restored.Payload.RunRequest!));
    }

    [Fact]
    public void StrictPolicy_RoundTripsKnownSchemaAndKeepsNullOptOut()
    {
        const string json = "{\"Schema\":\"execution-stage-handoff-report-and-wait-v1\"}";
        Assert.Equal(json, JsonSerializer.Serialize(ExecutionStageHandoffPolicy.ReportAndWaitV1));
        Assert.Equal(ExecutionStageHandoffPolicy.ReportAndWaitV1, JsonSerializer.Deserialize<ExecutionStageHandoffPolicy>(json));
        Assert.Null(JsonSerializer.Deserialize<ExecutionStageHandoffPolicy>("null"));
        Assert.Equal("null", JsonSerializer.Serialize<ExecutionStageHandoffPolicy?>(null));
        AgentRunOptions restored = JsonSerializer.Deserialize<AgentRunOptions>("{\"StageHandoff\":null}")!;
        Assert.Null(restored.StageHandoff);
        Assert.DoesNotContain("StageHandoff", JsonSerializer.Serialize(restored));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Schema\":null}")]
    [InlineData("{\"Schema\":42}")]
    [InlineData("{\"Schema\":\"future-policy\"}")]
    [InlineData("{\"schema\":\"execution-stage-handoff-report-and-wait-v1\"}")]
    [InlineData("{\"Schema\":\"execution-stage-handoff-report-and-wait-v1\",\"Schema\":\"execution-stage-handoff-report-and-wait-v1\"}")]
    [InlineData("{\"Schema\":\"execution-stage-handoff-report-and-wait-v1\",\"Unknown\":false}")]
    [InlineData("[]")]
    [InlineData("\"execution-stage-handoff-report-and-wait-v1\"")]
    public void StrictPolicy_RejectsMalformedNamespaceEvenWithPermissiveCaller(string json)
    {
        JsonSerializerOptions permissive = new()
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
        };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionStageHandoffPolicy>(json, permissive));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentRunOptions>("{\"StageHandoff\":" + json + "}", permissive));
    }

    [Fact]
    public void StrictPolicy_RejectsUnknownSchemaOnWrite()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new ExecutionStageHandoffPolicy("future-policy")));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new AgentRunOptions { StageHandoff = new("future-policy") }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartEnrollment_RoundTripsAndComposesWithExternalInput(bool externalInput)
    {
        ExecutionStartBindRequest request = StartRequest(Options() with
        { ManagedExternalInput = externalInput ? ManagedExternalInputPolicy.TextV1 : null });
        AgentExecutionSnapshot bound = Assert.IsType<AgentExecutionSnapshot>(ExecutionStartRules.Bind(Fresh(), request).Snapshot);
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(bound));
        Assert.True(ExecutionStageHandoffRules.ValidateEnrollment(bound));
        Assert.EndsWith(ExecutionStageHandoffRules.SchemaSuffix, bound.Start!.Schema);
        if (externalInput)
            Assert.EndsWith(ManagedExternalInputRules.SchemaSuffix + ExecutionStageHandoffRules.SchemaSuffix, bound.Start.Schema);
        string json = JsonSerializer.Serialize(bound);
        AgentExecutionSnapshot reopened = JsonSerializer.Deserialize<AgentExecutionSnapshot>(json)!;
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(reopened));
        Assert.Equal(json, JsonSerializer.Serialize(reopened));
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, ExecutionStartRules.Bind(reopened, request).Outcome);
        Assert.Single(reopened.IterationBudget!.Reservations);
    }

    [Theory]
    [InlineData("unknown-policy")]
    [InlineData("no-continuity")]
    [InlineData("no-budget")]
    [InlineData("no-verification")]
    [InlineData("terminal-only")]
    [InlineData("legacy-schema")]
    public void DirectStart_RejectsInvalidEnrollmentBeforeBinding(string change)
    {
        AgentRunOptions options = Options();
        options = change switch
        {
            "unknown-policy" => options with { StageHandoff = new("future-stage-handoff") },
            "no-continuity" => options with { GoalContinuity = null },
            "no-budget" => options with { ExecutionIterationBudget = null },
            "no-verification" => options with { ExecutionIterationBudget = options.ExecutionIterationBudget! with { VerificationFeedbackPolicy = null } },
            "terminal-only" => options with { ExecutionIterationBudget = options.ExecutionIterationBudget! with
                { VerificationFeedbackPolicy = options.ExecutionIterationBudget!.VerificationFeedbackPolicy! with
                    { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1 } } },
            _ => options
        };
        ExecutionStartBindRequest request = StartRequest(options);
        if (change == "legacy-schema") request = request with { Schema = ExecutionIterationBudgetRules.GetStartSchema(options.ExecutionIterationBudget!) };
        AgentExecutionSnapshot current = Fresh();
        string before = JsonSerializer.Serialize(current);
        Assert.Equal(ExecutionStartWriteOutcome.Conflict, ExecutionStartRules.Bind(current, request).Outcome);
        Assert.Equal(before, JsonSerializer.Serialize(current));
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("budget")]
    [InlineData("schema")]
    [InlineData("unknown-schema")]
    [InlineData("all-options")]
    public void PersistedEnrollment_CannotBeStrippedIntoLegacy(string change)
    {
        AgentExecutionSnapshot current = ExecutionStartRules.Bind(Fresh(), StartRequest(Options())).Snapshot!;
        AgentRunRequest run = current.StartPayload!.Payload.RunRequest!;
        AgentRunOptions? options = change switch
        {
            "policy" => run.Options! with { StageHandoff = null },
            "budget" => run.Options! with { ExecutionIterationBudget = null },
            "all-options" => null,
            _ => run.Options
        };
        AgentExecutionSnapshot changed = current with
        {
            StartPayload = current.StartPayload with { Payload = current.StartPayload.Payload with { RunRequest = run with { Options = options } } },
            Start = current.Start! with { Schema = change switch
                {
                    "schema" => ExecutionIterationBudgetRules.GetStartSchema(current.IterationBudget!.Policy),
                    "unknown-schema" => current.Start.Schema.Replace("-stage-handoff-v1", "-stage-handoff-v99", StringComparison.Ordinal),
                    _ => current.Start.Schema
                } }
        };
        Assert.False(ExecutionStageHandoffRules.ValidateEnrollment(changed));
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(changed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectContinuation_CannotRemoveOrEnablePolicy(bool enrolled)
    {
        await using VerificationFeedbackFixture f = await VerifiedFixtureAsync();
        AgentExecutionStartRequest start = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { StageHandoff = enrolled ? ExecutionStageHandoffPolicy.ReportAndWaitV1 : null } } };
        AgentExecutionStartResult started = await f.Kernel.StartAgentExecutionAsync(start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, started.Disposition);
        await f.WaitAsync(started.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        ExecutionContinuationBindRequest baseline = DirectContinuation(current, f.Agent);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, ExecutionContinuationRules.Bind(current, baseline).Outcome);
        AgentRunRequest run = baseline.Payload.RunRequest!;
        ExecutionContinuationBindRequest changed = baseline with { Payload = baseline.Payload with
            { RunRequest = run with { Options = run.Options! with { StageHandoff = enrolled ? null : ExecutionStageHandoffPolicy.ReportAndWaitV1 } } } };
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Store.TryBindContinuationAsync(changed)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(current), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(current.IterationBudget!.Reservations);
    }

    [Fact]
    public async Task NormalResume_InheritsOriginalPolicyBeforeFingerprint_AndExactRetrySurvivesReopen()
    {
        await using VerificationFeedbackFixture f = await VerifiedFixtureAsync();
        AgentExecutionStartRequest start = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { StageHandoff = ExecutionStageHandoffPolicy.ReportAndWaitV1 } } };
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        await f.WaitAsync(first.Job!.JobId);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationRequest request = NormalResume(f, before);
        AgentExecutionContinuationResult continued = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, continued.Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        AgentRunOptions persisted = Assert.Single(after.ContinuationPayloads).Payload.RunRequest!.Options!;
        Assert.Equal(ExecutionStageHandoffPolicy.ReportAndWaitV1, persisted.StageHandoff);
        Assert.Equal(before.IterationBudget!.Policy, persisted.ExecutionIterationBudget);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget!));
        Assert.Equal(0, f.Host.Evaluations);
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(continued.Request!.Plan, retry.Request!.Plan);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single((await f.CurrentAsync()).Continuations);
    }

    [Fact]
    public async Task Continuation_CannotLateEnablePolicy_AndRejectedStartCreatesNoJob()
    {
        await using VerificationFeedbackFixture f = await VerifiedFixtureAsync();
        AgentExecutionStartRequest bad = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { StageHandoff = new("future-mode") } } };
        AgentExecutionStartResult denied = await f.Kernel.StartAgentExecutionAsync(bad);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, denied.Disposition);
        Assert.Contains("start.stage_handoff_enrollment_invalid", denied.Issues);
        Assert.Null((await f.CurrentAsync()).Start);
        Assert.Empty(await f.JobsAsync());
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentExecutionContinuationRequest request = NormalResume(f, before);
        request = request with { RunRequest = request.RunRequest! with
            { Options = new() { StageHandoff = ExecutionStageHandoffPolicy.ReportAndWaitV1 } } };
        AgentExecutionContinuationResult rejected = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, rejected.Disposition);
        Assert.Contains("continuation.stage_handoff_enrollment_conflict", rejected.Issues);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
    }

    private static AgentExecutionContinuationRequest NormalResume(VerificationFeedbackFixture f, AgentExecutionSnapshot current) =>
        new(current.Scope, current.Record.AgentExecutionId, "explicit-next-stage", current.Record.Version,
            current.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            new(current.Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Explicitly begin the agreed next stage."), current.Record.PrimaryThreadId));

    private static Task<VerificationFeedbackFixture> VerifiedFixtureAsync() => VerificationFeedbackFixture.CreateAsync(
        configureBudget: policy => policy with { VerificationFeedbackPolicy = policy.VerificationFeedbackPolicy! with
            { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 } });

    private static ExecutionContinuationBindRequest DirectContinuation(AgentExecutionSnapshot current, AgentProfile agent)
    {
        ExecutionIterationBudgetState budget = current.IterationBudget!;
        AgentRunOptions options = current.StartPayload!.Payload.RunRequest!.Options! with { RunId = "next-run" };
        return new("continue", current.Scope, current.Record.AgentExecutionId, current.Record.Version,
            current.AcceptedExitReceipt!.ExitReceiptId, "fingerprint", ExecutionStageHandoffRules.ContinuationSchema(
                ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy), options.StageHandoff),
            ExecutionContinuationIntent.NormalResume, new("next-admission", "next-activation", "next-run") { ActivationPayloadIdentity = "payload" },
            new("continue", AgentRunJobKind.Run, agent, new(current.Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "Explicit next stage."), current.Record.PrimaryThreadId, Options: options)))
        { BudgetBinding = new(budget.PolicyFingerprint, budget.Environment,
            new("continue", "next-run", "new-control", "1", "new-chain"), budget.StorageReadiness) };
    }

    private static AgentRunOptions Options() => new()
    {
        StageHandoff = ExecutionStageHandoffPolicy.ReportAndWaitV1,
        GoalContinuity = new(2),
        ExecutionIterationBudget = new(24, "authorization", "1")
        {
            VerificationFeedbackPolicy = new("verification", "1", "criteria-owner", "criteria", "1", "criteria-content", "verifier", "1", "grant", "1")
            { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
        }
    };

    private static AgentExecutionSnapshot Fresh() => new(new("execution", 1, "goal", "thread", null,
        AgentExecutionLifecycleState.Created, Timestamp, Timestamp), Scope, AgentExecutionReferences.Empty);

    private static AgentRunRequest Run(AgentRunOptions options) => new(Scope.SessionId,
        new("message", MessageRole.User, [new TextMessagePart("Synthetic staged goal")], Timestamp), "thread", Options: options);

    private static ExecutionStartBindRequest StartRequest(AgentRunOptions options)
    {
        ExecutionIterationBudgetPolicy? budget = options.ExecutionIterationBudget;
        ExecutionBudgetBinding? binding = budget is null ? null : new(
            ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", budget),
            new(ExecutionIterationBudgetRules.AgentProfileIdentity(Agent), new("test", "model", "capability", "configuration", "runtime"),
                "goal", "1", "permissions", "environment"), new("start", "run", "control", "1", "control-chain"),
            new("isolated", "epoch", "evidence", ExecutionBudgetWriterReadinessKind.IsolatedNewStore));
        return new("start", Scope, "execution", 1, "fingerprint", ExecutionStageHandoffRules.StartSchema(
            ManagedExternalInputRules.StartSchema(budget is null ? "execution-start-v1" : ExecutionIterationBudgetRules.GetStartSchema(budget),
                options.ManagedExternalInput), options.StageHandoff),
            new("admission", "activation", "run") { ActivationPayloadIdentity = "payload" },
            new("start", AgentRunJobKind.Run, Agent, Run(options))) { BudgetBinding = binding };
    }
}
