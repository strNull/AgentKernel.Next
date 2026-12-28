using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionContinuationCoordinatorTests
{
    private static readonly AgentExecutionScope Scope = new("continuation-session", "continuation-agent");

    [Fact]
    public async Task NormalResume_SubmitsOnlyDurableJob_ExactRetryNeverResubmits()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        int submits = 0;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage => { if (stage == ExecutionContinuationStage.Submitting) submits++; return Task.CompletedTask; };
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        Assert.Equal(AgentRunJobStatus.Queued, first.Job!.Status);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tools.Calls);
        long version = (await f.CurrentAsync()).Record.Version;
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(first.Job.JobId, retry.Job!.JobId);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(1, submits);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Accepted)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    [InlineData((int)ExecutionContinuationStage.JobSubmitted)]
    public async Task CrashAfterDurableStage_SameRequestUsesOriginalIdentities(int crashStage)
    {
        ExecutionContinuationStage crashAt = (ExecutionContinuationStage)crashStage;
        await using Fixture f = await Fixture.CreateAsync(approval: true);
        await f.RecordDecisionAsync(ApprovalDecisionKind.Approved);
        AgentExecutionContinuationRequest request = await f.RequestAsync(ApprovalDecisionKind.Approved);
        int submits = 0;
        bool crashed = false;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage =>
        {
            if (stage == ExecutionContinuationStage.Submitting) submits++;
            if (!crashed && stage == crashAt) { crashed = true; throw new IOException("Simulated process loss after durable write"); }
            return Task.CompletedTask;
        };
        try { await f.Kernel.ContinueAgentExecutionAsync(request); } catch (IOException) { }
        Assert.True(crashed);
        ExecutionContinuationRecord bound = Assert.IsType<ExecutionContinuationRecord>(await ((IAgentExecutionContinuationStore)f.Store).GetContinuationAsync(Scope, "execution", "request"));
        f.Kernel.ExecutionContinuationCoordinator.Observer = stage => { if (stage == ExecutionContinuationStage.Submitting) submits++; return Task.CompletedTask; };
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(bound.Plan, retry.Request!.Plan);
        Assert.Equal(1, submits);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tools.Calls);
    }

    [Fact]
    public async Task RunningJobRetry_DoesNotCallSubmitOrReplaceWorkerLease()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        int submits = 0;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage => { if (stage == ExecutionContinuationStage.Submitting) submits++; return Task.CompletedTask; };
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        IAgentRunJobStore jobs = f.Store;
        AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(await jobs.TryAcquireAsync(first.Job!.JobId, "worker", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow));
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(acquired.JobId, retry.Job!.JobId);
        Assert.Equal(acquired.Attempt, retry.Job.Attempt);
        Assert.Equal("worker", retry.Job.OwnerId);
        Assert.Equal(1, submits);
        Assert.Equal(1, f.Model.Calls);
    }

    [Fact]
    public async Task ActualWorkerInsideModel_RetryReturnsExistingJobWithoutResubmit()
    {
        await using Fixture f = await Fixture.CreateAsync(actualWorker: true);
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        f.Model.HoldContinuation = true;
        int submits = 0;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage => { if (stage == ExecutionContinuationStage.Submitting) submits++; return Task.CompletedTask; };
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        try
        {
            await f.Kernel.DispatchQueuedJobsAsync(new());
            await f.Model.ContinuationEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
            Assert.Equal(first.Job!.JobId, retry.Job!.JobId);
            Assert.Equal(AgentRunJobStatus.Running, retry.Job.Status);
            Assert.Equal(2, f.Model.Calls);
            Assert.Equal(1, submits);
        }
        finally { f.Model.ReleaseContinuation.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualWorkerInsideTool_DiagnosisAndRetryPreserveNormalOrApprovalDelivery(bool approval)
    {
        await using Fixture f = await Fixture.CreateAsync(approval: approval, actualWorker: true, holdInsideTool: true);
        if (approval) await f.RecordDecisionAsync(ApprovalDecisionKind.Approved);
        AgentExecutionContinuationRequest request = await f.RequestAsync(approval ? ApprovalDecisionKind.Approved : null);
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        try
        {
            await f.Kernel.DispatchQueuedJobsAsync(new());
            await f.Tools.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot before = await f.CurrentAsync();
            AgentRunJobDescriptor beforeJob = Assert.IsType<AgentRunJobDescriptor>(
                await ((IAgentRunJobStore)f.Store).GetAsync(first.Job!.JobId));
            ToolExecutionState effect = Assert.Single(await ((IToolExecutionStateStore)f.Store)
                .QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
            Assert.Equal(ToolExecutionLifecycleState.Started, effect.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
            Assert.Equal(first.Request!.Plan.RunId, effect.Preparation.RunId);
            Assert.Equal(approval ? ToolExecutionSourceKind.ApprovedContinuation : ToolExecutionSourceKind.Direct,
                effect.Preparation.SourceKind);
            Assert.NotNull(effect.StartClaimId);
            Assert.Null(effect.Result);
            Assert.Equal(AgentRunJobStatus.Running, beforeJob.Status);
            Assert.False(string.IsNullOrWhiteSpace(beforeJob.OwnerId));
            Assert.True(beforeJob.LeaseUntilUtc > DateTimeOffset.UtcNow);
            Assert.True(beforeJob.Attempt > 0);
            Assert.Equal(approval ? AgentRunJobKind.ResumeApproval : AgentRunJobKind.Run, beforeJob.Kind);
            string beforeAuthority = JsonSerializer.Serialize(before);
            string beforeJobAuthority = JsonSerializer.Serialize(beforeJob);
            string? beforeApprovalClaim = approval ? JsonSerializer.Serialize(
                await ((IApprovalStore)f.Store).GetContinuationAsync(f.Approval!.ApprovalId)) : null;
            int modelCalls = f.Model.Calls;
            Assert.Equal(approval ? 1 : 2, modelCalls);
            f.Kernel.ExecutionContinuationCoordinator!.Observer = _ =>
                throw new InvalidOperationException("A live delivery must not be activated or submitted again.");

            AgentExecutionContinuationResult diagnosis = await f.Kernel.DiagnoseAgentExecutionContinuationAsync(
                Scope, "execution", request.ContinuationRequestId);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, diagnosis.Disposition);
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(diagnosis.Job));
            AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
            Assert.Equal(first.Request, retry.Request);
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(retry.Job));
            Assert.Equal(beforeAuthority, JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(
                await ((IAgentRunJobStore)f.Store).GetAsync(beforeJob.JobId)));
            Assert.Equal(JsonSerializer.Serialize(effect), JsonSerializer.Serialize(
                await ((IToolExecutionStateStore)f.Store).GetToolExecutionStateAsync(effect.ExecutionId)));
            if (approval) Assert.Equal(beforeApprovalClaim, JsonSerializer.Serialize(
                await ((IApprovalStore)f.Store).GetContinuationAsync(f.Approval!.ApprovalId)));
            Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
            Assert.Equal(modelCalls, f.Model.Calls);
            Assert.Equal(1, f.Tools.Calls);
        }
        finally { f.Tools.Release.TrySetResult(); }

        await f.WaitForJobAsync(first.Job!.JobId, AgentRunJobStatus.Completed);
        AgentExecutionSnapshot completed = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.Returned, completed.AcceptedExitReceipt!.Classification);
        Assert.Equal(ExecutionAdmissionPhase.Closed, completed.Admission!.Phase);
        Assert.NotEqual("exit", completed.AcceptedExitReceipt.ExitReceiptId);
        ToolExecutionState terminal = Assert.Single(await ((IToolExecutionStateStore)f.Store)
            .QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, terminal.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, terminal.EffectKnowledge);
        Assert.Equal(approval ? 2 : 3, f.Model.Calls);
        Assert.Equal(1, f.Tools.Calls);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    public async Task ActualApprovalWorker_PreservesOriginalEffectAuthority(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync(approval: true, actualWorker: true);
        await f.RecordDecisionAsync(decision);
        f.Model.HoldContinuation = true;
        AgentExecutionContinuationRequest request = await f.RequestAsync(decision);
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        try
        {
            await f.Kernel.DispatchQueuedJobsAsync(new());
            await f.Model.ContinuationEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tools.Calls);
            IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId));
            if (decision == ApprovalDecisionKind.Rejected)
            {
                Assert.Empty(effects);
                Assert.DoesNotContain(await ((IConversationStore)f.Store).GetMessagesAsync("thread", 100), message => message.Role == MessageRole.Tool);
            }
            else Assert.Single(effects);
            Assert.Equal(2, f.Model.Calls);
        }
        finally { f.Model.ReleaseContinuation.TrySetResult(); }
    }

    [Fact]
    public async Task DifferentRequest_CannotReplaceBoundIntent()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        long version = (await f.CurrentAsync()).Record.Version;
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, (await f.Kernel.ContinueAgentExecutionAsync(request with { ContinuationRequestId = "other" })).Disposition);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    [Fact]
    public async Task ConcurrentDifferentRequest_CannotTakeBoundOwnersCrashWindow()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        TaskCompletionSource bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionContinuationCoordinator!.Observer = async stage =>
        {
            if (stage == ExecutionContinuationStage.Bound) { bound.TrySetResult(); await release.Task; }
        };
        Task<AgentExecutionContinuationResult> owner = f.Kernel.ContinueAgentExecutionAsync(request);
        await bound.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            AgentExecutionContinuationResult competitor = await f.Kernel.ContinueAgentExecutionAsync(request with
            { ContinuationRequestId = "competitor", ExpectedExecutionVersion = (await f.CurrentAsync()).Record.Version });
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, competitor.Disposition);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, (await owner).Disposition);
        Assert.Single((await f.CurrentAsync()).Continuations);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    [Fact]
    public async Task SameRequestDifferentPayload_ConflictsWithoutMutation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        long version = (await f.CurrentAsync()).Record.Version;
        AgentExecutionContinuationResult changed = await f.Kernel.ContinueAgentExecutionAsync(request with
        { RunRequest = request.RunRequest! with { UserMessage = MultimodalMessageFactory.Text(MessageRole.User, "different content") } });
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, changed.Disposition);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownEffect_BlocksProgressIncludingExistingSubmittedJob(bool afterSubmission)
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        int submits = 0;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage => { if (stage == ExecutionContinuationStage.Submitting) submits++; return Task.CompletedTask; };
        if (afterSubmission)
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        IToolExecutionStateStore tools = f.Store;
        await tools.TryPrepareAsync(new("unknown-effect", ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId,
            "initial-run", 1, 0, "test.tool", "unknown-call", "{}", DateTimeOffset.UtcNow));
        await tools.TryStartAsync(new("unknown-effect", "tool-claim", DateTimeOffset.UtcNow));
        long version = (await f.CurrentAsync()).Record.Version;
        AgentExecutionContinuationResult blocked = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionContinuationDisposition.NeedReconciliation, blocked.Disposition);
        Assert.Equal(afterSubmission ? 1 : 0, submits);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Equal(0, f.Tools.Calls);
    }

    [Fact]
    public async Task UnsupportedIntent_IsRejectedBeforeBinding()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        long version = (await f.CurrentAsync()).Record.Version;
        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(request with { Intent = (ExecutionContinuationIntent)999 });
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Null(await ((IAgentExecutionContinuationStore)f.Store).GetContinuationAsync(Scope, "execution", "request"));
    }

    [Fact]
    public async Task PendingApproval_DoesNotClaimExecuteOrSubmit()
    {
        await using Fixture f = await Fixture.CreateAsync(approval: true);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync(ApprovalDecisionKind.Approved));
        Assert.Equal(AgentExecutionContinuationDisposition.NeedApproval, result.Disposition);
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Empty(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(0, f.Tools.Calls);
        Assert.Equal(before.Record.Version, (await f.CurrentAsync()).Record.Version);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    [InlineData(ApprovalDecisionKind.Cancelled)]
    public async Task RecordedApprovalDecision_SubmitsWithoutConsumingToolAuthority(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync(approval: true);
        await f.RecordDecisionAsync(decision);
        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync(decision));
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(AgentRunJobKind.ResumeApproval, result.Job!.Kind);
        Assert.Equal(AgentRunJobStatus.Queued, result.Job.Status);
        Assert.Equal(0, f.Tools.Calls);
        Assert.Equal(1, f.Model.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Null(await ((IApprovalStore)f.Store).GetContinuationAsync(f.Approval!.ApprovalId));
        Assert.DoesNotContain(await ((IConversationStore)f.Store).GetMessagesAsync("thread", 100), message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task Diagnosis_IsReadOnly()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationResult result = await f.Kernel.DiagnoseAgentExecutionContinuationAsync(Scope, "execution", "absent");
        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
        Assert.Equal(before.Record.Version, (await f.CurrentAsync()).Record.Version);
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public IAgentExecutionBoundaryStore Executions => Store;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Continuation", "Test");
        public CountingModel Model { get; } = new();
        public CountingTool Tools { get; } = new();
        public HeldWorkerJobStore Jobs { get; private set; } = null!;
        public ApprovalRequest? Approval { get; private set; }

        public static async Task<Fixture> CreateAsync(bool approval = false, bool actualWorker = false,
            bool holdInsideTool = false)
        {
            Fixture f = new();
            f.Model.RequestApproval = approval;
            f.Model.RequestContinuationTool = holdInsideTool && !approval;
            f.Tools.Hold = holdInsideTool;
            f.Jobs = new HeldWorkerJobStore(f.Store);
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store).WithModelClient(f.Model)
                // Managed workers require the same physical authority for Job lease and exit CAS.
                // Queued-only tests retain their acquire-denying wrapper to prove submission alone.
                .WithRunJobStore(actualWorker ? f.Store : f.Jobs)
                .WithToolExecutor(f.Tools).WithToolCatalog(new StaticToolCatalog([new ToolDefinition("test.tool", "Tool", "Test",
                    holdInsideTool && !approval ? ToolRiskLevel.Low : ToolRiskLevel.High)])).BuildAsync();
            SessionDescriptor session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Store.GetOrCreateAsync(session, "thread");
            WorkflowCheckpoint initial = new("initial", "thread", Scope.SessionId, Scope.AgentId, 1, WorkflowCheckpointKind.ToolExecuted,
                DateTimeOffset.UtcNow, Metadata: new Dictionary<string, string> { [OrchestrationEventMetadataKeys.RunId] = "initial-run" });
            await f.Store.SaveCheckpointAsync(initial);
            await f.Executions.CreateAsync(new(Scope, "execution", "goal", "thread"));
            await f.Executions.UpdateCasAsync(new(Scope, "execution", 1, AgentExecutionLifecycleState.Active, new(["initial-run"], "initial", [], [], [], [], true)));
            ExecutionAdmissionWriteResult reserved = await f.Executions.TryReserveAdmissionAsync(new(Scope, "execution", 2, "initial-admission", "initial-run"));
            long generation = reserved.Claim!.ExecutionVersion;
            Assert.Equal(ExecutionAdmissionDisposition.Ready, (await f.Kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(Scope, "execution", 3,
                "initial-admission", generation, "initial-run", "thread"))).Disposition);
            AgentRunRequest run = new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial"), "thread", Options: new AgentRunOptions("initial-run"));
            ExecutionAdmissionTransitionResult activated = await f.Kernel.TryActivateAgentExecutionAdmissionAsync(new(Scope, "execution", 4,
                "initial-admission", generation, "initial-run", ExecutionAdmissionPhase.Ready, "initial-activation",
                AgentExecutionActivationPayloadIdentity.ForRun(f.Agent, run), "thread"));
            run = run with { Options = run.Options! with { ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(activated.Claim!.ActivationReceipt!) } };
            AgentRunResult result = await f.Kernel.RunAsync(f.Agent, run);
            f.Approval = result.PendingApproval;
            WorkflowCheckpoint cp = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Kernel.BeginAgentExecutionHandoffAsync(new(ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit"))).Outcome);
            AgentExecutionBoundaryResult boundary = await f.Kernel.CommitAgentExecutionBoundaryAsync(new(ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit",
                approval ? ExecutionExitClassification.WaitingForApproval : ExecutionExitClassification.Returned, cp, ExecutionCheckpointIdentity.Compute(cp),
                ControlReference: approval ? new(ExecutionControlReferenceKind.Approval, f.Approval!.ApprovalId) : null));
            Assert.Empty(boundary.Issues);
            return f;
        }

        public async Task RecordDecisionAsync(ApprovalDecisionKind decision)
        {
            ApprovalRequest approval = Assert.IsType<ApprovalRequest>(Approval);
            string code = ApprovalResolutionCodes.FromDecision(decision);
            Dictionary<string, string> metadata = new(approval.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            await ((IApprovalStore)Store).TryRecordDecisionAsync(approval, new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
        }

        public async Task<AgentExecutionSnapshot> CurrentAsync() => Assert.IsType<AgentExecutionSnapshot>(await Executions.GetAsync(Scope, "execution"));
        public async Task WaitForJobAsync(string jobId, AgentRunJobStatus expected)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            while (true)
            {
                AgentRunJobDescriptor? job = await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token);
                if (job?.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval)
                {
                    Assert.Equal(expected, job.Status);
                    return;
                }
                await Task.Delay(10, timeout.Token);
            }
        }
        public async Task<AgentExecutionContinuationRequest> RequestAsync(ApprovalDecisionKind? decision = null) => new(Scope, "execution", "request",
            (await CurrentAsync()).Record.Version, "exit", decision.HasValue ? ExecutionContinuationIntent.ApprovalContinuation : ExecutionContinuationIntent.NormalResume, Agent,
            RunRequest: decision.HasValue ? null : new AgentRunRequest(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), "thread"),
            ApprovalRequest: decision.HasValue ? new ApprovalResumeRequest(Scope.SessionId, "thread", Approval!.ApprovalId, decision.Value) : null);
        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }

    private sealed class CountingModel : IModelClient
    {
        public int Calls { get; private set; }
        public bool RequestApproval { get; set; }
        public bool RequestContinuationTool { get; set; }
        public bool HoldContinuation { get; set; }
        public TaskCompletionSource ContinuationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseContinuation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (HoldContinuation && Calls > 1)
            {
                ContinuationEntered.TrySetResult();
                await ReleaseContinuation.Task.WaitAsync(cancellationToken);
            }
            if (RequestApproval && Calls == 1)
            {
                ToolCall call = new("test-call", "test.tool", "{}");
                return new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [call]), [call]);
            }
            if (RequestContinuationTool && Calls == 2)
            {
                ToolCall call = new("continued-call", "test.tool", "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [call]), [call]);
            }
            return new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []);
        }
    }

    // Deterministically keep the existing background runner from acquiring work. The
    // coordinator must prove submission without needing a started worker or Model call.
    private sealed class HeldWorkerJobStore(IAgentRunJobStore inner) : IAgentRunJobStore
    {
        public bool AllowAcquire { get; set; }
        public Task<bool> CreateAsync(AgentRunJobDescriptor job, AgentRunJobPayload payload, CancellationToken ct = default) => inner.CreateAsync(job, payload, ct);
        public Task<AgentRunJobDescriptor?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(AgentRunJobQuery query, CancellationToken ct = default) => inner.QueryAsync(query, ct);
        public Task<AgentRunJobPayload?> GetPayloadAsync(string id, CancellationToken ct = default) => inner.GetPayloadAsync(id, ct);
        public Task<AgentRunJobDescriptor?> TryAcquireAsync(string id, string owner, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => AllowAcquire ? inner.TryAcquireAsync(id, owner, duration, now, ct) : Task.FromResult<AgentRunJobDescriptor?>(null);
        public Task<AgentRunJobDescriptor> RenewLeaseAsync(AgentRunJobLeaseIdentity lease, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => inner.RenewLeaseAsync(lease, duration, now, ct);
        public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor job, AgentRunResult? result, DateTimeOffset now, CancellationToken ct = default) => inner.TryFinalizeAttemptAsync(lease, job, result, now, ct);
        public Task<AgentRunJobDescriptor?> TryRecoverAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor recovered, DateTimeOffset now, CancellationToken ct = default) => inner.TryRecoverAsync(observed, recovered, now, ct);
        public Task<AgentRunJobDescriptor?> TryRequestControlAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor requested, CancellationToken ct = default) => inner.TryRequestControlAsync(observed, requested, ct);
        public Task<AgentRunResult?> GetResultAsync(string id, CancellationToken ct = default) => inner.GetResultAsync(id, ct);
    }

    private sealed class CountingTool : IToolExecutor
    {
        public int Calls { get; private set; }
        public bool Hold { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Hold)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new ToolResult(call.CallId, call.ToolId, true, "done");
        }
    }
}
