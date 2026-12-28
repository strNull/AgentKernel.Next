using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityObservationProjectionEnrollmentTests
{
    private static readonly AgentExecutionScope Scope = new("projection-enrollment", "agent");
    private static readonly AgentProfile Agent = AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System", new(MaxToolIterations: 8));
    private static readonly DateTimeOffset Timestamp = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NullProjection_PreservesLegacyGoalOptionsBytesAndActivationIdentity()
    {
        const string legacy = "{\"MaxAssessments\":2}";
        GoalContinuityOptions options = JsonSerializer.Deserialize<GoalContinuityOptions>(legacy)!;
        GoalContinuityOptions explicitNull = options with { ObservationProjection = null };
        Assert.Equal(legacy, JsonSerializer.Serialize(options));
        Assert.Equal(legacy, JsonSerializer.Serialize(explicitNull));
        AgentRunRequest run = Run(new() { GoalContinuity = options });
        Assert.Equal(AgentExecutionActivationPayloadIdentity.ForRun(Agent, run),
            AgentExecutionActivationPayloadIdentity.ForRun(Agent, run with { Options = new() { GoalContinuity = explicitNull } }));
        Assert.Equal(options, explicitNull);
        Assert.NotEqual(options, options with { ObservationProjection = GoalContinuityObservationProjectionPolicy.BoundedV1 });
    }

    [Fact]
    public void OptIn_IsIncludedInWholePolicyEqualityAndActivationIdentity()
    {
        AgentRunRequest enrolled = Run(Options());
        string identity = AgentExecutionActivationPayloadIdentity.ForRun(Agent, enrolled);
        Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(Agent, enrolled with
        { Options = enrolled.Options! with { GoalContinuity = enrolled.Options!.GoalContinuity! with { ObservationProjection = null } } }));
        Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(Agent, enrolled with
        { Options = enrolled.Options! with { GoalContinuity = enrolled.Options!.GoalContinuity! with { ObservationProjection = new("future-mode") } } }));
        ExecutionContinuationPayload source = new("start", new("start", AgentRunJobKind.Run, Agent, enrolled));
        ExecutionContinuationPayload restored = JsonSerializer.Deserialize<ExecutionContinuationPayload>(JsonSerializer.Serialize(source))!;
        Assert.Equal(identity, AgentExecutionActivationPayloadIdentity.ForRun(restored.Payload.Agent, restored.Payload.RunRequest!));
    }

    [Fact]
    public void StrictPolicy_RoundTripsKnownSchemaAndKeepsNullableOptOut()
    {
        const string json = "{\"Schema\":\"goal-continuity-observation-projection-v1\"}";
        Assert.Equal(json, JsonSerializer.Serialize(GoalContinuityObservationProjectionPolicy.BoundedV1));
        Assert.Equal(GoalContinuityObservationProjectionPolicy.BoundedV1, JsonSerializer.Deserialize<GoalContinuityObservationProjectionPolicy>(json));
        Assert.Null(JsonSerializer.Deserialize<GoalContinuityObservationProjectionPolicy>("null"));
        GoalContinuityOptions restored = JsonSerializer.Deserialize<GoalContinuityOptions>("{\"MaxAssessments\":2,\"ObservationProjection\":null}")!;
        Assert.Null(restored.ObservationProjection);
        Assert.Equal("{\"MaxAssessments\":2}", JsonSerializer.Serialize(restored));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new GoalContinuityObservationProjectionPolicy("unknown")));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Schema\":null}")]
    [InlineData("{\"Schema\":42}")]
    [InlineData("{\"Schema\":\"future-policy\"}")]
    [InlineData("{\"schema\":\"goal-continuity-observation-projection-v1\"}")]
    [InlineData("{\"Schema\":\"goal-continuity-observation-projection-v1\",\"Schema\":\"goal-continuity-observation-projection-v1\"}")]
    [InlineData("{\"Schema\":\"goal-continuity-observation-projection-v1\",\"Limit\":1}")]
    [InlineData("[]")]
    [InlineData("\"goal-continuity-observation-projection-v1\"")]
    public void StrictPolicy_RejectsMalformedNestedNamespaceRegardlessOfCallerSettings(string json)
    {
        JsonSerializerOptions permissive = new()
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
        };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GoalContinuityObservationProjectionPolicy>(json, permissive));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentRunOptions>(
            "{\"GoalContinuity\":{\"MaxAssessments\":2,\"ObservationProjection\":" + json + "}}", permissive));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Enrollment_ComposesWithIndependentStageAndExternalInputPolicies(bool stage, bool externalInput)
    {
        AgentRunOptions options = Options();
        if (stage) options = options with
        {
            StageHandoff = ExecutionStageHandoffPolicy.ReportAndWaitV1,
            ExecutionIterationBudget = options.ExecutionIterationBudget! with
            {
                VerificationFeedbackPolicy = new("verification", "1", "criteria-owner", "criteria", "1", "content", "verifier", "1", "grant", "1")
                { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
            }
        };
        if (externalInput) options = options with { ManagedExternalInput = ManagedExternalInputPolicy.TextV1 };
        ExecutionStartBindRequest request = StartRequest(options);
        ExecutionStartWriteResult result = ExecutionStartRules.Bind(Fresh(), request);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, result.Outcome);
        AgentExecutionSnapshot current = result.Snapshot!;
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(current));
        Assert.True(ExecutionStageHandoffRules.ValidateEnrollment(current));
        Assert.True(GoalContinuityObservationProjectionRules.ValidateEnrollment(current));
        Assert.EndsWith((externalInput ? ManagedExternalInputRules.SchemaSuffix : "") +
            (stage ? ExecutionStageHandoffRules.SchemaSuffix : "") + GoalContinuityObservationProjectionRules.SchemaSuffix, current.Start!.Schema);
        if (!stage) Assert.Null(current.IterationBudget!.Policy.VerificationFeedbackPolicy);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, ExecutionStartRules.Bind(current, request).Outcome);
    }

    [Theory]
    [InlineData("unknown-policy")]
    [InlineData("no-budget")]
    [InlineData("zero-budget")]
    [InlineData("zero-assessments")]
    [InlineData("legacy-schema")]
    public void DirectStart_RejectsUnsupportedEnrollmentBeforeReservation(string change)
    {
        AgentRunOptions options = Options();
        options = change switch
        {
            "unknown-policy" => options with { GoalContinuity = options.GoalContinuity! with { ObservationProjection = new("future-mode") } },
            "no-budget" => options with { ExecutionIterationBudget = null },
            "zero-budget" => options with { ExecutionIterationBudget = options.ExecutionIterationBudget! with { MaxTotalIterationSlots = 0 } },
            "zero-assessments" => options with { GoalContinuity = options.GoalContinuity! with { MaxAssessments = 0 } },
            _ => options
        };
        ExecutionStartBindRequest request = StartRequest(options);
        if (change == "legacy-schema") request = request with { Schema = ExecutionIterationBudgetRules.GetStartSchema(options.ExecutionIterationBudget!) };
        Assert.Equal(ExecutionStartWriteOutcome.Conflict, ExecutionStartRules.Bind(Fresh(), request).Outcome);
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("goal-options")]
    [InlineData("budget")]
    [InlineData("schema")]
    [InlineData("unknown-schema")]
    public void PersistedEnrollment_CannotDowngradeOrLoseItsSource(string change)
    {
        AgentExecutionSnapshot current = ExecutionStartRules.Bind(Fresh(), StartRequest(Options())).Snapshot!;
        AgentRunRequest run = current.StartPayload!.Payload.RunRequest!;
        AgentRunOptions options = run.Options!;
        options = change switch
        {
            "policy" => options with { GoalContinuity = options.GoalContinuity! with { ObservationProjection = null } },
            "goal-options" => options with { GoalContinuity = null },
            "budget" => options with { ExecutionIterationBudget = null },
            _ => options
        };
        AgentExecutionSnapshot corrupted = current with
        {
            StartPayload = current.StartPayload with { Payload = current.StartPayload.Payload with { RunRequest = run with { Options = options } } },
            Start = current.Start! with { Schema = change switch
                {
                    "schema" => ExecutionIterationBudgetRules.GetStartSchema(current.IterationBudget!.Policy),
                    "unknown-schema" => current.Start.Schema.Replace("-observation-projection-v1", "-observation-projection-v99", StringComparison.Ordinal),
                    _ => current.Start.Schema
                } }
        };
        Assert.False(GoalContinuityObservationProjectionRules.ValidateEnrollment(corrupted));
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(corrupted));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("filesystem")]
    public async Task OrdinaryFiniteBudget_EnrollsWithoutVerificationOrStage_AndSurvivesReopen(string backend)
    {
        string root = Path.Combine(Path.GetTempPath(), "projection-enrollment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        IAgentExecutionIterationBudgetStore? store = null;
        IAgentExecutionIterationBudgetStore Open() => backend switch
        {
            "memory" => store ?? new InMemoryAgentExecutionStore(),
            "sqlite" => new SqliteAgentStore(Path.Combine(root, "store.db")),
            _ => new FileSystemAgentStore(root)
        };
        try
        {
            store = Open();
            Assert.Equal(AgentExecutionWriteOutcome.Created, (await store.CreateAsync(new(Scope, "execution", "goal", "thread"))).Outcome);
            ExecutionStartBindRequest request = StartRequest(Options(), store.BudgetStoreDescriptor.StorageIdentity);
            ExecutionStartWriteResult first = await store.TryBindStartAsync(request);
            Assert.Equal(ExecutionStartWriteOutcome.Bound, first.Outcome);
            string saved = JsonSerializer.Serialize(first.Snapshot);
            store = Open();
            AgentExecutionSnapshot reopened = (await store.GetAsync(Scope, "execution"))!;
            Assert.Equal(saved, JsonSerializer.Serialize(reopened));
            Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(reopened));
            Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await store.TryBindStartAsync(request)).Outcome);
            Assert.Null(reopened.IterationBudget!.Policy.VerificationFeedbackPolicy);
            Assert.Null(reopened.StartPayload!.Payload.RunRequest!.Options!.StageHandoff);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NormalResume_InheritsFullGoalPolicyBeforeFingerprint_AndReopenRetryKeepsOneSuccessor()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionStartRequest start = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { GoalContinuity = f.Start.RunRequest.Options!.GoalContinuity! with
                { ObservationProjection = GoalContinuityObservationProjectionPolicy.BoundedV1 } } } };
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        await f.WaitAsync(first.Job!.JobId);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationRequest request = Resume(f, before);
        AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, next.Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        AgentRunOptions persisted = Assert.Single(after.ContinuationPayloads).Payload.RunRequest!.Options!;
        Assert.Equal(start.RunRequest.Options!.GoalContinuity, persisted.GoalContinuity);
        Assert.Equal(before.IterationBudget!.Policy, persisted.ExecutionIterationBudget);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget!));
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(next.Request!.Plan, retry.Request!.Plan);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(0, f.Host.Evaluations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Continuation_RejectsLateEnableAndExplicitDowngrade(bool enrolled)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionStartRequest start = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { GoalContinuity = f.Start.RunRequest.Options!.GoalContinuity! with
                { ObservationProjection = enrolled ? GoalContinuityObservationProjectionPolicy.BoundedV1 : null } } } };
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        await f.WaitAsync(first.Job!.JobId);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        ExecutionContinuationBindRequest direct = DirectResume(before, f.Agent);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, ExecutionContinuationRules.Bind(before, direct).Outcome);
        AgentRunRequest directRun = direct.Payload.RunRequest!;
        direct = direct with { Payload = direct.Payload with { RunRequest = directRun with
            { Options = directRun.Options! with { GoalContinuity = directRun.Options!.GoalContinuity! with
                { ObservationProjection = enrolled ? null : GoalContinuityObservationProjectionPolicy.BoundedV1 } } } } };
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Store.TryBindContinuationAsync(direct)).Outcome);
        AgentExecutionContinuationRequest request = Resume(f, before);
        request = request with { RunRequest = request.RunRequest! with { Options = new()
            { GoalContinuity = start.RunRequest.Options!.GoalContinuity! with
                { ObservationProjection = enrolled ? null : GoalContinuityObservationProjectionPolicy.BoundedV1 } } } };
        AgentExecutionContinuationResult denied = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, denied.Disposition);
        Assert.Contains("continuation.goal_continuity_policy_conflict", denied.Issues);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
    }

    private static AgentExecutionContinuationRequest Resume(VerificationFeedbackFixture f, AgentExecutionSnapshot current) =>
        new(current.Scope, current.Record.AgentExecutionId, "explicit-next", current.Record.Version,
            current.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            new(current.Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Explicit next stage."), current.Record.PrimaryThreadId));

    private static ExecutionContinuationBindRequest DirectResume(AgentExecutionSnapshot current, AgentProfile agent)
    {
        ExecutionIterationBudgetState budget = current.IterationBudget!;
        AgentRunOptions options = current.StartPayload!.Payload.RunRequest!.Options! with { RunId = "next-run" };
        return new("direct-next", current.Scope, current.Record.AgentExecutionId, current.Record.Version,
            current.AcceptedExitReceipt!.ExitReceiptId, "fingerprint", GoalContinuityObservationProjectionRules.ContinuationSchema(
                ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy), options.GoalContinuity?.ObservationProjection),
            ExecutionContinuationIntent.NormalResume, new("next-admission", "next-activation", "next-run") { ActivationPayloadIdentity = "payload" },
            new("direct-next", AgentRunJobKind.Run, agent, new(current.Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "Explicit next stage."), current.Record.PrimaryThreadId, Options: options)))
        { BudgetBinding = new(budget.PolicyFingerprint, budget.Environment,
            new("direct-next", "next-run", "new-control", "1", "new-chain"), budget.StorageReadiness) };
    }

    private static AgentRunOptions Options() => new()
    {
        GoalContinuity = new(2) { ObservationProjection = GoalContinuityObservationProjectionPolicy.BoundedV1 },
        ExecutionIterationBudget = new(24, "authorization", "1")
    };

    private static AgentExecutionSnapshot Fresh() => new(new("execution", 1, "goal", "thread", null,
        AgentExecutionLifecycleState.Created, Timestamp, Timestamp), Scope, AgentExecutionReferences.Empty);

    private static AgentRunRequest Run(AgentRunOptions options) => new(Scope.SessionId,
        new("message", MessageRole.User, [new TextMessagePart("Synthetic goal")], Timestamp), "thread", Options: options);

    private static ExecutionStartBindRequest StartRequest(AgentRunOptions options, string storageIdentity = "isolated")
    {
        ExecutionIterationBudgetPolicy? budget = options.ExecutionIterationBudget;
        ExecutionBudgetBinding? binding = budget is null ? null : new(
            ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "start", budget),
            new(ExecutionIterationBudgetRules.AgentProfileIdentity(Agent), new("test", "model", "capability", "configuration", "runtime"),
                "goal", "1", "permissions", "environment"), new("start", "run", "control", "1", "control-chain"),
            new(storageIdentity, "epoch", "evidence", ExecutionBudgetWriterReadinessKind.IsolatedNewStore));
        return new("start", Scope, "execution", 1, "fingerprint", GoalContinuityObservationProjectionRules.StartSchema(
            ExecutionStageHandoffRules.StartSchema(ManagedExternalInputRules.StartSchema(
                budget is null ? "execution-start-v1" : ExecutionIterationBudgetRules.GetStartSchema(budget), options.ManagedExternalInput), options.StageHandoff),
            options.GoalContinuity?.ObservationProjection),
            new("admission", "activation", "run") { ActivationPayloadIdentity = "payload" },
            new("start", AgentRunJobKind.Run, Agent, Run(options))) { BudgetBinding = binding };
    }
}
