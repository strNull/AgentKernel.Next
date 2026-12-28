using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private IAgentExecutionBoundaryStore? _executionBoundaryStore;
    private ExecutionBudgetAuthority? _executionBudgetAuthority;
    private readonly AsyncLocal<RuntimeBudgetContext?> _runtimeBudgetContext = new();

    private sealed record RuntimeBudgetContext(AgentExecutionScope Scope, AgentExecutionActivationFence Fence);

    internal void ConfigureExecutionBudgetAuthority(ExecutionBudgetAuthority? authority)
    {
        _executionBudgetAuthority = authority;
        if (_toolExecutionPipeline is DefaultToolExecutionPipeline pipeline)
            pipeline.ConfigureExecutionBudgetVerifier(CaptureExecutionBudgetVerifier);
    }

    internal void ConfigureExecutionBoundaryStore(IAgentExecutionBoundaryStore? store) =>
        _executionBoundaryStore = store;

    public async Task<AgentRunResult> RunAsync(
        AgentProfile agent, AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        AgentExecutionActivationFence? fence = request.Options?.ExecutionAdmission;
        if (fence is null)
        {
            if (request.Options?.GoalContinuity is not null || request.Options?.StageHandoff is not null)
                throw new InvalidOperationException("Goal continuity and stage handoff require an exact managed execution Start.");
            await RejectUnfencedManagedThreadAsync(request.SessionId, agent.AgentId, request.ThreadId, cancellationToken);
            return await RunCoreAsync(agent, request, progress, cancellationToken);
        }
        ValidateBoundaryCoverage();
        await VerifyExecutionBudgetAsync(new(request.SessionId, agent.AgentId), fence, agent, cancellationToken);
        await ValidateRunExecutionAdmissionAsync(agent, request, cancellationToken);
        return await AgentExecutionWorkContext.RunAsync(RequireBoundaryStore(),
            new(request.SessionId, agent.AgentId), fence,
            () => RunWithGoalContinuityAsync(agent, new(request.SessionId, agent.AgentId), fence,
                request.Options?.GoalContinuity, null,
                () => RunCoreAsync(agent, request, progress, cancellationToken), cancellationToken), cancellationToken);
    }

    public async Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent, ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null)
        {
            await RejectUnfencedManagedThreadAsync(request.SessionId, agent.AgentId, request.ThreadId, cancellationToken);
            return await ResumeApprovalCoreAsync(agent, request, progress, cancellationToken);
        }
        ValidateBoundaryCoverage();
        await VerifyExecutionBudgetAsync(new(request.SessionId, agent.AgentId), fence, agent, cancellationToken);
        await ValidateApprovalExecutionAdmissionAsync(agent, request, cancellationToken);
        return await AgentExecutionWorkContext.RunAsync(RequireBoundaryStore(),
            new(request.SessionId, agent.AgentId), fence,
            () => RunWithGoalContinuityAsync(agent, new(request.SessionId, agent.AgentId), fence,
                null, request.ApprovalId,
                () => ResumeApprovalCoreAsync(agent, request, progress, cancellationToken), cancellationToken), cancellationToken);
    }

    private IAgentExecutionBoundaryStore RequireBoundaryStore() =>
        _executionBoundaryStore ?? throw new InvalidOperationException("Execution boundary store is unavailable.");

    private Task VerifyExecutionBudgetAsync(AgentExecutionScope scope, AgentExecutionActivationFence fence,
        AgentProfile agent, CancellationToken cancellationToken) =>
        _executionBudgetAuthority?.VerifyRuntimeAsync(scope, fence, agent, cancellationToken) ??
        VerifyMissingExecutionBudgetAuthorityAsync(scope, fence, cancellationToken);

    private async Task VerifyMissingExecutionBudgetAuthorityAsync(AgentExecutionScope scope,
        AgentExecutionActivationFence fence, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? snapshot = await RequireBoundaryStore().GetAsync(scope, fence.AgentExecutionId, cancellationToken);
        if (snapshot is null || snapshot.Scope != scope || snapshot.Record.AgentExecutionId != fence.AgentExecutionId ||
            snapshot.Record.PrimaryThreadId != fence.PrimaryThreadId || snapshot.IterationBudget is not null ||
            !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot))
            throw new InvalidOperationException("Enrolled execution budget authority is unavailable.");
    }

    private Task VerifyCurrentExecutionBudgetAsync(AgentProfile agent, CancellationToken cancellationToken) =>
        CaptureExecutionBudgetVerifier()?.Invoke(agent, cancellationToken) ?? Task.CompletedTask;

    // Capture the identity before middleware or retry code can suppress AsyncLocal flow.
    private Func<AgentProfile, CancellationToken, Task>? CaptureExecutionBudgetVerifier()
    {
        RuntimeBudgetContext? context = _runtimeBudgetContext.Value;
        ExecutionBudgetAuthority? authority = _executionBudgetAuthority;
        if (context is null) return null;
        return authority is null
            ? (_, token) => VerifyMissingExecutionBudgetAuthorityAsync(context.Scope, context.Fence, token)
            : (agent, token) => authority.VerifyRuntimeAsync(context.Scope, context.Fence, agent, token);
    }

    private async Task<bool> IsAcceptedExecutionApprovalContinuationAsync(string approvalId,
        CancellationToken cancellationToken)
    {
        AgentExecutionWorkContext? context = AgentExecutionWorkContext.Current;
        if (context is null || _executionBoundaryStore is null) return false;
        ExecutionBoundaryFence fence = context.Fence;
        AgentExecutionSnapshot? current = await _executionBoundaryStore.GetAsync(
            fence.Scope, fence.AgentExecutionId, cancellationToken);
        if (current is null || !ExecutionBoundaryRules.Matches(current, fence) ||
            current.Admission is not { Phase: ExecutionAdmissionPhase.Activated, ActivationReceipt: { } activation } admission ||
            admission.Boundary?.HandoffIntent is not null || admission.Boundary?.ExitReceipt is not null ||
            activation.Kind != ExecutionActivationKind.ApprovalResume || activation.ApprovalId != approvalId ||
            current.AcceptedExitReceipt is not { Classification: ExecutionExitClassification.WaitingForApproval } predecessor)
            return false;
        ExecutionControlReference approval = new(ExecutionControlReferenceKind.Approval, approvalId);
        return predecessor.AgentExecutionId == current.Record.AgentExecutionId &&
            predecessor.AdmissionId != admission.AdmissionId &&
            predecessor.AdmissionGeneration < admission.ExecutionVersion &&
            predecessor.ActivationId != activation.ActivationId &&
            predecessor.ControlReference == approval && current.AcceptedHandoffReference == approval;
    }

    private async Task RejectUnfencedManagedThreadAsync(string sessionId, string agentId, string? threadId,
        CancellationToken cancellationToken)
    {
        if (_executionBoundaryStore is null || string.IsNullOrWhiteSpace(threadId)) return;
        AgentExecutionSnapshot? owner = await _executionBoundaryStore.FindExecutionByThreadAsync(
            new(sessionId, agentId), threadId, cancellationToken);
        if (owner is not null)
            throw new InvalidOperationException("This Thread belongs to AgentExecution and requires a new fenced admission.");
    }

    private void ValidateBoundaryCoverage()
    {
        _ = RequireBoundaryStore();
        if (_toolExecutionPipeline is not DefaultToolExecutionPipeline)
            throw new InvalidOperationException("Custom Tool pipelines cannot attest final dispatch fencing.");
    }

    private async Task SaveExecutionCheckpointAsync(WorkflowCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        AgentExecutionWorkContext? context = AgentExecutionWorkContext.Current;
        if (context is null)
        {
            await _threadStateStore.SaveCheckpointAsync(checkpoint, cancellationToken);
            return;
        }
        try
        {
            await context.BeginExitForCheckpointAsync(checkpoint, cancellationToken);
            // This is provenance only; accepting this checkpoint is a separate boundary CAS.
            await _threadStateStore.SaveCheckpointAsync(checkpoint, cancellationToken);
            WorkflowCheckpoint reread = await _threadStateStore.GetCheckpointAsync(checkpoint.CheckpointId, cancellationToken)
                ?? throw new InvalidOperationException("The exact execution checkpoint could not be reread.");
            string digest = ExecutionCheckpointIdentity.Compute(checkpoint);
            if (digest != ExecutionCheckpointIdentity.Compute(reread) ||
                checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) != context.Fence.RunId)
                throw new InvalidOperationException("The exact execution checkpoint identity did not match.");
            ExecutionVerificationBoundaryKind? verificationBoundary = AgentExecutionBoundaryCoordinator.ProjectVerificationBoundary(
                reread, context.ProjectsVerificationBoundary);
            if (context.ProjectsVerificationBoundary && verificationBoundary is null)
                throw new InvalidOperationException("The execution checkpoint verification boundary could not be classified.");
            await context.RegisterReferencesAsync(AgentExecutionReferences.Empty with
            {
                WorkflowCheckpointId = checkpoint.CheckpointId
            }, cancellationToken, new ExecutionCheckpointBinding(checkpoint.CheckpointId, digest,
                ExecutionCheckpointIdentity.Schema, context.Fence.RunId, context.Fence.ActivationId, checkpoint.ThreadId)
            {
                VerificationBoundary = verificationBoundary
            });
        }
        catch
        {
            context.MarkUncertain();
            throw;
        }
    }

    private static Task RegisterExecutionToolAsync(string toolExecutionId, CancellationToken cancellationToken) =>
        AgentExecutionWorkContext.Current?.RegisterReferencesAsync(AgentExecutionReferences.Empty with
        {
            ToolExecutionIds = [toolExecutionId]
        }, cancellationToken) ?? Task.CompletedTask;

    private async Task SaveExecutionApprovalAsync(ApprovalRequest approval, CancellationToken cancellationToken)
    {
        if (AgentExecutionWorkContext.Current is { } context)
            await context.RegisterReferencesAsync(AgentExecutionReferences.Empty with
            {
                ApprovalIds = [approval.ApprovalId]
            }, cancellationToken);
        await _approvalStore.SaveAsync(approval, cancellationToken);
    }

    internal void ConfigureExecutionAdmissionCoordinator(
        AgentExecutionAdmissionCoordinator? coordinator) =>
        _executionAdmissionCoordinator = coordinator;

    private async Task ValidateRunExecutionAdmissionAsync(
        AgentProfile agent,
        AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.Options?.ExecutionAdmission;
        if (fence is null) return;
        AgentExecutionAdmissionCoordinator coordinator = _executionAdmissionCoordinator ??
            throw new InvalidOperationException(
                "AgentExecution activation was requested but its admission coordinator is unavailable.");
        if (string.IsNullOrWhiteSpace(request.ThreadId) ||
            request.ThreadId != fence.PrimaryThreadId ||
            request.Options?.RunId != fence.RunId ||
            fence.Kind != ExecutionActivationKind.Run || fence.ApprovalId is not null)
            throw new InvalidOperationException(
                "The AgentExecution activation fence does not match the direct Run request.");
        string payloadIdentity = AgentExecutionActivationPayloadIdentity.ForRun(agent, request);
        if (AgentExecutionWorkContext.CurrentJobDelivery is { } job)
        {
            if (job.Fence != fence) throw new InvalidOperationException("Job execution owner mismatch.");
            await coordinator.ValidateActivatedJobFenceAsync(fence,
                new AgentExecutionScope(request.SessionId, agent.AgentId), request.ThreadId,
                ExecutionActivationKind.Run, null, payloadIdentity, null, job.Lease, cancellationToken);
            return;
        }
        await coordinator.EnterActivatedFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.Run,
            approvalId: null,
            payloadIdentity,
            approvalDecision: null,
            ExecutionActivationDeliveryKind.Direct,
            Guid.NewGuid().ToString("N"),
            cancellationToken);
    }

    private async Task ValidateApprovalExecutionAdmissionAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null) return;
        AgentExecutionAdmissionCoordinator coordinator = _executionAdmissionCoordinator ??
            throw new InvalidOperationException(
                "AgentExecution activation was requested but its admission coordinator is unavailable.");
        if (request.ThreadId != fence.PrimaryThreadId ||
            fence.Kind != ExecutionActivationKind.ApprovalResume ||
            request.ApprovalId != fence.ApprovalId)
            throw new InvalidOperationException(
                "The AgentExecution activation fence does not match the Approval resume request.");
        string payloadIdentity =
            AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, request);
        if (AgentExecutionWorkContext.CurrentJobDelivery is { } job)
        {
            if (job.Fence != fence) throw new InvalidOperationException("Job execution owner mismatch.");
            await coordinator.ValidateActivatedJobFenceAsync(fence,
                new AgentExecutionScope(request.SessionId, agent.AgentId), request.ThreadId,
                ExecutionActivationKind.ApprovalResume, request.ApprovalId, payloadIdentity,
                request.Decision, job.Lease, cancellationToken);
            return;
        }
        await coordinator.EnterActivatedFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.ApprovalResume,
            request.ApprovalId,
            payloadIdentity,
            request.Decision,
            ExecutionActivationDeliveryKind.Direct,
            Guid.NewGuid().ToString("N"),
            cancellationToken);
    }
}
