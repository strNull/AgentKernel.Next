using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default diagnostics reader that normalizes workflow state into a replay timeline.
/// </summary>
public sealed class DefaultAgentRunTimelineReader : IAgentRunTimelineReader
{
    private readonly IThreadStateStore _threadStateStore;
    private readonly IConversationStore? _conversationStore;
    private readonly IOrchestrationEventStore? _eventStore;
    private readonly IToolExecutionAuditStore? _toolExecutionAuditStore;
    private readonly IModelInvocationAuditStore? _modelInvocationAuditStore;
    private readonly IAgentArtifactStore? _artifactStore;
    private readonly IAgentRunControlStore? _runControlStore;
    private readonly IAgentPlanStore? _planStore;

    public DefaultAgentRunTimelineReader(
        IThreadStateStore threadStateStore,
        IConversationStore? conversationStore = null,
        IOrchestrationEventStore? eventStore = null,
        IToolExecutionAuditStore? toolExecutionAuditStore = null,
        IModelInvocationAuditStore? modelInvocationAuditStore = null,
        IAgentArtifactStore? artifactStore = null,
        IAgentRunControlStore? runControlStore = null,
        IAgentPlanStore? planStore = null)
    {
        _threadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        _conversationStore = conversationStore;
        _eventStore = eventStore;
        _toolExecutionAuditStore = toolExecutionAuditStore;
        _modelInvocationAuditStore = modelInvocationAuditStore;
        _artifactStore = artifactStore;
        _runControlStore = runControlStore;
        _planStore = planStore;
    }

    public async Task<AgentRunTimeline> GetTimelineAsync(
        AgentRunTimelineRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        int take = NormalizeTake(request.Take);
        if (take == 0)
        {
            return new AgentRunTimeline(request.ThreadId, Array.Empty<AgentRunTimelineItem>());
        }

        ConversationThread? thread = await _threadStateStore.GetAsync(request.ThreadId, cancellationToken);
        WorkflowCheckpoint? checkpoint = await _threadStateStore.GetLatestCheckpointAsync(request.ThreadId, cancellationToken);
        string? sessionId = thread?.SessionId ?? checkpoint?.SessionId;
        string? agentId = thread?.AgentId ?? checkpoint?.AgentId;

        List<AgentRunTimelineItem> items = new();
        if (request.IncludeMessages && _conversationStore is not null)
        {
            IReadOnlyList<MultimodalMessage> messages = await _conversationStore.GetMessagesAsync(
                request.ThreadId,
                take,
                cancellationToken);
            items.AddRange(messages.Select(message => FromMessage(message, sessionId, request.ThreadId, agentId)));
        }

        if (request.IncludeEvents && _eventStore is not null)
        {
            IReadOnlyList<OrchestrationEvent> events = await _eventStore.QueryAsync(
                new OrchestrationEventQuery(
                    SessionId: sessionId,
                    ThreadId: request.ThreadId,
                    Take: take),
                cancellationToken);
            items.AddRange(events.Select(@event => FromEvent(@event, request.ThreadId, agentId)));
        }

        if (request.IncludeToolExecutions && _toolExecutionAuditStore is not null)
        {
            IReadOnlyList<ToolExecutionRecord> records = await _toolExecutionAuditStore.QueryAsync(
                new ToolExecutionAuditQuery(
                    SessionId: sessionId,
                    ThreadId: request.ThreadId,
                    Take: take),
                cancellationToken);
            items.AddRange(records.Select(FromToolExecution));
        }

        if (request.IncludeModelInvocations && _modelInvocationAuditStore is not null)
        {
            IReadOnlyList<ModelInvocationRecord> records = await _modelInvocationAuditStore.QueryAsync(
                new ModelInvocationAuditQuery(
                    SessionId: sessionId,
                    ThreadId: request.ThreadId,
                    Take: take),
                cancellationToken);
            items.AddRange(records.Select(FromModelInvocation));
        }

        if (request.IncludeLatestCheckpoint && checkpoint is not null)
        {
            items.Add(FromCheckpoint(checkpoint));
        }

        if (request.IncludeControlSignal && _runControlStore is not null)
        {
            AgentRunControlSignal? signal = await _runControlStore.GetLatestAsync(request.ThreadId, cancellationToken);
            if (signal is not null)
            {
                items.Add(FromControlSignal(signal, sessionId, agentId));
            }
        }

        if (request.IncludeArtifacts && _artifactStore is not null)
        {
            IReadOnlyList<AgentArtifact> artifacts = await _artifactStore.QueryAsync(
                new AgentArtifactQuery(
                    SessionId: sessionId,
                    ThreadId: request.ThreadId,
                    Take: take),
                cancellationToken);
            items.AddRange(artifacts.Select(FromArtifact));
        }

        if (request.IncludeLatestPlan && _planStore is not null)
        {
            AgentPlan? latestPlan = await GetLatestPlanAsync(
                request.ThreadId,
                sessionId,
                agentId,
                checkpoint,
                cancellationToken);
            if (latestPlan is not null)
            {
                items.Add(FromPlan(latestPlan, sessionId));
                PlanCheckpoint? planCheckpoint = await _planStore.GetLatestPlanCheckpointAsync(
                    latestPlan.PlanId,
                    cancellationToken);
                if (planCheckpoint is not null)
                {
                    items.Add(FromPlanCheckpoint(planCheckpoint, latestPlan, sessionId));
                }
            }
        }

        IOrderedEnumerable<AgentRunTimelineItem> ordered = request.Ascending
            ? items.OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.ItemId, StringComparer.Ordinal)
            : items.OrderByDescending(item => item.OccurredAtUtc).ThenBy(item => item.ItemId, StringComparer.Ordinal);
        AgentRunTimelineItem[] filtered = ordered
            .Where(item => IsAfterCursor(item, request))
            .Take(take + 1)
            .ToArray();
        AgentRunTimelineItem[] page = filtered.Take(take).ToArray();
        AgentRunTimelineItem? last = page.LastOrDefault();

