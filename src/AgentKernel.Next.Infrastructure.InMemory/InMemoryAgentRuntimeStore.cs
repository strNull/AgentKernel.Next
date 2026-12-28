using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory runtime store bundle for tests, demos, and lightweight hosts.
/// </summary>
public sealed partial class InMemoryAgentRuntimeStore : IAgentRuntimeStore, IExternalInputStore, IToolExecutionStateStore, IAgentExecutionAdmissionStore
{
    private readonly InMemoryConversationStore _conversationStore;
    private readonly InMemoryThreadStateStore _threadStateStore;
    private readonly InMemoryApprovalStore _approvalStore;
    private readonly InMemoryToolExecutionAuditStore _toolExecutionAuditStore;
    private readonly InMemoryToolExecutionStateStore _toolExecutionStateStore;
    private readonly InMemoryOrchestrationEventStore _orchestrationEventStore;
    private readonly InMemoryAgentArtifactStore _artifactStore;
    private readonly InMemoryAgentRunControlStore _runControlStore;
    private readonly InMemoryAgentRunJobStore _runJobStore;
    private readonly InMemoryAgentPlanStore _planStore;
    private readonly InMemoryMemoryAccessAuditStore _memoryAccessAuditStore;
    private readonly InMemoryModelInvocationAuditStore _modelInvocationAuditStore;
    private readonly InMemoryExternalInputStore _externalInputStore;
    private readonly InMemoryAgentExecutionStore _agentExecutionStore;

    public InMemoryAgentRuntimeStore()
        : this(
            new InMemoryConversationStore(),
            new InMemoryThreadStateStore(),
            new InMemoryApprovalStore(),
            new InMemoryToolExecutionAuditStore(),
            new InMemoryOrchestrationEventStore(),
            new InMemoryAgentArtifactStore(),
            new InMemoryAgentRunControlStore(),
            new InMemoryAgentRunJobStore(),
            new InMemoryMemoryAccessAuditStore(),
            new InMemoryModelInvocationAuditStore(),
            new InMemoryAgentPlanStore())
    {
    }

    public InMemoryAgentRuntimeStore(
        InMemoryConversationStore conversationStore,
        InMemoryThreadStateStore threadStateStore,
        InMemoryApprovalStore approvalStore,
        InMemoryToolExecutionAuditStore toolExecutionAuditStore,
        InMemoryOrchestrationEventStore orchestrationEventStore,
        InMemoryAgentArtifactStore artifactStore,
        InMemoryAgentRunControlStore runControlStore,
        InMemoryAgentRunJobStore runJobStore,
        InMemoryMemoryAccessAuditStore memoryAccessAuditStore,
        InMemoryModelInvocationAuditStore? modelInvocationAuditStore = null,
        InMemoryAgentPlanStore? planStore = null)
    {
        _conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        _threadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        _approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        _toolExecutionAuditStore = toolExecutionAuditStore ?? throw new ArgumentNullException(nameof(toolExecutionAuditStore));
        _toolExecutionStateStore = new InMemoryToolExecutionStateStore();
        _orchestrationEventStore = orchestrationEventStore ?? throw new ArgumentNullException(nameof(orchestrationEventStore));
        _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        _runControlStore = runControlStore ?? throw new ArgumentNullException(nameof(runControlStore));
        _runJobStore = runJobStore ?? throw new ArgumentNullException(nameof(runJobStore));
        _planStore = planStore ?? new InMemoryAgentPlanStore();
        _memoryAccessAuditStore = memoryAccessAuditStore ?? throw new ArgumentNullException(nameof(memoryAccessAuditStore));
        _modelInvocationAuditStore = modelInvocationAuditStore ?? new InMemoryModelInvocationAuditStore();
        _externalInputStore = new InMemoryExternalInputStore();
        _agentExecutionStore = new InMemoryAgentExecutionStore();
    }

    public Task<SessionDescriptor> GetOrCreateSessionAsync(
        string sessionId,
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore.GetOrCreateSessionAsync(sessionId, agent, cancellationToken);
    }

