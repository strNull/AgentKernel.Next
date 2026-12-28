using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionBoundaryCoordinatorTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");

    [Theory]
    [InlineData(AgentRunControlSignalKind.Suspend, ExecutionExitClassification.Paused, WorkflowCheckpointKind.Suspended)]
    [InlineData(AgentRunControlSignalKind.Cancel, ExecutionExitClassification.CancelStopped, WorkflowCheckpointKind.Cancelled)]
    public async Task ActualManagedControlExit_RetainsConsumedIntentForHandoff(AgentRunControlSignalKind signalKind,
        ExecutionExitClassification classification, WorkflowCheckpointKind checkpointKind)
    {
        await using Fixture f = await Fixture.CreateAsync();
        IAgentRunControlStore controls = f.Store;
        await controls.SignalAsync(new("intent", "thread", signalKind, DateTimeOffset.UtcNow, Scope.SessionId, Scope.AgentId));
        AgentRunResult result = await f.Kernel.RunAsync(f.Agent, f.RunRequest);
        WorkflowCheckpoint cp = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);
        Assert.Equal(checkpointKind, cp.Kind);
        Assert.Null(await controls.GetLatestAsync("thread"));
        Assert.NotNull(await controls.GetSignalAsync("thread", "intent"));
        AgentExecutionBoundaryResult boundary = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp,
            classification, new(ExecutionControlReferenceKind.RunControl, "intent")));
        Assert.Empty(boundary.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, boundary.Write.Claim!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Paused, boundary.Write.Snapshot!.Record.LifecycleState);
        await controls.SignalAsync(new("continue", "thread", AgentRunControlSignalKind.None, DateTimeOffset.UtcNow,
            Scope.SessionId, Scope.AgentId) { ExecutionExitReceiptId = "exit" });
        AgentExecutionBoundaryResult accepted = await f.Kernel.AcceptAgentExecutionHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.RunControl, "continue")));
        Assert.Empty(accepted.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Closed, accepted.Write.Claim!.Phase);
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Tools.Calls);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    [InlineData(ApprovalDecisionKind.Cancelled)]
    public async Task ActualApprovalWait_NewAdmissionResumesOnlyAfterSafeHandoff(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync(requestApproval: true);
        AgentRunResult waiting = await f.Kernel.RunAsync(f.Agent, f.RunRequest);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(waiting.PendingApproval);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(waiting.Checkpoint);
        AgentExecutionBoundaryResult boundary = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(checkpoint,
            ExecutionExitClassification.WaitingForApproval, new(ExecutionControlReferenceKind.Approval, approval.ApprovalId)));
        Assert.Empty(boundary.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, boundary.Write.Claim!.Phase);
        Assert.Equal(0, f.Tools.Calls);
        string resolutionCode = ApprovalResolutionCodes.FromDecision(decision);
        Dictionary<string, string> resolutionMetadata = new(approval.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = resolutionCode,
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        await ((IApprovalStore)f.Store).TryRecordDecisionAsync(approval, new(approval.ApprovalId, decision, DateTimeOffset.UtcNow,
            Code: resolutionCode, Metadata: resolutionMetadata));
        AgentExecutionBoundaryResult accepted = await f.Kernel.AcceptAgentExecutionHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.Approval, approval.ApprovalId)));
        Assert.Empty(accepted.Issues);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        AgentExecutionBoundaryResult reserved = await f.Kernel.TryReserveAgentExecutionSuccessorAsync(new(Scope, "execution", current.Record.Version, "successor", "run")
            { PredecessorExitReceiptId = "exit" });
        Assert.Empty(reserved.Issues);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Write.Outcome);
        current = await f.CurrentAsync();
        long generation = current.Admission!.ExecutionVersion;
        ExecutionAdmissionTransitionResult ready = await f.Kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(Scope, "execution", current.Record.Version,
            "successor", generation, "run", "thread", ExecutionActivationKind.ApprovalResume, approval.ApprovalId));
        Assert.Equal(ExecutionAdmissionDisposition.Ready, ready.Disposition);
        current = await f.CurrentAsync();
        ApprovalResumeRequest resume = new(Scope.SessionId, "thread", approval.ApprovalId, decision);
        ExecutionAdmissionTransitionResult activated = await f.Kernel.TryActivateAgentExecutionAdmissionAsync(new(Scope, "execution", current.Record.Version,
            "successor", generation, "run", ExecutionAdmissionPhase.Ready, "successor-activation", AgentExecutionActivationPayloadIdentity.ForApprovalResume(f.Agent, resume),
            "thread", ExecutionActivationKind.ApprovalResume, approval.ApprovalId));
        Assert.Equal(ExecutionAdmissionDisposition.Activated, activated.Disposition);
        resume = resume with { ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(activated.Claim!.ActivationReceipt!) };
        AgentRunResult resumed = await f.Kernel.ResumeApprovalAsync(f.Agent, resume);
        Assert.Equal(WorkflowCheckpointKind.Completed, resumed.Checkpoint!.Kind);
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tools.Calls);
        IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId));
        if (decision != ApprovalDecisionKind.Approved) Assert.Empty(effects);
        else Assert.Single(effects);
        Assert.NotEqual(boundary.Write.Claim.EntryReceipt, (await f.CurrentAsync()).Admission!.EntryReceipt);
    }

    [Fact]
    public async Task ActualManagedRun_ReturnDoesNotRelease_ExplicitBoundaryClosesWithoutCompletingExecution()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentRunResult result = await f.Kernel.RunAsync(f.Agent, f.RunRequest);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionAdmissionPhase.Activated, before.Admission!.Phase);
        Assert.Null(before.AcceptedExitReceipt);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);
        Assert.Equal(WorkflowCheckpointKind.Completed, checkpoint.Kind);
        Assert.Single(before.Admission.Boundary!.WorkItems, w => w.Kind == ExecutionWorkKind.Runtime);
        Assert.All(before.Admission.Boundary.WorkItems, w => Assert.Equal(ExecutionWorkOutcome.Settled, w.Outcome));

        AgentExecutionBoundaryRequest request = await f.BeginAsync(checkpoint);
        AgentExecutionBoundaryResult committed = await f.Kernel.CommitAgentExecutionBoundaryAsync(request);
        Assert.Empty(committed.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Closed, committed.Write.Claim!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Active, committed.Write.Snapshot!.Record.LifecycleState);
        Assert.Equal(checkpoint.CheckpointId, committed.Write.Snapshot.AcceptedExitReceipt!.CheckpointBinding!.CheckpointId);
        Assert.Equal(1, f.Model.Calls);

        AgentExecutionBoundaryResult retry = await f.Kernel.CommitAgentExecutionBoundaryAsync(request);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, retry.Write.Outcome);
        AgentExecutionBoundaryResult changed = await f.Kernel.CommitAgentExecutionBoundaryAsync(request with { ExpectedCheckpointDigest = "different" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, changed.Write.Outcome);

        AgentExecutionSnapshot closed = await f.CurrentAsync();
        AgentExecutionResumePreflightResult preflight = await f.Kernel.PreflightAgentExecutionResumeAsync(new("execution", closed.Record.Version, Scope));
        Assert.Equal(AgentExecutionResumeDisposition.Allowed, preflight.Disposition);
        AgentExecutionBoundaryResult wrongPredecessor = await f.Kernel.TryReserveAgentExecutionSuccessorAsync(new(Scope, "execution", closed.Record.Version, "next", "run-next") { PredecessorExitReceiptId = "wrong" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, wrongPredecessor.Write.Outcome);
        ExecutionAdmissionReserveRequest successor = new(Scope, "execution", closed.Record.Version, "next", "run-next") { PredecessorExitReceiptId = "exit" };
        AgentExecutionBoundaryResult next = await f.Kernel.TryReserveAgentExecutionSuccessorAsync(successor);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, next.Write.Outcome);
        Assert.Null(next.Write.Claim!.EntryReceipt);
        Assert.Null(next.Write.Claim.ActivationReceipt);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Kernel.TryReserveAgentExecutionSuccessorAsync(successor)).Write.Outcome);
        AgentExecutionBoundaryResult historicalRetry = await f.Kernel.CommitAgentExecutionBoundaryAsync(request);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, historicalRetry.Write.Outcome);
        Assert.Equal("next", historicalRetry.Write.Snapshot!.Admission!.AdmissionId);
        Assert.Equal(next.Write.Snapshot!.Record.Version, historicalRetry.Write.Snapshot.Record.Version);
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    public async Task ApprovalWait_RequiresOriginalResolution_AndNeverCreatesOriginalToolExecution(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(WorkflowCheckpointKind.AwaitingApproval) with { ApprovalId = "approval" };
        ApprovalRequest approval = new("approval", f.Session, f.Thread, ApprovalSubjectKind.ToolCall,
            "Approval", "Test", DateTimeOffset.UtcNow, cp,
            new ToolDefinition("tool", "Tool", "Test", ToolRiskLevel.High), new ToolCall("call", "tool", "{}"));
        await ((IApprovalStore)f.Store).SaveAsync(approval);
        await f.ObserveAndSettleAsync(cp, approvals: ["approval"]);
        AgentExecutionBoundaryRequest request = await f.BeginAsync(cp, ExecutionExitClassification.WaitingForApproval,
            new(ExecutionControlReferenceKind.Approval, "approval"));
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(request);
        Assert.Empty(result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, result.Write.Claim!.Phase);
        ExecutionHandoffAcceptRequest accept = new(ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.Approval, "approval"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Kernel.AcceptAgentExecutionHandoffAsync(accept)).Write.Outcome);
        await ((IApprovalStore)f.Store).TryRecordDecisionAsync(approval, new("approval", decision, DateTimeOffset.UtcNow));
        AgentExecutionBoundaryResult accepted = await f.Kernel.AcceptAgentExecutionHandoffAsync(accept);
        Assert.Empty(accepted.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Closed, accepted.Write.Claim!.Phase);
        Assert.Null(await ((IApprovalStore)f.Store).GetContinuationAsync("approval"));
        Assert.Empty(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task HumanWait_RequiresDurableRequestAndItsResolution()
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(WorkflowCheckpointKind.AwaitingExternalInput);
        await ((IExternalInputStore)f.Store).SaveRequestAsync(new("input", "run", Scope.SessionId, "thread", Scope.AgentId,
            "Input", new(ExternalInputKind.Text), "call", DateTimeOffset.UtcNow, cp));
        await f.ObserveAndSettleAsync(cp);
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp,
            ExecutionExitClassification.WaitingForHumanInput, new(ExecutionControlReferenceKind.ExternalInput, "input")));
        Assert.Empty(result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, result.Write.Claim!.Phase);
        ExecutionHandoffAcceptRequest accept = new(ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.ExternalInput, "input"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Kernel.AcceptAgentExecutionHandoffAsync(accept)).Write.Outcome);
        await ((IExternalInputStore)f.Store).TryBeginResolutionAsync(new("input", DateTimeOffset.UtcNow,
            MultimodalMessageFactory.Text(MessageRole.User, "answer"), "resolution", "result-message", "user-message", "accepted"));
        AgentExecutionBoundaryResult accepted = await f.Kernel.AcceptAgentExecutionHandoffAsync(accept);
        Assert.Empty(accepted.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Closed, accepted.Write.Claim!.Phase);
        Assert.Equal(0, f.Model.Calls);
    }

    [Theory]
    [InlineData(ExecutionExitClassification.WaitingForHumanInput, WorkflowCheckpointKind.AwaitingExternalInput)]
    [InlineData(ExecutionExitClassification.Paused, WorkflowCheckpointKind.Suspended)]
    [InlineData(ExecutionExitClassification.LocalFailure, WorkflowCheckpointKind.Failed)]
    public async Task WaitWithoutControlAuthority_CannotRelease(ExecutionExitClassification classification, WorkflowCheckpointKind kind)
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(kind);
        await f.ObserveAndSettleAsync(cp);
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp, classification));
        Assert.Contains("boundary.control_authority_unverified", result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.NeedsReconciliation, result.Write.Claim!.Phase);
    }

    [Theory]
    [InlineData(ExecutionExitClassification.Paused, WorkflowCheckpointKind.Suspended)]
    [InlineData(ExecutionExitClassification.LocalFailure, WorkflowCheckpointKind.Failed)]
    public async Task PauseOrLocalFailure_Yields_AndNeedsExplicitBoundResumeIntent(ExecutionExitClassification classification, WorkflowCheckpointKind kind)
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(kind);
        ExecutionControlReference control;
        if (classification == ExecutionExitClassification.Paused)
        {
            await ((IAgentRunControlStore)f.Store).SignalAsync(new("pause", "thread", AgentRunControlSignalKind.Suspend, DateTimeOffset.UtcNow, Scope.SessionId, Scope.AgentId));
            cp = cp with { Metadata = new Dictionary<string, string>(cp.Metadata!) { [AgentRunControlMetadataKeys.ControlSignalId] = "pause" } };
            control = new(ExecutionControlReferenceKind.RunControl, "pause");
        }
        else control = new(ExecutionControlReferenceKind.HostDecision, cp.CheckpointId);
        await f.ObserveAndSettleAsync(cp);
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp, classification, control));
        Assert.Empty(result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, result.Write.Claim!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Paused, result.Write.Snapshot!.Record.LifecycleState);
        ExecutionHandoffAcceptRequest accept = new(ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.RunControl, "resume"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Kernel.AcceptAgentExecutionHandoffAsync(accept)).Write.Outcome);
        await ((IAgentRunControlStore)f.Store).SignalAsync(new("resume", "thread", AgentRunControlSignalKind.None, DateTimeOffset.UtcNow.AddSeconds(1),
            Scope.SessionId, Scope.AgentId) { ExecutionExitReceiptId = "exit" });
        AgentExecutionBoundaryResult accepted = await f.Kernel.AcceptAgentExecutionHandoffAsync(accept);
        Assert.Empty(accepted.Issues);
        Assert.Equal(ExecutionAdmissionPhase.Closed, accepted.Write.Claim!.Phase);
    }

    [Theory]
    [InlineData(ExecutionExitClassification.Returned, WorkflowCheckpointKind.Completed)]
    [InlineData(ExecutionExitClassification.LocalFailure, WorkflowCheckpointKind.Failed)]
    [InlineData(ExecutionExitClassification.CancelStopped, WorkflowCheckpointKind.Cancelled)]
    public async Task UnknownToolEffect_OverridesNormalFailureAndCancelBoundary(ExecutionExitClassification classification, WorkflowCheckpointKind kind)
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(kind);
        IToolExecutionStateStore tools = f.Store;
        await tools.TryPrepareAsync(new("effect", ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId,
            "run", 1, 0, "tool", "call", "{}", DateTimeOffset.UtcNow));
        await tools.TryStartAsync(new("effect", "claim", DateTimeOffset.UtcNow));
        await f.ObserveAndSettleAsync(cp, tools: ["effect"]);
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp, classification));
        Assert.Contains("tool.effect_unsettled", result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.NeedsReconciliation, result.Write.Claim!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, result.Write.Snapshot!.Record.LifecycleState);
        Assert.Contains("effect", result.Write.Snapshot.AcceptedExitReceipt!.AuthoritySeal.References.ToolExecutionIds);
        Assert.Contains("effect", result.Write.Snapshot.AcceptedExitReceipt.AuthoritySeal.BlockingReferenceIds);
        Assert.Null(result.Write.Snapshot.AcceptedExitReceipt.CheckpointBinding);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Kernel.AcceptAgentExecutionHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(await f.CurrentAsync()), "exit", new(ExecutionControlReferenceKind.HostDecision, "cancel")))).Write.Outcome);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("digest")]
    [InlineData("schema")]
    [InlineData("mutated")]
    public async Task UnverifiedExactCheckpoint_NeverReleases(string fault)
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(WorkflowCheckpointKind.Completed);
        await f.ObserveAndSettleAsync(cp);
        AgentExecutionBoundaryRequest request = await f.BeginAsync(cp);
        if (fault == "missing") request = request with { Checkpoint = null };
        if (fault == "digest") request = request with { ExpectedCheckpointDigest = "wrong" };
        if (fault == "schema") request = request with { CheckpointSchema = "future" };
        if (fault == "mutated") await f.Store.SaveCheckpointAsync(cp with { Iteration = cp.Iteration + 1 });
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(request);
        Assert.Contains("checkpoint.binding_unverified", result.Issues);
        Assert.Equal(ExecutionAdmissionPhase.NeedsReconciliation, result.Write.Claim!.Phase);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Kernel.CommitAgentExecutionBoundaryAsync(request)).Write.Outcome);
    }

    [Fact]
    public async Task NewerThreadCheckpoint_DoesNotReplaceExactBoundCheckpoint()
    {
        await using Fixture f = await Fixture.CreateAsync();
        WorkflowCheckpoint cp = f.Checkpoint(WorkflowCheckpointKind.Completed);
        await f.ObserveAndSettleAsync(cp);
        await f.Store.SaveCheckpointAsync(cp with { CheckpointId = "newer-unrelated", CreatedAtUtc = cp.CreatedAtUtc.AddDays(1) });
        AgentExecutionBoundaryResult result = await f.Kernel.CommitAgentExecutionBoundaryAsync(await f.BeginAsync(cp));
        Assert.Empty(result.Issues);
        Assert.Equal(cp.CheckpointId, result.Write.Snapshot!.References.WorkflowCheckpointId);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public IAgentExecutionBoundaryStore Executions => Store;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Boundary", "Test");
        public CountingModel Model { get; } = new();
        public CountingTool Tools { get; } = new();
        public SessionDescriptor Session { get; private set; } = null!;
        public ConversationThread Thread { get; private set; } = null!;
        public AgentRunRequest RunRequest { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(bool requestApproval = false)
        {
            Fixture f = new();
            f.Model.RequestApproval = requestApproval;
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store).WithModelClient(f.Model)
                .WithToolExecutor(f.Tools).WithToolCatalog(new StaticToolCatalog([new ToolDefinition("test.tool", "Tool", "Test", ToolRiskLevel.High)])).BuildAsync();
            f.Session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            f.Thread = await f.Store.GetOrCreateAsync(f.Session, "thread");
            WorkflowCheckpoint cp = f.Checkpoint(WorkflowCheckpointKind.ToolExecuted) with { CheckpointId = "initial" };
            await f.Store.SaveCheckpointAsync(cp);
            await f.Executions.CreateAsync(new(Scope, "execution", "goal", "thread"));
            await f.Executions.UpdateCasAsync(new(Scope, "execution", 1, AgentExecutionLifecycleState.Active, new(["run"], "initial", [], [], [], [], true)));
            ExecutionAdmissionWriteResult reserved = await f.Executions.TryReserveAdmissionAsync(new(Scope, "execution", 2, "admission", "run"));
            long generation = reserved.Claim!.ExecutionVersion;
            Assert.Equal(ExecutionAdmissionDisposition.Ready, (await f.Kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(Scope, "execution", 3, "admission", generation, "run", "thread"))).Disposition);
            AgentRunRequest request = new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "test"), "thread", Options: new AgentRunOptions("run"));
            ExecutionAdmissionTransitionResult activated = await f.Kernel.TryActivateAgentExecutionAdmissionAsync(new(Scope, "execution", 4, "admission", generation, "run", ExecutionAdmissionPhase.Ready,
                "activation", AgentExecutionActivationPayloadIdentity.ForRun(f.Agent, request), "thread"));
            ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(activated.Claim!.ActivationReceipt);
            f.RunRequest = request with { Options = request.Options! with { ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt) } };
            return f;
        }

        public WorkflowCheckpoint Checkpoint(WorkflowCheckpointKind kind) => new("checkpoint", "thread", Scope.SessionId, Scope.AgentId, 1, kind, DateTimeOffset.UtcNow,
            Metadata: new Dictionary<string, string> { [OrchestrationEventMetadataKeys.RunId] = "run" });
        public async Task<AgentExecutionSnapshot> CurrentAsync() => Assert.IsType<AgentExecutionSnapshot>(await Executions.GetAsync(Scope, "execution"));
        public async Task ObserveAndSettleAsync(WorkflowCheckpoint cp, string[]? approvals = null, string[]? tools = null)
        {
            AgentExecutionSnapshot snapshot = await CurrentAsync();
            ExecutionActivationReceipt activation = snapshot.Admission!.ActivationReceipt!;
            await Executions.TryEnterActivatedAdmissionAsync(new(Scope, "execution", snapshot.Record.Version, "admission", activation.AdmissionGeneration,
                "run", activation.ActivationId, activation.PayloadIdentity, ExecutionActivationDeliveryKind.Direct, "delivery"));
            ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(await CurrentAsync());
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await Executions.TryDispatchWorkAsync(new(fence, "runtime", ExecutionWorkKind.Runtime), () => { })).Outcome);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await Executions.RegisterAuthorityReferencesAsync(new(fence, "runtime",
                new(["run"], cp.CheckpointId, [], approvals ?? [], tools ?? [], [], true), new(cp.CheckpointId, ExecutionCheckpointIdentity.Compute(cp), ExecutionCheckpointIdentity.Schema, "run", "activation", "thread")))).Outcome);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await Executions.SettleWorkAsync(new(fence, "runtime", ExecutionWorkOutcome.Settled))).Outcome);
        }
        public async Task<AgentExecutionBoundaryRequest> BeginAsync(WorkflowCheckpoint cp, ExecutionExitClassification classification = ExecutionExitClassification.Returned, ExecutionControlReference? control = null)
        {
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await Kernel.BeginAgentExecutionHandoffAsync(new(ExecutionBoundaryRules.CreateFence(await CurrentAsync()), "exit"))).Outcome);
            return new(ExecutionBoundaryRules.CreateFence(await CurrentAsync()), "exit", classification, cp, ExecutionCheckpointIdentity.Compute(cp), ControlReference: control);
        }
        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }

    private sealed class CountingModel : IModelClient
    {
        public int Calls { get; private set; }
        public bool RequestApproval { get; set; }
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (RequestApproval && Calls == 1)
            {
                ToolCall call = new("test-call", "test.tool", "{}");
                return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [call]), [call]));
            }
            return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []));
        }
    }

    private sealed class CountingTool : IToolExecutor
    {
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "done"));
        }
    }
}
