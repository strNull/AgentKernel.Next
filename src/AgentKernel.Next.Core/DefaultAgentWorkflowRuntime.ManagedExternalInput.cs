using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private readonly AsyncLocal<ManagedExternalInputPolicy?> _managedExternalInputPolicy = new();

    private bool HasManagedExternalInputCapability => AgentExecutionWorkContext.Current is not null &&
        _executionBoundaryStore is IAgentExecutionExternalInputStore &&
        _managedExternalInputPolicy.Value == ManagedExternalInputPolicy.TextV1;

    private async Task<ManagedExternalInputPolicy?> ReadManagedExternalInputPolicyAsync(
        AgentExecutionScope scope, AgentExecutionActivationFence fence, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot snapshot = await RequireBoundaryStore().GetAsync(scope, fence.AgentExecutionId, cancellationToken) ??
            throw new InvalidOperationException("Managed execution enrollment is unavailable.");
        if (snapshot.Scope != scope || snapshot.Record.AgentExecutionId != fence.AgentExecutionId ||
            snapshot.Record.PrimaryThreadId != fence.PrimaryThreadId || !ManagedExternalInputRules.ValidateState(snapshot))
            throw new InvalidOperationException("Managed execution enrollment is invalid.");
        if (snapshot.ManagedExternalInputs is not { } state) return null;
        if (_executionBoundaryStore is not IAgentExecutionExternalInputStore || snapshot.Start is not { } start ||
            !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, start))
            throw new InvalidOperationException("Managed external input enrollment source is unavailable.");
        return state.Policy;
    }

    public async Task<AgentRunResult> ResumeManagedExternalInputAsync(AgentProfile agent,
        ManagedExternalInputResumeRequest request, IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionActivationFence fence = request.ExecutionAdmission ??
            throw new InvalidOperationException("Managed input requires a fenced Job delivery.");
        AgentExecutionWorkContext.JobDelivery job = AgentExecutionWorkContext.CurrentJobDelivery ??
            throw new InvalidOperationException("Managed input cannot execute outside its original Job lease.");
        if (job.Fence != fence || fence.Kind != ExecutionActivationKind.ExternalInputResume ||
            fence.ApprovalId is not null || request.ThreadId != fence.PrimaryThreadId ||
            string.IsNullOrWhiteSpace(fence.ContinuationRequestId) ||
            _executionBoundaryStore is not IAgentExecutionExternalInputStore ||
            _executionAdmissionCoordinator is null)
            throw new InvalidOperationException("Managed input delivery identity is unavailable or changed.");
        ValidateBoundaryCoverage();
        AgentExecutionScope scope = new(request.SessionId, agent.AgentId);
        await VerifyExecutionBudgetAsync(scope, fence, agent, cancellationToken);
        await _executionAdmissionCoordinator.ValidateActivatedJobFenceAsync(fence, scope, request.ThreadId,
            ExecutionActivationKind.ExternalInputResume, null,
            AgentExecutionActivationPayloadIdentity.ForExternalInputResume(agent, request), null, job.Lease, cancellationToken);
        return await AgentExecutionWorkContext.RunAsync(RequireBoundaryStore(), scope, fence,
            () => RunWithGoalContinuityAsync(agent, scope, fence, null, null,
                () => ResumeManagedExternalInputCoreAsync(agent, request, job, progress, cancellationToken), cancellationToken),
            cancellationToken);
    }

    private async Task<AgentRunResult> ResumeManagedExternalInputCoreAsync(AgentProfile agent,
        ManagedExternalInputResumeRequest request, AgentExecutionWorkContext.JobDelivery job,
        IProgress<OrchestrationEvent>? progress, CancellationToken cancellationToken)
    {
        IAgentExecutionExternalInputStore store = (IAgentExecutionExternalInputStore)RequireBoundaryStore();
        AgentExecutionActivationFence fence = request.ExecutionAdmission!;
        AgentExecutionScope scope = new(request.SessionId, agent.AgentId);
        AgentExecutionSnapshot snapshot = await store.GetAsync(scope, fence.AgentExecutionId, cancellationToken) ??
            throw new InvalidOperationException("Managed input execution is unavailable.");
        ManagedExternalInputRecord input = await store.GetManagedExternalInputAsync(scope, fence.AgentExecutionId,
            request.Submission.RequestId, cancellationToken) ??
            throw new InvalidOperationException("Managed input request is unavailable.");
        AgentProfile? sourceAgent = input.SourceAdmissionId == snapshot.Start?.Plan.AdmissionId
            ? snapshot.StartPayload?.Payload.Agent
            : snapshot.ContinuationPayloads.SingleOrDefault(p => p.RequestId ==
                snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == input.SourceAdmissionId)?.RequestId)?.Payload.Agent;
        if (!ManagedExternalInputRules.ValidateState(snapshot) ||
            input.Response is not { } response || response.ContinuationRequestId != fence.ContinuationRequestId ||
            response.Submission != request.Submission || !ManagedExternalInputRules.MatchesInput(input, request.Submission) ||
            input.Request.RunId != fence.RunId || input.SourceActivationId == fence.ActivationId ||
            input.Request.SessionId != scope.SessionId || input.Request.AgentId != scope.AgentId || input.Request.ThreadId != request.ThreadId ||
            !ManagedExternalInputRules.CanContinueIteration(input.Request.Checkpoint.Iteration, agent.ExecutionPolicy.MaxToolIterations) ||
            sourceAgent is null || !AgentExecutionContinuationCoordinator.ExternalInputSourceIsValid(snapshot, input) ||
            ExecutionIterationBudgetRules.AgentProfileIdentity(sourceAgent) != ExecutionIterationBudgetRules.AgentProfileIdentity(agent) ||
            ExecutionCheckpointIdentity.Compute(input.Request.Checkpoint) != input.CheckpointDigest)
            throw new InvalidOperationException("Managed input source or remaining Run allowance is invalid.");
        SessionDescriptor session = await _conversationStore.GetSessionAsync(scope.SessionId, cancellationToken) ??
            throw new InvalidOperationException("Managed input session is unavailable.");
        ConversationThread thread = await _threadStateStore.GetAsync(request.ThreadId, cancellationToken) ??
            throw new InvalidOperationException("Managed input thread is unavailable.");
        if (thread.SessionId != scope.SessionId || thread.AgentId != scope.AgentId)
            throw new InvalidOperationException("Managed input thread scope changed.");
        ManagedExternalInputWriteResult applied = await store.ApplyManagedExternalInputAsync(
            new(scope, fence.AgentExecutionId, fence.ContinuationRequestId!, fence, job.Lease), cancellationToken);
        if (applied.Disposition is not (ManagedExternalInputWriteDisposition.Applied or ManagedExternalInputWriteDisposition.Idempotent) ||
            applied.Input?.Response is not { InputApplied: true })
            throw new InvalidOperationException("Managed input history application could not be proven.");

        ExternalInputRequest pending = input.Request;
        MultimodalMessage userMessage = ManagedExternalInputRules.CreateUserMessage(request.Submission, fence.ContinuationRequestId!);
        ToolResult controlResult = new(pending.SourceToolCallId, ManagedExternalInputRules.ControlToolId, true,
            "The requested external input was supplied by the host.", Code: ExternalInputResolutionCodes.InputReceived);
        IReadOnlyDictionary<string, string> trace = MergeMetadata(pending.Checkpoint.Metadata,
            new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.RunId] = fence.RunId,
                [OrchestrationEventMetadataKeys.SessionId] = scope.SessionId,
                [OrchestrationEventMetadataKeys.ThreadId] = request.ThreadId,
                [OrchestrationEventMetadataKeys.AgentId] = agent.AgentId,
                [OrchestrationEventMetadataKeys.ExecutionStatus] = "running",
                [OrchestrationEventMetadataKeys.ExternalInputRequestId] = pending.RequestId,
                [OrchestrationEventMetadataKeys.ResumeAttemptId] = fence.ContinuationRequestId!
            });
        WorkflowCheckpoint received = CreateCheckpoint(pending.Checkpoint.Iteration,
            WorkflowCheckpointKind.ExternalInputReceived, session, thread.ThreadId, agent.AgentId,
            pending.Checkpoint.LastAssistantMessageId, metadata: trace);
        await SaveExecutionCheckpointAsync(received, cancellationToken);
        await SavePlanCheckpointIfPresentAsync(received, AgentPlanStatus.Running, cancellationToken);
        thread = await _threadStateStore.UpdateStatusAsync(thread.ThreadId, ConversationThreadStatus.Active, cancellationToken);
        return await ContinueWorkflowAsync(agent, session, thread, userMessage, pending.Checkpoint.Iteration + 1,
            received, new List<ToolResult> { controlResult }, pending.ResponseFormat, trace, contextState: null,
            progress, cancellationToken);
    }
}