    public Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore.GetSessionAsync(sessionId, cancellationToken);
    }

    public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore.QuerySessionsAsync(query, cancellationToken);
    }

    public Task AppendMessageAsync(
        string threadId,
        MultimodalMessage message,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore.AppendMessageAsync(threadId, message, cancellationToken);
    }

    public Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
        string threadId,
        int take,
        CancellationToken cancellationToken = default)
    {
        return _conversationStore.GetMessagesAsync(threadId, take, cancellationToken);
    }

    public Task<ConversationThread> GetOrCreateAsync(
        SessionDescriptor session,
        string? threadId = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.GetOrCreateAsync(session, threadId, metadata, cancellationToken);
    }

    public Task<ConversationThread?> GetAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.GetAsync(threadId, cancellationToken);
    }

    public Task<IReadOnlyList<ConversationThread>> QueryAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.QueryAsync(query, cancellationToken);
    }

    public Task<ConversationThread> UpdateStatusAsync(
        string threadId,
        ConversationThreadStatus status,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.UpdateStatusAsync(threadId, status, cancellationToken);
    }

    public Task SaveCheckpointAsync(
        WorkflowCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.SaveCheckpointAsync(checkpoint, cancellationToken);
    }

    public Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.GetCheckpointAsync(checkpointId, cancellationToken);
    }

    public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return _threadStateStore.GetLatestCheckpointAsync(threadId, cancellationToken);
    }

    public Task SaveAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.SaveAsync(request, cancellationToken);
    }

    async Task<ApprovalRequest?> IApprovalStore.GetAsync(
        string approvalId,
        CancellationToken cancellationToken)
    {
        return await _approvalStore.GetAsync(approvalId, cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.QueryAsync(query, cancellationToken);
    }

    public Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
        ApprovalRequest expectedApproval,
        ApprovalResolution resolution,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.TryRecordDecisionAsync(expectedApproval, resolution, cancellationToken);
    }

    public Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
        ApprovalContinuationClaimRequest claim,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.TryClaimContinuationAsync(claim, cancellationToken);
    }

    public Task<ApprovalResolution?> GetResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.GetResolutionAsync(approvalId, cancellationToken);
    }

    public Task<ApprovalContinuation?> GetContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.GetContinuationAsync(approvalId, cancellationToken);
    }

    public Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
        ApprovalContinuationClaimIdentity claim,
        DateTimeOffset appliedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return _approvalStore.TryMarkContinuationAppliedAsync(claim, appliedAtUtc, cancellationToken);
    }

    public Task RecordAsync(
        ToolExecutionRecord record,
        CancellationToken cancellationToken = default)
    {
        return _toolExecutionAuditStore.RecordAsync(record, cancellationToken);
    }

    async Task<ToolExecutionRecord?> IToolExecutionAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        return await _toolExecutionAuditStore.GetAsync(recordId, cancellationToken);
    }

    public Task<IReadOnlyList<ToolExecutionRecord>> QueryAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return _toolExecutionAuditStore.QueryAsync(query, cancellationToken);
    }

    public Task<ToolExecutionPrepareResult> TryPrepareAsync(
        ToolExecutionPreparation preparation,
        CancellationToken cancellationToken = default) =>
        _toolExecutionStateStore.TryPrepareAsync(preparation, cancellationToken);

    public Task<ToolExecutionStartResult> TryStartAsync(
        ToolExecutionStartRequest request,
        CancellationToken cancellationToken = default) =>
        _toolExecutionStateStore.TryStartAsync(request, cancellationToken);

    public Task<ToolExecutionCompleteResult> TryCompleteAsync(
        ToolExecutionCompletion completion,
        CancellationToken cancellationToken = default) =>
        _toolExecutionStateStore.TryCompleteAsync(completion, cancellationToken);

    public Task<ToolExecutionState?> GetToolExecutionStateAsync(
        string executionId,
        CancellationToken cancellationToken = default) =>
        _toolExecutionStateStore.GetToolExecutionStateAsync(executionId, cancellationToken);

    public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
        ToolExecutionStateQuery query,
        CancellationToken cancellationToken = default) =>
        _toolExecutionStateStore.QueryToolExecutionStatesAsync(query, cancellationToken);

    public Task RecordAsync(
        OrchestrationEvent @event,
        CancellationToken cancellationToken = default)
    {
        return _orchestrationEventStore.RecordAsync(@event, cancellationToken);
    }

    Task<OrchestrationEvent?> IOrchestrationEventStore.GetAsync(
        string eventId,
        CancellationToken cancellationToken)
    {
        return _orchestrationEventStore.GetAsync(eventId, cancellationToken);
    }

    public Task<IReadOnlyList<OrchestrationEvent>> QueryAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default)
    {
        return _orchestrationEventStore.QueryAsync(query, cancellationToken);
    }

    public Task<AgentArtifact> SaveAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        return _artifactStore.SaveAsync(request, content, cancellationToken);
    }

    async Task<AgentArtifact?> IAgentArtifactStore.GetAsync(
        string artifactId,
        CancellationToken cancellationToken)
    {
        return await _artifactStore.GetAsync(artifactId, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        return _artifactStore.OpenReadAsync(artifactId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentArtifact>> QueryAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        return _artifactStore.QueryAsync(query, cancellationToken);
    }

    public Task SignalAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default)
    {
        return _runControlStore.SignalAsync(signal, cancellationToken);
    }

    public Task<AgentRunControlSignal?> GetSignalAsync(
        string threadId, string signalId, CancellationToken cancellationToken = default) =>
        _runControlStore.GetSignalAsync(threadId, signalId, cancellationToken);

    public Task<AgentRunControlSignal?> GetLatestAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return _runControlStore.GetLatestAsync(threadId, cancellationToken);
    }

    public Task ClearAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default)
    {
        return _runControlStore.ClearAsync(threadId, signalId, cancellationToken);
    }

    public Task<bool> CreateAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload payload,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.CreateAsync(job, payload, cancellationToken);
    }

    async Task<AgentRunJobDescriptor?> IAgentRunJobStore.GetAsync(
        string jobId,
        CancellationToken cancellationToken)
    {
        return await _runJobStore.GetAsync(jobId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.QueryAsync(query, cancellationToken);
    }

    public Task<AgentRunJobPayload?> GetPayloadAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.GetPayloadAsync(jobId, cancellationToken);
    }

    public Task<AgentRunJobDescriptor?> TryAcquireAsync(
        string jobId,
        string ownerId,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.TryAcquireAsync(jobId, ownerId, leaseDuration, nowUtc, cancellationToken);
    }

    public Task<AgentRunJobDescriptor> RenewLeaseAsync(
        AgentRunJobLeaseIdentity lease,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.RenewLeaseAsync(lease, leaseDuration, nowUtc, cancellationToken);
    }

    public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.TryFinalizeAttemptAsync(lease, finalJob, result, nowUtc, cancellationToken);
    }

    public Task<AgentRunJobDescriptor?> TryRecoverAsync(
        AgentRunJobDescriptor observedExpiredJob,
        AgentRunJobDescriptor recoveredJob,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.TryRecoverAsync(observedExpiredJob, recoveredJob, nowUtc, cancellationToken);
    }

    public Task<AgentRunJobDescriptor?> TryRequestControlAsync(
        AgentRunJobDescriptor observedJob,
        AgentRunJobDescriptor requestedJob,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.TryRequestControlAsync(observedJob, requestedJob, cancellationToken);
    }

    public Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return _runJobStore.GetResultAsync(jobId, cancellationToken);
    }

    public Task SavePlanAsync(
        AgentPlan plan,
        CancellationToken cancellationToken = default)
    {
        return _planStore.SavePlanAsync(plan, cancellationToken);
    }

    public Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        return _planStore.GetPlanAsync(planId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default)
    {
        return _planStore.QueryPlansAsync(query, cancellationToken);
    }

    public Task SavePlanCheckpointAsync(
        PlanCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        return _planStore.SavePlanCheckpointAsync(checkpoint, cancellationToken);
    }

    public Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        return _planStore.GetLatestPlanCheckpointAsync(planId, cancellationToken);
    }

    public Task RecordAsync(
        MemoryAccessRecord record,
        CancellationToken cancellationToken = default)
    {
        return _memoryAccessAuditStore.RecordAsync(record, cancellationToken);
    }

    Task<MemoryAccessRecord?> IMemoryAccessAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        return _memoryAccessAuditStore.GetAsync(recordId, cancellationToken);
    }

    public Task<IReadOnlyList<MemoryAccessRecord>> QueryAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return _memoryAccessAuditStore.QueryAsync(query, cancellationToken);
    }

    public Task RecordAsync(
        ModelInvocationRecord record,
        CancellationToken cancellationToken = default)
    {
        return _modelInvocationAuditStore.RecordAsync(record, cancellationToken);
    }

    Task<ModelInvocationRecord?> IModelInvocationAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        return _modelInvocationAuditStore.GetAsync(recordId, cancellationToken);
    }

    public Task<IReadOnlyList<ModelInvocationRecord>> QueryAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return _modelInvocationAuditStore.QueryAsync(query, cancellationToken);
    }

    public Task SaveRequestAsync(
        ExternalInputRequest request,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.SaveRequestAsync(request, cancellationToken);
    }

    public Task<ExternalInputRequest?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.GetRequestAsync(requestId, cancellationToken);
    }

    public Task<IReadOnlyList<ExternalInputRequest>> QueryRequestsAsync(
        ExternalInputQuery query,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.QueryRequestsAsync(query, cancellationToken);
    }

    public Task<ExternalInputResolutionBeginResult> TryBeginResolutionAsync(
        ExternalInputResolution resolution,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.TryBeginResolutionAsync(resolution, cancellationToken);
    }

    public Task MarkInputAppliedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.MarkInputAppliedAsync(
            requestId,
            idempotencyKey,
            cancellationToken);
    }

    public Task MarkResolvedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        return _externalInputStore.MarkResolvedAsync(
            requestId,
            idempotencyKey,
            cancellationToken);
    }

    Task<ExternalInputResolution?> IExternalInputStore.GetResolutionAsync(
        string requestId,
        CancellationToken cancellationToken)
    {
        return _externalInputStore.GetResolutionAsync(requestId, cancellationToken);
    }

    Task<AgentExecutionWriteResult> IAgentExecutionStore.CreateAsync(
        AgentExecutionCreateRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.CreateAsync(request, cancellationToken);

    Task<AgentExecutionSnapshot?> IAgentExecutionStore.GetAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.GetAsync(scope, agentExecutionId, cancellationToken);

    Task<AgentExecutionWriteResult> IAgentExecutionStore.UpdateCasAsync(
        AgentExecutionUpdateRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.UpdateCasAsync(request, cancellationToken);

    Task<ExecutionAdmissionWriteResult> IAgentExecutionAdmissionStore.TryReserveAdmissionAsync(
        ExecutionAdmissionReserveRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.TryReserveAdmissionAsync(request, cancellationToken);

    Task<ExecutionAdmissionClaim?> IAgentExecutionAdmissionStore.GetAdmissionAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.GetAdmissionAsync(scope, agentExecutionId, cancellationToken);

    Task<ExecutionAdmissionWriteResult> IAgentExecutionAdmissionStore.UpdateAdmissionPhaseAsync(
        ExecutionAdmissionPhaseUpdateRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.UpdateAdmissionPhaseAsync(request, cancellationToken);

    Task<ExecutionAdmissionWriteResult> IAgentExecutionAdmissionStore.TryMarkAdmissionReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.TryMarkAdmissionReadyAsync(request, cancellationToken);

    Task<ExecutionAdmissionWriteResult> IAgentExecutionAdmissionStore.TryActivateAdmissionAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.TryActivateAdmissionAsync(request, cancellationToken);

    Task<ExecutionAdmissionWriteResult> IAgentExecutionAdmissionStore.TryEnterActivatedAdmissionAsync(
        ExecutionActivationEntryRequest request,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.TryEnterActivatedAdmissionAsync(request, cancellationToken);

    Task<IReadOnlyList<AgentExecutionSnapshot>> IAgentExecutionStore.ListByCorrelationAsync(
        AgentExecutionScope scope,
        AgentExecutionCorrelation correlation,
        int take,
        CancellationToken cancellationToken) =>
        _agentExecutionStore.ListByCorrelationAsync(scope, correlation, take, cancellationToken);
}
