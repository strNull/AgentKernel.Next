using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default diagnostics reader that aggregates state from the kernel stores.
/// </summary>
public sealed class DefaultAgentRunSnapshotReader : IAgentRunSnapshotReader
{
    private readonly IThreadStateStore _threadStateStore;
    private readonly IConversationStore? _conversationStore;
    private readonly IOrchestrationEventStore? _eventStore;
    private readonly IToolExecutionAuditStore? _toolExecutionAuditStore;
    private readonly IAgentArtifactStore? _artifactStore;
    private readonly IModelInvocationAuditStore? _modelInvocationAuditStore;
    private readonly IAgentRunControlStore? _runControlStore;
    private readonly IAgentPlanStore? _planStore;

    public DefaultAgentRunSnapshotReader(
        IThreadStateStore threadStateStore,
        IConversationStore? conversationStore = null,
        IOrchestrationEventStore? eventStore = null,
        IToolExecutionAuditStore? toolExecutionAuditStore = null,
        IAgentArtifactStore? artifactStore = null,
        IModelInvocationAuditStore? modelInvocationAuditStore = null,
        IAgentRunControlStore? runControlStore = null,
        IAgentPlanStore? planStore = null)
    {
        _threadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        _conversationStore = conversationStore;
        _eventStore = eventStore;
        _toolExecutionAuditStore = toolExecutionAuditStore;
        _artifactStore = artifactStore;
        _modelInvocationAuditStore = modelInvocationAuditStore;
        _runControlStore = runControlStore;
        _planStore = planStore;
    }

    public async Task<AgentRunSnapshot> GetSnapshotAsync(
        AgentRunSnapshotRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ConversationThread? thread = await _threadStateStore.GetAsync(
            request.ThreadId,
            cancellationToken);
        WorkflowCheckpoint? checkpoint = await _threadStateStore.GetLatestCheckpointAsync(
            request.ThreadId,
            cancellationToken);
        AgentRunControlSignal? controlSignal = _runControlStore is null
            ? null
            : await _runControlStore.GetLatestAsync(request.ThreadId, cancellationToken);

        int messageTake = NormalizeTake(request.RecentMessageCount);
        int eventTake = NormalizeTake(request.RecentEventCount);
        int toolExecutionTake = NormalizeTake(request.RecentToolExecutionCount);
        int artifactTake = NormalizeTake(request.RecentArtifactCount);
        int modelInvocationTake = NormalizeTake(request.RecentModelInvocationCount);
        int errorTake = NormalizeTake(request.RecentErrorCount);

        IReadOnlyList<MultimodalMessage> messages = _conversationStore is null || messageTake == 0
            ? Array.Empty<MultimodalMessage>()
            : await _conversationStore.GetMessagesAsync(
                request.ThreadId,
                messageTake,
                cancellationToken);
        IReadOnlyList<OrchestrationEvent> events = _eventStore is null || eventTake == 0
            ? Array.Empty<OrchestrationEvent>()
            : await _eventStore.QueryAsync(
                new OrchestrationEventQuery(
                    SessionId: thread?.SessionId ?? checkpoint?.SessionId,
                    ThreadId: request.ThreadId,
                    Take: eventTake),
                cancellationToken);
        IReadOnlyList<ToolExecutionRecord> toolExecutions = _toolExecutionAuditStore is null || toolExecutionTake == 0
            ? Array.Empty<ToolExecutionRecord>()
            : await _toolExecutionAuditStore.QueryAsync(
                new ToolExecutionAuditQuery(
                    SessionId: thread?.SessionId ?? checkpoint?.SessionId,
                    ThreadId: request.ThreadId,
                    Take: toolExecutionTake),
                cancellationToken);
        IReadOnlyList<AgentArtifact> artifacts = _artifactStore is null || artifactTake == 0
            ? Array.Empty<AgentArtifact>()
            : await _artifactStore.QueryAsync(
                new AgentArtifactQuery(
                    SessionId: thread?.SessionId ?? checkpoint?.SessionId,
                    ThreadId: request.ThreadId,
                    Take: artifactTake),
                cancellationToken);
        IReadOnlyList<ModelInvocationRecord> modelInvocations = _modelInvocationAuditStore is null || modelInvocationTake == 0
            ? Array.Empty<ModelInvocationRecord>()
            : await _modelInvocationAuditStore.QueryAsync(
                new ModelInvocationAuditQuery(
                    SessionId: thread?.SessionId ?? checkpoint?.SessionId,
                    ThreadId: request.ThreadId,
                    Take: modelInvocationTake),
                cancellationToken);
        IReadOnlyList<AgentKernelErrorOccurrence> errors = errorTake == 0
            ? Array.Empty<AgentKernelErrorOccurrence>()
            : CollectErrors(events, toolExecutions, modelInvocations)
                .OrderByDescending(error => error.OccurredAtUtc)
                .Take(errorTake)
                .ToArray();
        AgentPlan? latestPlan = await GetLatestPlanAsync(
            thread,
            checkpoint,
            request.ThreadId,
            cancellationToken);
        PlanCheckpoint? latestPlanCheckpoint = latestPlan is null || _planStore is null
            ? null
            : await _planStore.GetLatestPlanCheckpointAsync(latestPlan.PlanId, cancellationToken);

        return new AgentRunSnapshot(
            thread,
            checkpoint,
            controlSignal,
            messages,
            events,
            toolExecutions,
            artifacts,
            modelInvocations,
            errors,
            latestPlan,
            latestPlanCheckpoint);
    }

