using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ApprovalContinuationReconciliationClassifierTests
{
    private static readonly DateTimeOffset FixedNow =
        new(2026, 9, 11, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ApprovedWithoutContinuation_AllowsOnlyNormalInitialClaim()
    {
        Scenario scenario = CreateScenario("unclaimed");

        ApprovalContinuationReconciliationResult result =
            await ApprovalContinuationReconciliationClassifier.ClassifyAsync(
                scenario.Approval,
                scenario.Resolution,
                continuation: null,
                new InMemoryToolExecutionStateStore());

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.InitialClaimAvailable,
            result.Disposition);
    }

    [Fact]
    public async Task ApprovalWithoutContinuation_ButWithOrphanExecution_FailsClosed()
    {
        Scenario scenario = CreateScenario("orphan-without-claim");
        InMemoryToolExecutionStateStore store = new();
        await PrepareAsync(store, scenario);

        ApprovalContinuationReconciliationResult result =
            await ApprovalContinuationReconciliationClassifier.ClassifyAsync(
                scenario.Approval,
                scenario.Resolution,
                continuation: null,
                store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.InconsistentEvidence,
            result.Disposition);
    }

    [Fact]
    public async Task ClaimedWithoutToolExecution_RemainsEvidenceInsufficient()
    {
        Scenario scenario = CreateScenario("missing");

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(
            scenario,
            new InMemoryToolExecutionStateStore());

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.EvidenceInsufficient,
            result.Disposition);
    }

    [Fact]
    public async Task Prepared_AllowsOnlyFencedStartCompetition_AndAtMostOneWinner()
    {
        Scenario scenario = CreateScenario("prepared-race");
        InMemoryToolExecutionStateStore store = new();
        await PrepareAsync(store, scenario);

        ApprovalContinuationReconciliationResult classification = await ClassifyAsync(scenario, store);
        (ToolExecutionStartResult first, ToolExecutionStartResult second) = await RaceAsync(
            () => store.TryStartAsync(new ToolExecutionStartRequest(
                scenario.ExecutionId,
                "start-a",
                FixedNow.AddSeconds(1))),
            () => store.TryStartAsync(new ToolExecutionStartRequest(
                scenario.ExecutionId,
                "start-b",
                FixedNow.AddSeconds(1))));

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.StartClaimCompetitionAllowed,
            classification.Disposition);
        Assert.Equal(
            new[] { ToolExecutionStartOutcome.Started, ToolExecutionStartOutcome.AlreadyStarted },
            new[] { first.Outcome, second.Outcome }.Order());
    }

    [Fact]
    public async Task StartedUnknown_RequiresExternalReconciliation()
    {
        Scenario scenario = CreateScenario("started");
        InMemoryToolExecutionStateStore store = new();
        await PrepareAsync(store, scenario);
        await StartAsync(store, scenario);

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(scenario, store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.ExternalReconciliationRequired,
            result.Disposition);
    }

    [Theory]
    [InlineData(ToolEffectKnowledge.KnownNotExecuted)]
    [InlineData(ToolEffectKnowledge.OutcomeObserved)]
    public async Task TerminalKnownEffect_OffersCanonicalResultWithoutReplay(
        ToolEffectKnowledge effectKnowledge)
    {
        Scenario scenario = CreateScenario($"terminal-{effectKnowledge}");
        InMemoryToolExecutionStateStore store = new();
        await CompleteAsync(store, scenario, effectKnowledge);

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(scenario, store);
        ApprovalContinuationReconciliationResult repeated = await ClassifyAsync(scenario, store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.TerminalResultAvailable,
            result.Disposition);
        Assert.NotNull(result.ToolExecution?.Result);
        Assert.Equal(result.Disposition, repeated.Disposition);
        Assert.Equal(result.ToolExecution?.ExecutionId, repeated.ToolExecution?.ExecutionId);
    }

    [Fact]
    public async Task TerminalUnknown_StillRequiresExternalReconciliation()
    {
        Scenario scenario = CreateScenario("terminal-unknown");
        InMemoryToolExecutionStateStore store = new();
        await CompleteAsync(store, scenario, ToolEffectKnowledge.Unknown);

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(scenario, store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.ExternalReconciliationRequired,
            result.Disposition);
    }

    [Fact]
    public async Task AppliedContinuation_RejectsDuplicateResumeWithoutRedefiningEffectSuccess()
    {
        Scenario scenario = CreateScenario("applied");
        scenario = scenario with
        {
            Continuation = scenario.Continuation with
            {
                State = ApprovalContinuationState.Applied,
                AppliedAtUtc = FixedNow.AddMinutes(1)
            }
        };
        InMemoryToolExecutionStateStore store = new();
        await CompleteAsync(store, scenario, ToolEffectKnowledge.Unknown);

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(scenario, store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.ContinuationAlreadyApplied,
            result.Disposition);
        Assert.Equal(ToolEffectKnowledge.Unknown, result.ToolExecution?.EffectKnowledge);
    }

    [Theory]
    [InlineData("wrong-execution")]
    [InlineData("wrong-call")]
    [InlineData("wrong-approval")]
    [InlineData("stale-claim")]
    public async Task IdentityMismatch_FailsClosedAsInconsistentEvidence(string mismatch)
    {
        Scenario scenario = CreateScenario(mismatch);
        InMemoryToolExecutionStateStore store = new();
        ToolExecutionPreparation preparation = CreatePreparation(scenario);
        preparation = mismatch switch
        {
            "wrong-execution" => preparation with { ExecutionId = "tex-v1-wrong" },
            "wrong-call" => preparation with { CallId = "other-call" },
            "wrong-approval" => preparation with
            {
                ApprovalClaim = new ApprovalContinuationClaimIdentity("other-approval", "other-claim")
            },
            "stale-claim" => preparation with
            {
                ExecutionId = ToolExecutionIdentity.Create(
                    scenario.Continuation.ThreadId,
                    scenario.Continuation.SourceRunId!,
                    scenario.Approval.Checkpoint.Iteration,
                    0,
                    new ApprovalContinuationClaimIdentity(
                        scenario.Continuation.ApprovalId,
                        "stale-claim")),
                ApprovalClaim = new ApprovalContinuationClaimIdentity(
                    scenario.Continuation.ApprovalId,
                    "stale-claim")
            },
            _ => preparation
        };
        await store.TryPrepareAsync(preparation);

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(scenario, store);

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.InconsistentEvidence,
            result.Disposition);
    }

    [Fact]
    public async Task AuthorityReadFailure_IsTypedAsUnavailable()
    {
        Scenario scenario = CreateScenario("unavailable");

        ApprovalContinuationReconciliationResult result = await ClassifyAsync(
            scenario,
            new FailingReadStore());

        Assert.Equal(
            ApprovalContinuationReconciliationDisposition.EvidenceUnavailable,
            result.Disposition);
    }

    [Fact]
    public async Task FileSystemReopen_ClassifiesCanonicalTerminalResult()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            $"agentkernel-round11-{Guid.NewGuid():N}");
        try
        {
            Scenario scenario = CreateScenario("filesystem-reopen");
            await CompleteAsync(
                new FileSystemAgentStore(directory),
                scenario,
                ToolEffectKnowledge.OutcomeObserved);

            ApprovalContinuationReconciliationResult result = await ClassifyAsync(
                scenario,
                new FileSystemAgentStore(directory));

            Assert.Equal(
                ApprovalContinuationReconciliationDisposition.TerminalResultAvailable,
                result.Disposition);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SqliteReopen_ClassifiesCanonicalTerminalResult()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            $"agentkernel-round11-{Guid.NewGuid():N}");
        string databasePath = Path.Combine(directory, "runtime.db");
        try
        {
            Scenario scenario = CreateScenario("sqlite-reopen");
            await CompleteAsync(
                new SqliteAgentStore(databasePath),
                scenario,
                ToolEffectKnowledge.OutcomeObserved);

            ApprovalContinuationReconciliationResult result = await ClassifyAsync(
                scenario,
                new SqliteAgentStore(databasePath));

            Assert.Equal(
                ApprovalContinuationReconciliationDisposition.TerminalResultAvailable,
                result.Disposition);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static Task<ApprovalContinuationReconciliationResult> ClassifyAsync(
        Scenario scenario,
        IToolExecutionStateStore store) =>
        ApprovalContinuationReconciliationClassifier.ClassifyAsync(
            scenario.Approval,
            scenario.Resolution,
            scenario.Continuation,
            store);

    private static async Task<ToolExecutionState> PrepareAsync(
        IToolExecutionStateStore store,
        Scenario scenario)
    {
        ToolExecutionPrepareResult result = await store.TryPrepareAsync(CreatePreparation(scenario));
        return Assert.IsType<ToolExecutionState>(result.State);
    }

    private static async Task<ToolExecutionState> StartAsync(
        IToolExecutionStateStore store,
        Scenario scenario)
    {
        await PrepareAsync(store, scenario);
        ToolExecutionStartResult result = await store.TryStartAsync(new ToolExecutionStartRequest(
            scenario.ExecutionId,
            "start-claim",
            FixedNow.AddSeconds(1)));
        return Assert.IsType<ToolExecutionState>(result.State);
    }

    private static async Task<ToolExecutionState> CompleteAsync(
        IToolExecutionStateStore store,
        Scenario scenario,
        ToolEffectKnowledge effectKnowledge)
    {
        string? startClaimId = null;
        if (effectKnowledge == ToolEffectKnowledge.KnownNotExecuted)
        {
            await PrepareAsync(store, scenario);
        }
        else
        {
            await StartAsync(store, scenario);
            startClaimId = "start-claim";
        }

        bool success = effectKnowledge == ToolEffectKnowledge.OutcomeObserved;
        ToolExecutionCompleteResult completion = await store.TryCompleteAsync(
            new ToolExecutionCompletion(
                scenario.ExecutionId,
                startClaimId,
                FixedNow.AddSeconds(2),
                effectKnowledge,
                new ToolResult(
                    scenario.Approval.ToolCall!.CallId,
                    scenario.Approval.ToolDefinition!.ToolId,
                    success,
                    success ? "observed" : string.Empty,
                    success ? null : "not completed")));
        return Assert.IsType<ToolExecutionState>(completion.State);
    }

    private static ToolExecutionPreparation CreatePreparation(Scenario scenario) =>
        new(
            scenario.ExecutionId,
            ToolExecutionSourceKind.ApprovedContinuation,
            scenario.Continuation.SessionId,
            scenario.Continuation.ThreadId,
            scenario.Continuation.AgentId,
            scenario.Continuation.SourceRunId!,
            scenario.Approval.Checkpoint.Iteration,
            0,
            scenario.Approval.ToolDefinition!.ToolId,
            scenario.Approval.ToolCall!.CallId,
            scenario.Approval.ToolCall.ArgumentsJson,
            FixedNow,
            scenario.Continuation.Identity);

    private static Scenario CreateScenario(string suffix)
    {
        string approvalId = $"approval-{suffix}";
        string claimId = $"claim-{suffix}";
        string sessionId = $"session-{suffix}";
        string threadId = $"thread-{suffix}";
        string agentId = "agent-round11";
        string runId = $"run-{suffix}";
        string callId = $"call-{suffix}";
        SessionDescriptor session = new(sessionId, agentId, FixedNow);
        ConversationThread thread = new(
            threadId,
            sessionId,
            agentId,
            ConversationThreadStatus.WaitingForApproval,
            FixedNow,
            FixedNow);
        WorkflowCheckpoint checkpoint = new(
            $"checkpoint-{suffix}",
            threadId,
            sessionId,
            agentId,
            1,
            WorkflowCheckpointKind.AwaitingApproval,
            FixedNow,
            ApprovalId: approvalId,
            Metadata: new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.RunId] = runId
            });
        ApprovalRequest approval = new(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Approve action",
            "Approve Round 11 test action.",
            FixedNow,
            checkpoint,
            new ToolDefinition(
                "round11.tool",
                "Round 11 Tool",
                "A deterministic high-risk tool.",
                ToolRiskLevel.High,
                RequiresConfirmation: true),
            new ToolCall(callId, "round11.tool", "{\"value\":1}"));
        ApprovalResolution resolution = new(
            approvalId,
            ApprovalDecisionKind.Approved,
            FixedNow,
            Code: ApprovalResolutionCodes.Approved,
            Metadata: new Dictionary<string, string>
            {
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            });
        ApprovalContinuation continuation = new(
            approvalId,
            claimId,
            sessionId,
            threadId,
            agentId,
            checkpoint.CheckpointId,
            runId,
            callId,
            FixedNow,
            ApprovalContinuationState.Claimed);
        string executionId = ToolExecutionIdentity.Create(
            threadId,
            runId,
            checkpoint.Iteration,
            0,
            continuation.Identity);
        return new Scenario(approval, resolution, continuation, executionId);
    }

    private static async Task<(T First, T Second)> RaceAsync<T>(
        Func<Task<T>> first,
        Func<Task<T>> second)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int ready = 0;
        async Task<T> StartAsync(Func<Task<T>> operation)
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                start.SetResult();
            }

            await start.Task;
            return await operation();
        }

        T[] results = await Task.WhenAll(StartAsync(first), StartAsync(second));
        return (results[0], results[1]);
    }

    private sealed record Scenario(
        ApprovalRequest Approval,
        ApprovalResolution Resolution,
        ApprovalContinuation Continuation,
        string ExecutionId);

    private sealed class FailingReadStore : IToolExecutionStateStore
    {
        public Task<ToolExecutionPrepareResult> TryPrepareAsync(
            ToolExecutionPreparation preparation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ToolExecutionStartResult> TryStartAsync(
            ToolExecutionStartRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ToolExecutionCompleteResult> TryCompleteAsync(
            ToolExecutionCompletion completion,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ToolExecutionState?> GetToolExecutionStateAsync(
            string executionId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ToolExecutionState?>(new IOException("simulated read failure"));

        public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
            ToolExecutionStateQuery query,
            CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<ToolExecutionState>>(new IOException("simulated read failure"));
    }
}