        return new AgentRunTimeline(
            request.ThreadId,
            page,
            last?.OccurredAtUtc,
            last?.ItemId,
            filtered.Length > take);
    }

    private static AgentRunTimelineItem FromMessage(
        MultimodalMessage message,
        string? sessionId,
        string threadId,
        string? agentId)
    {
        Dictionary<string, string> metadata = new()
        {
            [MessageMetadataKeys.Role] = message.Role.ToString(),
            [MessageMetadataKeys.PartCount] = message.Parts.Count.ToString()
        };

        if (!string.IsNullOrWhiteSpace(message.ToolCallId))
        {
            metadata[MessageMetadataKeys.ToolCallId] = message.ToolCallId;
        }

        if (message.ToolCalls is not null && message.ToolCalls.Count > 0)
        {
            metadata[MessageMetadataKeys.ToolCallCount] = message.ToolCalls.Count.ToString();
        }

        return new AgentRunTimelineItem(
            message.MessageId,
            AgentRunTimelineItemKind.Message,
            message.CreatedAtUtc,
            sessionId,
            threadId,
            agentId,
            $"{message.Role} message",
            Truncate(message.GetPrimaryText(), 400),
            "message",
            message.MessageId,
            metadata);
    }

    private static AgentRunTimelineItem FromEvent(
        OrchestrationEvent @event,
        string threadId,
        string? agentId)
    {
        AgentRunTimelineItemKind kind = GetEventItemKind(@event.EventType);
        IReadOnlyDictionary<string, string>? metadata = EnrichErrorMetadata(@event.Metadata, @event.Message);
        return new AgentRunTimelineItem(
            @event.EventId,
            kind,
            @event.CreatedAtUtc,
            @event.SessionId,
            threadId,
            agentId,
            @event.EventType.ToString(),
            @event.Message,
            GetEventSourceType(kind),
            GetEventSourceId(@event),
            metadata);
    }

    private static AgentRunTimelineItem FromToolExecution(ToolExecutionRecord record)
    {
        Dictionary<string, string> metadata = new()
        {
            [OrchestrationEventMetadataKeys.ToolId] = record.ToolId,
            [OrchestrationEventMetadataKeys.CallId] = record.CallId,
            [ToolExecutionMetadataKeys.Success] = record.Success.ToString(),
            [ToolExecutionMetadataKeys.StartedAtUtc] = record.StartedAtUtc.ToString("O"),
            [ToolExecutionMetadataKeys.CompletedAtUtc] = record.CompletedAtUtc.ToString("O"),
            [ToolExecutionMetadataKeys.FailureKind] = record.FailureKind.ToString()
        };

        if (!string.IsNullOrWhiteSpace(record.CapabilityId))
        {
            metadata[OrchestrationEventMetadataKeys.CapabilityId] = record.CapabilityId;
        }

        if (!string.IsNullOrWhiteSpace(record.ApprovalId))
        {
            metadata[OrchestrationEventMetadataKeys.ApprovalId] = record.ApprovalId;
        }

        IReadOnlyDictionary<string, string> mergedMetadata = EnrichErrorMetadata(
            Merge(metadata, record.Metadata),
            record.Error ?? record.OutputPreview);

        return new AgentRunTimelineItem(
            record.RecordId,
            AgentRunTimelineItemKind.ToolExecution,
            record.CompletedAtUtc,
            record.SessionId,
            record.ThreadId,
            record.AgentId,
            record.Success ? $"Tool '{record.ToolId}' completed" : $"Tool '{record.ToolId}' failed",
            record.Success ? record.OutputPreview : record.Error ?? record.OutputPreview,
            "tool-execution",
            record.RecordId,
            mergedMetadata);
    }

    private static AgentRunTimelineItem FromModelInvocation(ModelInvocationRecord record)
    {
        Dictionary<string, string> metadata = new()
        {
            [ModelInvocationMetadataKeys.ProviderName] = record.ProviderName,
            [ModelInvocationMetadataKeys.ModelName] = record.ModelName,
            [ModelInvocationMetadataKeys.Kind] = record.Kind.ToString(),
            [ModelInvocationMetadataKeys.Attempt] = record.Attempt.ToString(),
            [ModelInvocationMetadataKeys.MaxAttempts] = record.MaxAttempts.ToString(),
            [ModelInvocationMetadataKeys.Success] = record.Success.ToString(),
            [ModelInvocationMetadataKeys.WillRetry] = record.WillRetry.ToString(),
            [ModelInvocationMetadataKeys.StartedAtUtc] = record.StartedAtUtc.ToString("O"),
            [ModelInvocationMetadataKeys.CompletedAtUtc] = record.CompletedAtUtc.ToString("O"),
            [ModelInvocationMetadataKeys.DurationMs] = record.Duration.TotalMilliseconds.ToString("F0"),
            [ModelInvocationMetadataKeys.MessageCount] = record.MessageCount.ToString(),
            [ModelInvocationMetadataKeys.ToolCount] = record.ToolCount.ToString(),
            [ModelInvocationMetadataKeys.StreamEventCount] = record.StreamEventCount.ToString()
        };

        if (record.StatusCode is not null)
        {
            metadata[ModelInvocationMetadataKeys.StatusCode] = record.StatusCode.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(record.StopReason))
        {
            metadata[ModelInvocationMetadataKeys.StopReason] = record.StopReason;
        }

        if (!string.IsNullOrWhiteSpace(record.ErrorType))
        {
            metadata[ModelInvocationMetadataKeys.ErrorType] = record.ErrorType;
        }

        string title = record.Success
            ? $"Model '{record.ModelName}' completed"
            : $"Model '{record.ModelName}' failed";

        string? details = record.Success
            ? record.StopReason
            : record.ErrorMessage ?? record.ErrorType;

        IReadOnlyDictionary<string, string> mergedMetadata = EnrichErrorMetadata(
            Merge(metadata, record.Metadata),
            details);

        return new AgentRunTimelineItem(
            record.RecordId,
            AgentRunTimelineItemKind.ModelEvent,
            record.CompletedAtUtc,
            record.SessionId,
            record.ThreadId,
            record.AgentId,
            title,
            details,
            "model-invocation",
            record.RecordId,
            mergedMetadata);
    }

    private static AgentRunTimelineItem FromCheckpoint(WorkflowCheckpoint checkpoint)
    {
        Dictionary<string, string> metadata = new()
        {
            [WorkflowCheckpointMetadataKeys.CheckpointKind] = checkpoint.Kind.ToString(),
            [WorkflowCheckpointMetadataKeys.Iteration] = checkpoint.Iteration.ToString()
        };

        if (!string.IsNullOrWhiteSpace(checkpoint.ApprovalId))
        {
            metadata[OrchestrationEventMetadataKeys.ApprovalId] = checkpoint.ApprovalId;
        }

        if (!string.IsNullOrWhiteSpace(checkpoint.LastAssistantMessageId))
        {
            metadata[WorkflowCheckpointMetadataKeys.LastAssistantMessageId] = checkpoint.LastAssistantMessageId;
        }

        return new AgentRunTimelineItem(
            checkpoint.CheckpointId,
            AgentRunTimelineItemKind.Checkpoint,
            checkpoint.CreatedAtUtc,
            checkpoint.SessionId,
            checkpoint.ThreadId,
            checkpoint.AgentId,
            $"{checkpoint.Kind} checkpoint",
            null,
            "checkpoint",
            checkpoint.CheckpointId,
            Merge(metadata, checkpoint.Metadata));
    }

    private static AgentRunTimelineItem FromControlSignal(
        AgentRunControlSignal signal,
        string? sessionId,
        string? agentId)
    {
        Dictionary<string, string> metadata = new()
        {
            [AgentRunControlMetadataKeys.ControlSignalId] = signal.SignalId,
            [AgentRunControlMetadataKeys.ControlSignalKind] = signal.Kind.ToString()
        };

        return new AgentRunTimelineItem(
            signal.SignalId,
            AgentRunTimelineItemKind.ControlSignal,
            signal.CreatedAtUtc,
            signal.SessionId ?? sessionId,
            signal.ThreadId,
            signal.AgentId ?? agentId,
            $"{signal.Kind} signal",
            signal.Reason,
            "run-control-signal",
            signal.SignalId,
            Merge(metadata, signal.Metadata));
    }

    private static AgentRunTimelineItem FromArtifact(AgentArtifact artifact)
    {
        Dictionary<string, string> metadata = new()
        {
            [AgentArtifactMetadataKeys.ArtifactKind] = artifact.Kind,
            [AgentArtifactMetadataKeys.Uri] = artifact.Uri
        };

        if (artifact.SizeBytes is not null)
        {
            metadata[AgentArtifactMetadataKeys.SizeBytes] = artifact.SizeBytes.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(artifact.SourceToolId))
        {
            metadata[AgentArtifactMetadataKeys.SourceToolId] = artifact.SourceToolId;
        }

        if (!string.IsNullOrWhiteSpace(artifact.SourceCallId))
        {
            metadata[AgentArtifactMetadataKeys.SourceCallId] = artifact.SourceCallId;
        }

        return new AgentRunTimelineItem(
            artifact.ArtifactId,
            AgentRunTimelineItemKind.Artifact,
            artifact.CreatedAtUtc,
            artifact.SessionId,
            artifact.ThreadId ?? string.Empty,
            artifact.AgentId,
            string.IsNullOrWhiteSpace(artifact.DisplayName)
                ? $"Artifact '{artifact.Kind}'"
                : $"Artifact '{artifact.DisplayName}'",
            artifact.MimeType,
            "artifact",
            artifact.ArtifactId,
            Merge(metadata, artifact.Metadata));
    }

    private static AgentRunTimelineItem FromPlan(
        AgentPlan plan,
        string? sessionId)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentPlanMetadataKeys.PlanId] = plan.PlanId,
            [AgentPlanMetadataKeys.StrategyId] =
                plan.Metadata is not null &&
                plan.Metadata.TryGetValue(AgentPlanMetadataKeys.StrategyId, out string? strategyId)
                    ? strategyId
                    : AgentReasoningStrategyIds.PlanAndExecute,
            [AgentPlanMetadataKeys.Goal] = plan.Goal ?? string.Empty,
            ["stepCount"] = plan.Steps.Count.ToString()
        };

        return new AgentRunTimelineItem(
            plan.PlanId,
            AgentRunTimelineItemKind.Plan,
            plan.CreatedAtUtc,
            sessionId,
            plan.ThreadId,
            plan.AgentId,
            "Plan created",
            plan.Goal,
            "agent-plan",
            plan.PlanId,
            Merge(metadata, plan.Metadata));
    }

    private static AgentRunTimelineItem FromPlanCheckpoint(
        PlanCheckpoint checkpoint,
        AgentPlan plan,
        string? sessionId)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentPlanMetadataKeys.PlanId] = checkpoint.PlanId,
            [AgentPlanMetadataKeys.PlanStatus] = checkpoint.Status.ToString()
        };

        if (!string.IsNullOrWhiteSpace(checkpoint.CurrentStepId))
        {
            metadata[AgentPlanMetadataKeys.PlanStepId] = checkpoint.CurrentStepId;
        }

        return new AgentRunTimelineItem(
            checkpoint.CheckpointId,
            AgentRunTimelineItemKind.PlanCheckpoint,
            checkpoint.CreatedAtUtc,
            sessionId,
            checkpoint.ThreadId,
            checkpoint.AgentId,
            $"Plan {checkpoint.Status}",
            plan.Goal,
            "agent-plan-checkpoint",
            checkpoint.CheckpointId,
            Merge(
                checkpoint.Metadata is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(checkpoint.Metadata, StringComparer.OrdinalIgnoreCase),
                metadata));
    }

    private static IReadOnlyDictionary<string, string> Merge(
        Dictionary<string, string> metadata,
        IReadOnlyDictionary<string, string>? additional)
    {
        if (additional is null)
        {
            return metadata;
        }

        foreach (KeyValuePair<string, string> item in additional)
        {
            metadata[item.Key] = item.Value;
        }

        return metadata;
    }

    private static IReadOnlyDictionary<string, string> EnrichErrorMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string? fallbackMessage)
    {
        if (!metadata.TryReadKernelError(fallbackMessage, out AgentKernelError? error) || error is null)
        {
            return metadata ?? new Dictionary<string, string>();
        }

        Dictionary<string, string> enriched = metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        enriched[AgentKernelErrorMetadataKeys.HasKernelError] = bool.TrueString;
        enriched[AgentKernelErrorMetadataKeys.KernelErrorSummary] = $"{error.Category}: {error.Message}";
        return enriched;
    }

    private static AgentRunTimelineItemKind GetEventItemKind(OrchestrationEventType eventType)
    {
        return eventType switch
        {
            OrchestrationEventType.JobQueued
                or OrchestrationEventType.JobDispatched
                or OrchestrationEventType.JobAcquired
                or OrchestrationEventType.JobStarted
                or OrchestrationEventType.JobRetryScheduled
                or OrchestrationEventType.JobCompleted
                or OrchestrationEventType.JobFailed
                or OrchestrationEventType.JobRecovered
                or OrchestrationEventType.JobControlRequested => AgentRunTimelineItemKind.JobEvent,

            OrchestrationEventType.ToolPlanned
                or OrchestrationEventType.ToolConfirmationRequired
                or OrchestrationEventType.ToolExecuted
                or OrchestrationEventType.ToolStarted
                or OrchestrationEventType.ToolCompleted
                or OrchestrationEventType.ToolFailed => AgentRunTimelineItemKind.ToolEvent,

            OrchestrationEventType.ModelRequested
                or OrchestrationEventType.ModelCompleted
                or OrchestrationEventType.ContextBuilt => AgentRunTimelineItemKind.ModelEvent,

            OrchestrationEventType.ApprovalResolved => AgentRunTimelineItemKind.ApprovalEvent,

            OrchestrationEventType.Started
                or OrchestrationEventType.Resumed
                or OrchestrationEventType.Completed
                or OrchestrationEventType.Failed
                or OrchestrationEventType.Suspended
                or OrchestrationEventType.Cancelled
                or OrchestrationEventType.CheckpointSaved => AgentRunTimelineItemKind.RunEvent,

            _ => AgentRunTimelineItemKind.OrchestrationEvent
        };
    }

    private async Task<AgentPlan?> GetLatestPlanAsync(
        string threadId,
        string? sessionId,
        string? agentId,
        WorkflowCheckpoint? checkpoint,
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
                SessionId: sessionId,
                ThreadId: threadId,
                AgentId: agentId,
                Take: 1),
            cancellationToken);
        return plans.FirstOrDefault();
    }

    private static string GetEventSourceType(AgentRunTimelineItemKind kind)
    {
        return kind switch
        {
            AgentRunTimelineItemKind.JobEvent => "job-event",
            AgentRunTimelineItemKind.ToolEvent => "tool-event",
            AgentRunTimelineItemKind.ModelEvent => "model-event",
            AgentRunTimelineItemKind.ApprovalEvent => "approval-event",
            AgentRunTimelineItemKind.RunEvent => "run-event",
            _ => "orchestration-event"
        };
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

        if (@event.Metadata is not null &&
            @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.ApprovalId, out string? approvalId) &&
            !string.IsNullOrWhiteSpace(approvalId))
        {
            return approvalId;
        }

        return @event.EventType.ToString();
    }

    private static string? Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private static int NormalizeTake(int take)
    {
        return take <= 0 ? 0 : Math.Min(take, 1000);
    }

    private static bool IsAfterCursor(
        AgentRunTimelineItem item,
        AgentRunTimelineRequest request)
    {
        if (request.AfterUtc is null)
        {
            return true;
        }

        int timeComparison = item.OccurredAtUtc.CompareTo(request.AfterUtc.Value);
        if (request.Ascending)
        {
            return timeComparison > 0 ||
                   (timeComparison == 0 && IsItemIdAfter(item.ItemId, request.AfterItemId));
        }

        return timeComparison < 0 ||
               (timeComparison == 0 && IsItemIdAfter(item.ItemId, request.AfterItemId));
    }

    private static bool IsItemIdAfter(string itemId, string? afterItemId)
    {
        return string.IsNullOrWhiteSpace(afterItemId) ||
               string.Compare(itemId, afterItemId, StringComparison.Ordinal) > 0;
    }
}