    private static int NormalizeTake(int take)
    {
        return take <= 0 ? 0 : Math.Min(take, 1000);
    }

    private static IEnumerable<AgentKernelErrorOccurrence> CollectErrors(
        IReadOnlyList<OrchestrationEvent> events,
        IReadOnlyList<ToolExecutionRecord> toolExecutions,
        IReadOnlyList<ModelInvocationRecord> modelInvocations)
    {
        foreach (OrchestrationEvent @event in events)
        {
            if (@event.Metadata.TryReadKernelError(@event.Message, out AgentKernelError? error) && error is not null)
            {
                yield return new AgentKernelErrorOccurrence(
                    error,
                    @event.CreatedAtUtc,
                    "orchestration-event",
                    GetEventSourceId(@event),
                    @event.SessionId,
                    @event.Metadata is not null && @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.ThreadId, out string? threadId)
                        ? threadId
                        : null,
                    @event.Metadata is not null && @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.AgentId, out string? agentId)
                        ? agentId
                        : null);
            }
        }

        foreach (ToolExecutionRecord record in toolExecutions)
        {
            if (record.Metadata.TryReadKernelError(record.Error ?? record.OutputPreview, out AgentKernelError? error) && error is not null)
            {
                yield return new AgentKernelErrorOccurrence(
                    error,
                    record.CompletedAtUtc,
                    "tool-execution",
                    record.RecordId,
                    record.SessionId,
                    record.ThreadId,
                    record.AgentId);
            }
        }

        foreach (ModelInvocationRecord record in modelInvocations)
        {
            if (record.Metadata.TryReadKernelError(record.ErrorMessage, out AgentKernelError? error) && error is not null)
            {
                yield return new AgentKernelErrorOccurrence(
                    error,
                    record.CompletedAtUtc,
                    "model-invocation",
                    record.RecordId,
                    record.SessionId,
                    record.ThreadId,
                    record.AgentId);
            }
        }
    }

    private async Task<AgentPlan?> GetLatestPlanAsync(
        ConversationThread? thread,
        WorkflowCheckpoint? checkpoint,
        string threadId,
        CancellationToken cancellationToken)
    {
        if (_planStore is null)
        {
            return null;
        }

        if (checkpoint?.Metadata is not null &&
            checkpoint.Metadata.TryGetValue(AgentPlanMetadataKeys.PlanId, out string? planId) &&
            !string.IsNullOrWhiteSpace(planId))
        {
            AgentPlan? checkpointPlan = await _planStore.GetPlanAsync(planId, cancellationToken);
            if (checkpointPlan is not null)
            {
                return checkpointPlan;
            }
        }

        IReadOnlyList<AgentPlan> plans = await _planStore.QueryPlansAsync(
            new AgentPlanQuery(
                SessionId: thread?.SessionId ?? checkpoint?.SessionId,
                ThreadId: threadId,
                AgentId: thread?.AgentId ?? checkpoint?.AgentId,
                Take: 1),
            cancellationToken);
        return plans.FirstOrDefault();
    }

    private static string GetEventSourceId(OrchestrationEvent @event)
    {
        if (@event.Metadata is not null &&
            @event.Metadata.TryGetValue(AgentRunJobMetadataKeys.JobId, out string? jobId) &&
            !string.IsNullOrWhiteSpace(jobId))
        {
            return jobId;
        }

        if (@event.Metadata is not null &&
            @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.ToolId, out string? toolId) &&
            !string.IsNullOrWhiteSpace(toolId))
        {
            return toolId;
        }

        return @event.EventType.ToString();
    }
}
