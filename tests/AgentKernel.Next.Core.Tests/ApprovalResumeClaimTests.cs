using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ApprovalResumeClaimTests
{
    [Fact]
    public async Task ConcurrentApprovedResume_OnlyClaimWinnerExecutesTool()
    {
        BlockingToolExecutor executor = new();
        ResumeScenario scenario = CreateScenario(executor);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        ApprovalResumeRequest request = CreateApprovedRequest(pending);

        Task<AgentRunResult> winner = scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request);
        await executor.Started;

        InvalidOperationException lostRace = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request));
        Assert.Contains("AlreadyClaimed", lostRace.Message, StringComparison.Ordinal);
        Assert.Contains("ExternalReconciliationRequired", lostRace.Message, StringComparison.Ordinal);

        executor.Release();
        AgentRunResult completed = await winner;

        Assert.True(completed.IsCompleted);
        Assert.Equal(1, executor.ExecutionCount);
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
                pending.PendingApproval!.ApprovalId))?.State);
    }

    [Fact]
    public async Task ApprovedResume_DurablyLinksExactContinuationClaimToToolExecution()
    {
        CountingToolExecutor executor = new();
        ResumeScenario scenario = CreateScenario(executor);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);

        AgentRunResult completed = await scenario.Runtime.ResumeApprovalAsync(
            scenario.Agent,
            CreateApprovedRequest(pending));

        ApprovalContinuation continuation = Assert.IsType<ApprovalContinuation>(
            await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
                pending.PendingApproval!.ApprovalId));
        ToolExecutionState execution = Assert.Single(
            await scenario.ToolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(ApprovalId: pending.PendingApproval.ApprovalId)));
        Assert.True(completed.IsCompleted);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, execution.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, execution.EffectKnowledge);
        Assert.Equal(continuation.ApprovalId, execution.Preparation.ApprovalClaim?.ApprovalId);
        Assert.Equal(continuation.ClaimId, execution.Preparation.ApprovalClaim?.ClaimId);
        Assert.Equal(continuation.SourceRunId, execution.Preparation.RunId);
        Assert.Equal(continuation.ToolCallId, execution.Preparation.CallId);
    }

    [Fact]
    public async Task ClaimStoreFailure_DoesNotExecuteAndDecisionCanResumeBeforeAnyClaimExists()
    {
        CountingToolExecutor executor = new();
        FaultInjectingApprovalStore approvalStore = new(new InMemoryApprovalStore());
        approvalStore.FailNextClaim();
        ResumeScenario scenario = CreateScenario(executor, approvalStore: approvalStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        ApprovalResumeRequest request = CreateApprovedRequest(pending);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request));

        Assert.Contains("simulated claim persistence failure", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(
            ApprovalDecisionKind.Approved,
            (await approvalStore.GetResolutionAsync(pending.PendingApproval!.ApprovalId))?.Decision);
        Assert.Null(await approvalStore.GetContinuationAsync(pending.PendingApproval.ApprovalId));

        AgentRunResult recovered = await scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request);

        Assert.True(recovered.IsCompleted);
        Assert.Equal(1, executor.ExecutionCount);
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await approvalStore.GetContinuationAsync(pending.PendingApproval.ApprovalId))?.State);
    }

    [Fact]
    public async Task ApprovalChangedBeforeDecisionCas_IsRejectedWithoutExecutingToolPayload()
    {
        CountingToolExecutor executor = new();
        FaultInjectingApprovalStore approvalStore = new(new InMemoryApprovalStore())
        {
            MutateBeforeDecision = true
        };
        ResumeScenario scenario = CreateScenario(executor, approvalStore: approvalStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));

        Assert.Contains("changed before its decision", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Null(await approvalStore.GetResolutionAsync(pending.PendingApproval!.ApprovalId));
        Assert.Null(await approvalStore.GetContinuationAsync(pending.PendingApproval.ApprovalId));
        ApprovalRequest? current = await approvalStore.GetAsync(pending.PendingApproval.ApprovalId);
        Assert.Equal("{}", current?.ToolCall?.ArgumentsJson);
    }

    [Fact]
    public async Task CompletionStoreFailure_AfterToolReturnLeavesClaimedAndRejectsReplay()
    {
        CountingToolExecutor executor = new();
        FaultInjectingApprovalStore approvalStore = new(new InMemoryApprovalStore())
        {
            FailCompletion = true
        };
        ResumeScenario scenario = CreateScenario(executor, approvalStore: approvalStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        ApprovalResumeRequest request = CreateApprovedRequest(pending);

        InvalidOperationException completionFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request));

        Assert.Contains("simulated completion persistence failure", completionFailure.Message, StringComparison.Ordinal);
        Assert.Equal(1, executor.ExecutionCount);
        ApprovalContinuation? continuation = await approvalStore.GetContinuationAsync(
            pending.PendingApproval!.ApprovalId);
        Assert.Equal(ApprovalContinuationState.Claimed, continuation?.State);
        Assert.Null(continuation?.AppliedAtUtc);

        InvalidOperationException replay = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, request));
        Assert.Contains("AlreadyClaimed", replay.Message, StringComparison.Ordinal);
        Assert.Contains("TerminalResultAvailable", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, executor.ExecutionCount);
    }

    [Fact]
    public async Task ThreadUpdateFailure_AfterClaimLeavesUnknownClaimAndDoesNotExecuteTool()
    {
        CountingToolExecutor executor = new();
        FaultInjectingThreadStateStore threadStore = new(new InMemoryThreadStateStore());
        ResumeScenario scenario = CreateScenario(executor, threadStore: threadStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        threadStore.FailNextStatusUpdate();

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));

        Assert.Contains("simulated thread update failure", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(
            ApprovalContinuationState.Claimed,
            (await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
                pending.PendingApproval!.ApprovalId))?.State);

        InvalidOperationException replay = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));
        Assert.Contains("EvidenceInsufficient", replay.Message, StringComparison.Ordinal);
        Assert.Equal(0, executor.ExecutionCount);
    }

    [Fact]
    public async Task CheckpointFailure_AfterToolReturnLeavesContinuationClaimed()
    {
        CountingToolExecutor executor = new();
        FaultInjectingThreadStateStore threadStore = new(new InMemoryThreadStateStore());
        ResumeScenario scenario = CreateScenario(executor, threadStore: threadStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        threadStore.FailNextCheckpointSave();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));

        Assert.Equal(1, executor.ExecutionCount);
        Assert.Equal(
            ApprovalContinuationState.Claimed,
            (await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
                pending.PendingApproval!.ApprovalId))?.State);

        InvalidOperationException replay = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));
        Assert.Contains("TerminalResultAvailable", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, executor.ExecutionCount);
    }

    [Fact]
    public async Task MissingToolResultProjection_AfterTerminalEvidenceNeverReexecutesTool()
    {
        CountingToolExecutor executor = new();
        FaultInjectingConversationStore conversationStore = new(new InMemoryConversationStore());
        ResumeScenario scenario = CreateScenario(executor, conversationStore: conversationStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        conversationStore.FailNextToolProjection();

        InvalidOperationException projectionFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));

        Assert.Contains("simulated ToolResult projection failure", projectionFailure.Message, StringComparison.Ordinal);
        Assert.Equal(1, executor.ExecutionCount);
        ToolExecutionState terminal = Assert.Single(
            await scenario.ToolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(ApprovalId: pending.PendingApproval!.ApprovalId)));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, terminal.Lifecycle);

        InvalidOperationException replay = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(
                scenario.Agent,
                CreateApprovedRequest(pending)));
        Assert.Contains("TerminalResultAvailable", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, executor.ExecutionCount);
    }

    [Fact]
    public async Task ConcurrentApprovedAndRejectedResume_ExecutionMatchesAuthoritativeDecision()
    {
        CountingToolExecutor executor = new();
        ResumeScenario scenario = CreateScenario(executor);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        ApprovalResumeRequest approved = CreateApprovedRequest(pending);
        ApprovalResumeRequest rejected = approved with { Decision = ApprovalDecisionKind.Rejected };

        (ResumeAttempt approvedAttempt, ResumeAttempt rejectedAttempt) = await RaceAsync(
            () => CaptureAsync(() => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, approved)),
            () => CaptureAsync(() => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, rejected)));

        Assert.Single(new[] { approvedAttempt, rejectedAttempt }, attempt => attempt.Result is not null);
        Assert.Single(new[] { approvedAttempt, rejectedAttempt }, attempt => attempt.Error is not null);
        ApprovalResolution? resolution = await scenario.AuthoritativeApprovalStore.GetResolutionAsync(
            pending.PendingApproval!.ApprovalId);
        Assert.NotNull(resolution);
        Assert.Equal(
            resolution.Decision == ApprovalDecisionKind.Approved ? 1 : 0,
            executor.ExecutionCount);
        ApprovalContinuation? continuation = await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
            pending.PendingApproval.ApprovalId);
        if (resolution.Decision == ApprovalDecisionKind.Approved)
        {
            Assert.Equal(ApprovalContinuationState.Applied, continuation?.State);
        }
        else
        {
            Assert.Null(continuation);
        }
    }

    [Fact]
    public async Task RejectedResume_IsPerCallAndNeverClaimsOrExecutesTool()
    {
        CountingToolExecutor executor = new();
        ResumeScenario scenario = CreateScenario(executor);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        ApprovalResumeRequest rejected = CreateApprovedRequest(pending) with
        {
            Decision = ApprovalDecisionKind.Rejected
        };

        AgentRunResult result = await scenario.Runtime.ResumeApprovalAsync(scenario.Agent, rejected);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.ResumeApprovalAsync(scenario.Agent, rejected));

        Assert.True(result.IsCompleted);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(
            ApprovalDecisionKind.Rejected,
            (await scenario.AuthoritativeApprovalStore.GetResolutionAsync(
                pending.PendingApproval!.ApprovalId))?.Decision);
        Assert.Null(await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
            pending.PendingApproval.ApprovalId));
    }

    [Fact]
    public async Task Convergence_ApprovalContinuationPreservesExistingMultiToolProtocolHistory()
    {
        const string threadId = "thread-approval-resume";
        InMemoryConversationStore conversationStore = new();
        ToolCall historyCallA = new("call-history-a", "history.tool", "{}");
        ToolCall historyCallB = new("call-history-b", "history.tool", "{}");
        await conversationStore.AppendMessageAsync(
            threadId,
            MultimodalMessageFactory.Text(MessageRole.User, "previous multi-tool request"));
        await conversationStore.AppendMessageAsync(
            threadId,
            MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                "",
                toolCalls: new[] { historyCallA, historyCallB }));
        await conversationStore.AppendMessageAsync(
            threadId,
            MultimodalMessageFactory.ToolResult(
                new ToolResult(historyCallA.CallId, historyCallA.ToolId, true, "a")));
        await conversationStore.AppendMessageAsync(
            threadId,
            MultimodalMessageFactory.ToolResult(
                new ToolResult(historyCallB.CallId, historyCallB.ToolId, true, "b")));

        ResumeScenario scenario = CreateScenario(
            new CountingToolExecutor(),
            conversationStore: conversationStore);
        AgentRunResult pending = await CreatePendingApprovalAsync(scenario);
        AgentRunResult completed = await scenario.Runtime.ResumeApprovalAsync(
            scenario.Agent,
            CreateApprovedRequest(pending));

        IReadOnlyList<MultimodalMessage> raw = await conversationStore.GetMessagesAsync(
            threadId,
            int.MaxValue);
        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            raw,
            targetMessageCount: raw.Count - 1);

        Assert.True(completed.IsCompleted);
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await scenario.AuthoritativeApprovalStore.GetContinuationAsync(
                pending.PendingApproval!.ApprovalId))?.State);
        Assert.Contains(selection.Messages, message =>
            message.ToolCalls?.Select(call => call.CallId).SequenceEqual(
                new[] { historyCallA.CallId, historyCallB.CallId }) == true);
        Assert.Equal(3, selection.Messages.Count(message => message.Role == MessageRole.Tool));
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    private static ResumeScenario CreateScenario(
        IToolExecutor executor,
        IApprovalStore? approvalStore = null,
        IThreadStateStore? threadStore = null,
        IConversationStore? conversationStore = null)
    {
        IConversationStore selectedConversationStore = conversationStore ?? new InMemoryConversationStore();
        IThreadStateStore selectedThreadStore = threadStore ?? new InMemoryThreadStateStore();
        IApprovalStore selectedApprovalStore = approvalStore ?? new InMemoryApprovalStore();
        InMemoryToolExecutionStateStore toolExecutionStateStore = new();
        QueuedModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval required."),
                new[] { new ToolCall("call-claim", "claim.tool", "{}") }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Continuation completed."),
                Array.Empty<ToolCall>())
        });
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-approval-resume",
            "Approval Resume",
            "Test approval claims.");
        DefaultAgentWorkflowRuntime runtime = new(
            selectedConversationStore,
            selectedThreadStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "claim.tool",
                    "Claim Tool",
                    "A deterministic high-risk tool.",
                    ToolRiskLevel.High,
                    RequiresConfirmation: true)
            }),
            executor,
            selectedApprovalStore,
            new DefaultMemoryContextPipeline(
                selectedConversationStore,
                embeddingGenerator: null,
                vectorMemoryStore: null,
                memoryAccessPolicy: null,
                memoryAccessRecorder: null,
                new AuthorityDerivedToolCallProtocolCompletionComposer(
                    selectedApprovalStore,
                    toolExecutionStateStore),
                logger: null),
            null,
            toolExecutionStateStore);

        return new ResumeScenario(runtime, selectedApprovalStore, toolExecutionStateStore, agent);
    }

    private static async Task<AgentRunResult> CreatePendingApprovalAsync(ResumeScenario scenario)
    {
        AgentRunResult result = await scenario.Runtime.RunAsync(
            scenario.Agent,
            new AgentRunRequest(
                "session-approval-resume",
                MultimodalMessageFactory.Text(MessageRole.User, "run the protected tool"),
                "thread-approval-resume"));
        Assert.NotNull(result.PendingApproval);
        return result;
    }

    private static ApprovalResumeRequest CreateApprovedRequest(AgentRunResult pending) =>
        new(
            pending.Session.SessionId,
            pending.Thread.ThreadId,
            pending.PendingApproval!.ApprovalId,
            ApprovalDecisionKind.Approved);

    private static async Task<ResumeAttempt> CaptureAsync(Func<Task<AgentRunResult>> operation)
    {
        try
        {
            return new ResumeAttempt(await operation(), null);
        }
        catch (Exception exception)
        {
            return new ResumeAttempt(null, exception);
        }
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

        Task<T> firstTask = StartAsync(first);
        Task<T> secondTask = StartAsync(second);
        await Task.WhenAll(firstTask, secondTask);
        return (await firstTask, await secondTask);
    }

    private sealed record ResumeScenario(
        DefaultAgentWorkflowRuntime Runtime,
        IApprovalStore AuthoritativeApprovalStore,
        InMemoryToolExecutionStateStore ToolExecutionStateStore,
        AgentProfile Agent);

    private sealed record ResumeAttempt(AgentRunResult? Result, Exception? Error);

    private sealed class QueuedModelClient : IModelClient
    {
        private readonly ConcurrentQueue<ModelCompletionResponse> _responses;

        public QueuedModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new ConcurrentQueue<ModelCompletionResponse>(responses);
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!_responses.TryDequeue(out ModelCompletionResponse? response))
            {
                throw new InvalidOperationException("No fake model responses remain.");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        private int _executionCount;

        public int ExecutionCount => Volatile.Read(ref _executionCount);

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "executed"));
        }
    }

    private sealed class BlockingToolExecutor : IToolExecutor
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executionCount;

        public Task Started => _started.Task;

        public int ExecutionCount => Volatile.Read(ref _executionCount);

        public void Release() => _release.TrySetResult();

        public async Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new ToolResult(toolCall.CallId, toolCall.ToolId, true, "executed");
        }
    }

    private sealed class FaultInjectingApprovalStore : IApprovalStore
    {
        private readonly IApprovalStore _inner;
        private int _claimFailuresRemaining;

        public FaultInjectingApprovalStore(IApprovalStore inner)
        {
            _inner = inner;
        }

        public bool FailCompletion { get; init; }

        public bool MutateBeforeDecision { get; init; }

        public void FailNextClaim() => Interlocked.Exchange(ref _claimFailuresRemaining, 1);

        public Task SaveAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
            _inner.SaveAsync(request, cancellationToken);

        public Task<ApprovalRequest?> GetAsync(string approvalId, CancellationToken cancellationToken = default) =>
            _inner.GetAsync(approvalId, cancellationToken);

        public Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default) =>
            _inner.QueryAsync(query, cancellationToken);

        public async Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
            ApprovalRequest expectedApproval,
            ApprovalResolution resolution,
            CancellationToken cancellationToken = default)
        {
            if (MutateBeforeDecision)
            {
                return new ApprovalDecisionCommitResult(
                    ApprovalDecisionCommitOutcome.ApprovalChanged);
            }

            return await _inner.TryRecordDecisionAsync(
                expectedApproval,
                resolution,
                cancellationToken);
        }

        public Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
            ApprovalContinuationClaimRequest claim,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _claimFailuresRemaining, 0) == 1)
            {
                throw new InvalidOperationException("simulated claim persistence failure");
            }

            return _inner.TryClaimContinuationAsync(claim, cancellationToken);
        }

        public Task<ApprovalResolution?> GetResolutionAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            _inner.GetResolutionAsync(approvalId, cancellationToken);

        public Task<ApprovalContinuation?> GetContinuationAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            _inner.GetContinuationAsync(approvalId, cancellationToken);

        public Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
            ApprovalContinuationClaimIdentity claim,
            DateTimeOffset appliedAtUtc,
            CancellationToken cancellationToken = default)
        {
            if (FailCompletion)
            {
                throw new InvalidOperationException("simulated completion persistence failure");
            }

            return _inner.TryMarkContinuationAppliedAsync(claim, appliedAtUtc, cancellationToken);
        }
    }

    private sealed class FaultInjectingThreadStateStore : IThreadStateStore
    {
        private readonly IThreadStateStore _inner;
        private int _statusFailuresRemaining;
        private int _checkpointFailuresRemaining;

        public FaultInjectingThreadStateStore(IThreadStateStore inner)
        {
            _inner = inner;
        }

        public void FailNextStatusUpdate() => Interlocked.Exchange(ref _statusFailuresRemaining, 1);

        public void FailNextCheckpointSave() => Interlocked.Exchange(ref _checkpointFailuresRemaining, 1);

        public Task<ConversationThread> GetOrCreateAsync(
            SessionDescriptor session,
            string? threadId = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default) =>
            _inner.GetOrCreateAsync(session, threadId, metadata, cancellationToken);

        public Task<ConversationThread?> GetAsync(
            string threadId,
            CancellationToken cancellationToken = default) =>
            _inner.GetAsync(threadId, cancellationToken);

        public Task<IReadOnlyList<ConversationThread>> QueryAsync(
            ConversationThreadQuery query,
            CancellationToken cancellationToken = default) =>
            _inner.QueryAsync(query, cancellationToken);

        public Task<ConversationThread> UpdateStatusAsync(
            string threadId,
            ConversationThreadStatus status,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _statusFailuresRemaining, 0) == 1)
            {
                throw new InvalidOperationException("simulated thread update failure");
            }

            return _inner.UpdateStatusAsync(threadId, status, cancellationToken);
        }

        public Task SaveCheckpointAsync(
            WorkflowCheckpoint checkpoint,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _checkpointFailuresRemaining, 0) == 1)
            {
                throw new InvalidOperationException("simulated checkpoint persistence failure");
            }

            return _inner.SaveCheckpointAsync(checkpoint, cancellationToken);
        }

        public Task<WorkflowCheckpoint?> GetCheckpointAsync(
            string checkpointId,
            CancellationToken cancellationToken = default) =>
            _inner.GetCheckpointAsync(checkpointId, cancellationToken);

        public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
            string threadId,
            CancellationToken cancellationToken = default) =>
            _inner.GetLatestCheckpointAsync(threadId, cancellationToken);
    }

    private sealed class FaultInjectingConversationStore : IConversationStore
    {
        private readonly IConversationStore _inner;
        private int _toolProjectionFailuresRemaining;

        public FaultInjectingConversationStore(IConversationStore inner) => _inner = inner;

        public void FailNextToolProjection() =>
            Interlocked.Exchange(ref _toolProjectionFailuresRemaining, 1);

        public Task<SessionDescriptor> GetOrCreateSessionAsync(
            string sessionId,
            AgentProfile agent,
            CancellationToken cancellationToken = default) =>
            _inner.GetOrCreateSessionAsync(sessionId, agent, cancellationToken);

        public Task<SessionDescriptor?> GetSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            _inner.GetSessionAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
            SessionQuery query,
            CancellationToken cancellationToken = default) =>
            _inner.QuerySessionsAsync(query, cancellationToken);

        public Task AppendMessageAsync(
            string threadId,
            MultimodalMessage message,
            CancellationToken cancellationToken = default)
        {
            if (message.Role == MessageRole.Tool &&
                Interlocked.Exchange(ref _toolProjectionFailuresRemaining, 0) == 1)
            {
                throw new InvalidOperationException("simulated ToolResult projection failure");
            }

            return _inner.AppendMessageAsync(threadId, message, cancellationToken);
        }

        public Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
            string threadId,
            int take,
            CancellationToken cancellationToken = default) =>
            _inner.GetMessagesAsync(threadId, take, cancellationToken);
    }
}
