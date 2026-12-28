using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionManagedExitTests
{
    private static readonly AgentExecutionScope Scope = new("managed-exit-session", "managed-exit-agent");

    [Fact]
    public void HighLevelStartAndContinue_DoNotAcceptCallerCertifiedBoundaryFacts()
    {
        Type[] forbidden = [typeof(WorkflowCheckpoint), typeof(RunExitReceipt), typeof(ExecutionAuthoritySeal),
            typeof(ExecutionBoundaryCommitRequest), typeof(ToolExecutionState)];
        foreach (Type request in new[] { typeof(AgentExecutionStartRequest), typeof(AgentExecutionContinuationRequest) })
        {
            Assert.DoesNotContain(request.GetProperties(), property => forbidden.Contains(property.PropertyType));
            Assert.DoesNotContain(request.GetProperties(), property => property.Name.Contains("Digest", StringComparison.Ordinal) ||
                property.Name.Contains("AssociationsComplete", StringComparison.Ordinal) || property.Name.Contains("Outcome", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task FreshStart_ThenTwoExplicitResumes_ProduceThreeDistinctAcceptedBoundaries()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, start.Disposition);
        await f.WaitForJobAsync(start.Job!.JobId, AgentRunJobStatus.Completed);
        List<string> runs = new();
        List<string> exits = new();
        for (int activation = 1; activation <= 3; activation++)
        {
            AgentExecutionSnapshot current = await f.CurrentAsync();
            RunExitReceipt exit = Assert.IsType<RunExitReceipt>(current.AcceptedExitReceipt);
            Assert.Equal(ExecutionExitClassification.Returned, exit.Classification);
            Assert.Equal(ExecutionAdmissionPhase.Closed, current.Admission!.Phase);
            Assert.Equal(AgentExecutionLifecycleState.Active, current.Record.LifecycleState);
            Assert.NotNull(exit.CheckpointBinding);
            Assert.Empty(exit.AuthoritySeal.BlockingReferenceIds);
            Assert.True(exit.AuthoritySeal.References.AssociationsComplete);
            runs.Add(exit.RunId);
            exits.Add(exit.ExitReceiptId);
            Assert.Equal(activation, current.ExitReceipts.Count);
            if (activation == 3) break;
            AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(await f.ContinueRequestAsync("next-" + activation));
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, next.Disposition);
            await f.WaitForJobAsync(next.Job!.JobId, AgentRunJobStatus.Completed);
        }
        Assert.Equal(3, runs.Distinct().Count());
        Assert.Equal(3, exits.Distinct().Count());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(3, (await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId))).Count);
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(start.Job.JobId, retry.Job!.JobId);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(3, (await f.CurrentAsync()).ExitReceipts.Count);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    [InlineData(ApprovalDecisionKind.Cancelled)]
    public async Task ApprovalWait_AutomaticYield_ContinuationPreservesOriginalAuthority(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync(approval: true);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, start.Disposition);
        await f.WaitForJobAsync(start.Job!.JobId, AgentRunJobStatus.WaitingForApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        Assert.Equal(ExecutionAdmissionPhase.Yielded, waiting.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.WaitingForApproval, waiting.Record.LifecycleState);
        Assert.Equal(ExecutionExitClassification.WaitingForApproval, waiting.AcceptedExitReceipt!.Classification);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.Kernel.GetJobResultAsync(start.Job.JobId))!.PendingApproval);
        Assert.Equal(0, f.Tool.Calls);
        AgentExecutionContinuationRequest request = await f.ContinueRequestAsync("approval", approval, decision);
        Assert.Equal(AgentExecutionContinuationDisposition.NeedApproval, (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        Assert.Null(await ((IApprovalStore)f.Store).GetContinuationAsync(approval.ApprovalId));
        string code = ApprovalResolutionCodes.FromDecision(decision);
        Dictionary<string, string> metadata = new(approval.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        await ((IApprovalStore)f.Store).TryRecordDecisionAsync(approval, new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
        AgentExecutionContinuationResult prematureNormal = await f.Kernel.ContinueAgentExecutionAsync(await f.ContinueRequestAsync("wrong-intent"));
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, prematureNormal.Disposition);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        AgentExecutionContinuationResult continuation = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, continuation.Disposition);
        await f.WaitForJobAsync(continuation.Job!.JobId, AgentRunJobStatus.Completed);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.True(after.Admission!.Phase == ExecutionAdmissionPhase.Closed,
            System.Text.Json.JsonSerializer.Serialize(after.Admission.Boundary));
        Assert.Equal(2, after.ExitReceipts.Count);
        Assert.NotEqual(waiting.AcceptedExitReceipt.ExitReceiptId, after.AcceptedExitReceipt!.ExitReceiptId);
        ApprovalContinuation? claim = await ((IApprovalStore)f.Store).GetContinuationAsync(approval.ApprovalId);
        if (decision == ApprovalDecisionKind.Approved)
            Assert.Equal(ApprovalContinuationState.Applied, Assert.IsType<ApprovalContinuation>(claim).State);
        else
            Assert.Null(claim);
        IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId));
        if (decision == ApprovalDecisionKind.Approved)
        {
            Assert.Equal(1, f.Tool.Calls);
            Assert.Single(effects);
        }
        else
        {
            Assert.Equal(0, f.Tool.Calls);
            Assert.Empty(effects);
            Assert.DoesNotContain(await ((IConversationStore)f.Store).GetMessagesAsync("thread", 100), message => message.Role == MessageRole.Tool);
        }
        Assert.Equal(2, f.Model.Calls);
        AgentExecutionContinuationResult third = await f.Kernel.ContinueAgentExecutionAsync(await f.ContinueRequestAsync("after-decision"));
        Assert.True(third.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            third.Disposition + ": " + string.Join(", ", third.Issues));
        await f.WaitForJobAsync(third.Job!.JobId, AgentRunJobStatus.Completed);
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(ExecutionAdmissionPhase.Closed, final.Admission!.Phase);
        Assert.Equal(3, final.ExitReceipts.Count);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tool.Calls);
    }

    [Fact]
    public async Task BoundaryCommitted_BeforeJobTerminal_SuccessorRemainsBlocked()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.HoldExit = true;
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        try
        {
            await f.ExitCommitted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot committed = await f.CurrentAsync();
            Assert.NotNull(committed.AcceptedExitReceipt);
            Assert.Equal(ExecutionAdmissionPhase.Closed, committed.Admission!.Phase);
            Assert.Equal(AgentRunJobStatus.Running, (await f.Jobs.GetAsync(start.Job!.JobId))!.Status);
            AgentExecutionContinuationResult blocked = await f.Kernel.ContinueAgentExecutionAsync(await f.ContinueRequestAsync("premature"));
            Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, blocked.Disposition);
            Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
            AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
            Assert.Equal(start.Job.JobId, retry.Job!.JobId);
            Assert.Equal(1, f.Model.Calls);
            Assert.Single((await f.CurrentAsync()).ExitReceipts);
        }
        finally { f.ReleaseExit.TrySetResult(); }
        await f.WaitForJobAsync(start.Job!.JobId, AgentRunJobStatus.Completed);
    }

    [Fact]
    public async Task UnknownOriginalToolEffect_CannotProduceNormalClosedBoundaryOrSuccessor()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Hold = true;
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            AgentExecutionSnapshot running = await f.CurrentAsync();
            IToolExecutionStateStore tools = f.Store;
            await tools.TryPrepareAsync(new("unknown-effect", ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId,
                running.Admission!.RunId, 1, 0, "test.tool", "unknown-call", "{}", DateTimeOffset.UtcNow));
            await tools.TryStartAsync(new("unknown-effect", "claim", DateTimeOffset.UtcNow));
        }
        finally { f.Model.Release.TrySetResult(); }
        await f.ExitCommitted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, current.Record.LifecycleState);
        Assert.NotEqual(ExecutionAdmissionPhase.Closed, current.Admission!.Phase);
        Assert.True(current.AcceptedExitReceipt is null || current.AcceptedExitReceipt.Classification == ExecutionExitClassification.UnsettledEffect);
        AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "unsafe", current.Record.Version,
            current.AcceptedExitReceipt?.ExitReceiptId ?? "absent", ExecutionContinuationIntent.NormalResume, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "next"), "thread")));
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, next.Disposition);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task G_CompletedCheckpointWriteLost_JobTerminalDoesNotAuthorizeResume()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Checkpoints.FailCompletedSave = true;
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        await f.Checkpoints.FailedSave.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await f.ExitCommitted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await f.WaitForJobAsync(start.Job!.JobId, AgentRunJobStatus.Failed);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.NotEqual(ExecutionAdmissionPhase.Closed, current.Admission!.Phase);
        Assert.DoesNotContain(current.ExitReceipts, receipt => receipt.Classification == ExecutionExitClassification.Returned);
        AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "cannot-resume", current.Record.Version,
            current.AcceptedExitReceipt?.ExitReceiptId ?? "missing", ExecutionContinuationIntent.NormalResume, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "next"), "thread")));
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, next.Disposition);
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        Assert.True(retry.Job is null || retry.Job.JobId == start.Job!.JobId);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(1, f.Model.Calls);
    }

    [Fact]
    public async Task H_CheckpointPersisted_CommitInterrupted_RetryDoesNotReplayRuntime()
    {
        await using Fixture f = await Fixture.CreateAsync();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionBoundaryCoordinator!.ManagedExitStageObserver = stage =>
        {
            if (stage == "BeforeCommit")
            {
                reached.TrySetResult();
                throw new IOException("Injected crash before boundary commit.");
            }
            return Task.CompletedTask;
        };
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.NotNull(current.Admission!.Boundary!.ObservedCheckpoint);
        Assert.Null(current.AcceptedExitReceipt);
        Assert.NotEqual(ExecutionAdmissionPhase.Closed, current.Admission.Phase);
        bool dispatched = false;
        ExecutionAdmissionWriteResult staleDispatch = await ((IAgentExecutionBoundaryStore)f.Store).TryDispatchWorkAsync(
            new(ExecutionBoundaryRules.CreateFence(current), "late-model", ExecutionWorkKind.Model), () => dispatched = true);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, staleDispatch.Outcome);
        Assert.False(dispatched);
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.StartRequest);
        Assert.True(retry.Job is null || retry.Job.JobId == start.Job!.JobId);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(current.Admission.AdmissionId, (await f.CurrentAsync()).Admission!.AdmissionId);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Managed exit", "Test");
        public AgentKernel Kernel { get; private set; } = null!;
        public Model Model { get; } = new();
        public Tool Tool { get; } = new();
        public IAgentRunJobStore Jobs => Store;
        public CheckpointStore Checkpoints { get; private set; } = null!;
        public AgentExecutionStartRequest StartRequest { get; private set; } = null!;
        public bool HoldExit { get; set; }
        public TaskCompletionSource ExitCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Fixture> CreateAsync(bool approval = false)
        {
            Fixture f = new();
            f.Model.RequestApproval = approval;
            f.Checkpoints = new(f.Store);
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store)
                .WithThreadStateStore(f.Checkpoints)
                .WithModelClient(f.Model).WithToolExecutor(f.Tool)
                .WithToolCatalog(new StaticToolCatalog([new ToolDefinition("test.tool", "Tool", "Test", ToolRiskLevel.High)])).BuildAsync();
            f.Kernel.ExecutionBoundaryCoordinator!.ManagedExitStageObserver = async stage =>
            {
                if (stage == "Committed")
                {
                    f.ExitCommitted.TrySetResult();
                    if (f.HoldExit) await f.ReleaseExit.Task;
                }
            };
            SessionDescriptor session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Store.GetOrCreateAsync(session, "thread");
            await f.Kernel.CreateAgentExecutionAsync(new(Scope, "execution", "goal", "thread"));
            f.StartRequest = new(Scope, "execution", "start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial"), "thread"));
            return f;
        }

        public async Task<AgentExecutionSnapshot> CurrentAsync() => Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, "execution"));
        public async Task<AgentExecutionContinuationRequest> ContinueRequestAsync(string id, ApprovalRequest? approval = null, ApprovalDecisionKind decision = ApprovalDecisionKind.Approved)
        {
            AgentExecutionSnapshot current = await CurrentAsync();
            return new(Scope, "execution", id, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
                approval is null ? ExecutionContinuationIntent.NormalResume : ExecutionContinuationIntent.ApprovalContinuation, Agent,
                RunRequest: approval is null ? new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, id), "thread") : null,
                ApprovalRequest: approval is null ? null : new(Scope.SessionId, "thread", approval.ApprovalId, decision));
        }
        public async Task WaitForJobAsync(string id, AgentRunJobStatus expected)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Jobs.GetAsync(id));
                if (job.Status == expected) return;
                Assert.False(job.Status is AgentRunJobStatus.Failed or AgentRunJobStatus.Cancelled, job.Error);
                if (timeout.IsCancellationRequested)
                {
                    AgentExecutionSnapshot state = await CurrentAsync();
                    Assert.Fail($"Job {job.Status}; admission {state.Admission?.Phase}; execution {state.Record.LifecycleState}; boundary {System.Text.Json.JsonSerializer.Serialize(state.Admission?.Boundary)}");
                }
                await Task.Delay(10);
            }
        }
        public async ValueTask DisposeAsync()
        {
            Model.Release.TrySetResult();
            ReleaseExit.TrySetResult();
            await Kernel.DisposeAsync();
        }
    }

    private sealed class Model : IModelClient
    {
        public int Calls { get; private set; }
        public bool RequestApproval { get; set; }
        public bool Hold { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Entered.TrySetResult();
            if (Hold) await Release.Task.WaitAsync(cancellationToken);
            if (RequestApproval && Calls == 1)
            {
                ToolCall call = new("call", "test.tool", "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [call]), [call]);
            }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []);
        }
    }

    private sealed class Tool : IToolExecutor
    {
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "done")); }
    }

    private sealed class CheckpointStore(IThreadStateStore inner) : IThreadStateStore
    {
        public bool FailCompletedSave { get; set; }
        public TaskCompletionSource FailedSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ConversationThread> GetOrCreateAsync(SessionDescriptor session, string? id = null, IReadOnlyDictionary<string, string>? metadata = null, CancellationToken ct = default) => inner.GetOrCreateAsync(session, id, metadata, ct);
        public Task<ConversationThread?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<ConversationThread>> QueryAsync(ConversationThreadQuery query, CancellationToken ct = default) => inner.QueryAsync(query, ct);
        public Task<ConversationThread> UpdateStatusAsync(string id, ConversationThreadStatus status, CancellationToken ct = default) => inner.UpdateStatusAsync(id, status, ct);
        public Task SaveCheckpointAsync(WorkflowCheckpoint checkpoint, CancellationToken ct = default)
        {
            if (FailCompletedSave && checkpoint.Kind == WorkflowCheckpointKind.Completed)
            {
                FailedSave.TrySetResult();
                throw new IOException("Injected loss before trusted completed checkpoint persistence.");
            }
            return inner.SaveCheckpointAsync(checkpoint, ct);
        }
        public Task<WorkflowCheckpoint?> GetCheckpointAsync(string id, CancellationToken ct = default) => inner.GetCheckpointAsync(id, ct);
        public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(string id, CancellationToken ct = default) => inner.GetLatestCheckpointAsync(id, ct);
    }
}
