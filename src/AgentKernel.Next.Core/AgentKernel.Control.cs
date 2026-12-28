using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    public Task<ApprovalRequest?> GetApprovalAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        return ApprovalStore.GetAsync(approvalId, cancellationToken);
    }

    public async Task<ApprovalResumePreflightResult> PreflightResumeApprovalAsync(
        ApprovalResumePreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(request.Request);
        cancellationToken.ThrowIfCancellationRequested();

        List<ApprovalResumePreflightIssue> issues = new();
        ApprovalRequest? approval = null;
        ApprovalResolution? resolution = null;
        ApprovalContinuation? continuation = null;
        ConversationThread? thread = null;
        ApprovalResumeRequest resumeRequest = request.Request;

        if (string.IsNullOrWhiteSpace(resumeRequest.ApprovalId))
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.ApprovalIdRequired,
                "Approval id is required."));
        }
        else
        {
            approval = await ApprovalStore.GetAsync(resumeRequest.ApprovalId, cancellationToken);
            resolution = await ApprovalStore.GetResolutionAsync(resumeRequest.ApprovalId, cancellationToken);
            continuation = await ApprovalStore.GetContinuationAsync(resumeRequest.ApprovalId, cancellationToken);
        }

        if (approval is null)
        {
            if (!string.IsNullOrWhiteSpace(resumeRequest.ApprovalId))
            {
                issues.Add(new ApprovalResumePreflightIssue(
                    ApprovalResumePreflightIssueCodes.ApprovalNotFound,
                    $"Approval '{resumeRequest.ApprovalId}' was not found."));
            }
        }
        else
        {
            AddApprovalResumeIdentityIssues(request.Agent, resumeRequest, approval, issues);
            thread = await ThreadStateStore.GetAsync(resumeRequest.ThreadId, cancellationToken);
            if (thread is null)
            {
                issues.Add(new ApprovalResumePreflightIssue(
                    ApprovalResumePreflightIssueCodes.ThreadNotFound,
                    $"Thread '{resumeRequest.ThreadId}' was not found."));
            }
        }

        if (resolution is not null && resolution.Decision != resumeRequest.Decision)
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.DecisionConflict,
                $"Approval '{resumeRequest.ApprovalId}' has authoritative decision " +
                $"'{resolution.Decision}', which conflicts with '{resumeRequest.Decision}'."));
        }
        else if (resolution is not null && resumeRequest.Decision != ApprovalDecisionKind.Approved)
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.AlreadyResolved,
                $"Approval '{resumeRequest.ApprovalId}' was already resolved as '{resolution.Decision}'."));
        }
        else if (resolution is not null && !UsesDecisionClaimProtocol(resolution))
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.DecisionConflict,
                $"Approval '{resumeRequest.ApprovalId}' predates the continuation-claim protocol; " +
                "its continuation state is unknown."));
        }
        else if (continuation?.State == ApprovalContinuationState.Claimed)
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.ContinuationAlreadyClaimed,
                $"Approval '{resumeRequest.ApprovalId}' continuation is already claimed; " +
                "completion is not proven."));
        }
        else if (continuation?.State == ApprovalContinuationState.Applied)
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.ContinuationAlreadyApplied,
                $"Approval '{resumeRequest.ApprovalId}' continuation was already applied."));
        }

        return new ApprovalResumePreflightResult(
            request.Agent,
            resumeRequest,
            approval,
            resolution,
            thread,
            issues,
            request.Metadata,
            continuation);
    }

    public Task<ApprovalResumePreflightResult> PreflightResumeApprovalAsync(
        AgentHostApprovalResumePreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(request.Input);

        return PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(
                request.Agent,
                HostAdapter.ToApprovalResumeRequest(request.Input),
                request.Metadata),
            cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRequest>> QueryApprovalsAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default)
    {
        return ApprovalStore.QueryAsync(query, cancellationToken);
    }

    public Task<ApprovalResolution?> GetApprovalResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        return ApprovalStore.GetResolutionAsync(approvalId, cancellationToken);
    }

    public Task<ApprovalContinuation?> GetApprovalContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        return ApprovalStore.GetContinuationAsync(approvalId, cancellationToken);
    }

    public async Task<RunControlPreflightResult> PreflightRunControlAsync(
        RunControlPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        List<RunControlPreflightIssue> issues = new();
        if (string.IsNullOrWhiteSpace(request.ThreadId))
        {
            issues.Add(new RunControlPreflightIssue(
                RunControlPreflightIssueCodes.ThreadIdRequired,
                "Thread id is required before sending a run-control signal."));

            return new RunControlPreflightResult(request, null, issues, request.Metadata);
        }

        ConversationThread? thread = await ThreadStateStore.GetAsync(request.ThreadId, cancellationToken);
        if (thread is null)
        {
            issues.Add(new RunControlPreflightIssue(
                RunControlPreflightIssueCodes.ThreadNotFound,
                "Thread was not found."));
        }
        else
        {
            AddRunControlIdentityIssues(request, thread, issues);
            if (IsTerminalThreadStatus(thread.Status))
            {
                issues.Add(new RunControlPreflightIssue(
                    RunControlPreflightIssueCodes.ThreadAlreadyTerminal,
                    "Thread is already in a terminal state.",
                    thread.Status.ToString()));
            }
        }

        if (request.Kind == AgentRunControlSignalKind.None)
        {
            issues.Add(new RunControlPreflightIssue(
                RunControlPreflightIssueCodes.NoControlRequested,
                "Run-control signal kind is not specified."));
        }

        return new RunControlPreflightResult(request, thread, issues, request.Metadata);
    }

    public Task SignalRunControlAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default)
    {
        return RunControlStore.SignalAsync(signal, cancellationToken);
    }

    public Task<AgentRunControlSignal> RequestRunCancelAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return RequestRunControlAsync(
            threadId,
            AgentRunControlSignalKind.Cancel,
            sessionId,
            agentId,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<RunControlRequestResult> TryRequestRunCancelAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return TryRequestRunControlAsync(
            threadId,
            AgentRunControlSignalKind.Cancel,
            sessionId,
            agentId,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<AgentRunControlSignal> RequestRunSuspendAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return RequestRunControlAsync(
            threadId,
            AgentRunControlSignalKind.Suspend,
            sessionId,
            agentId,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<RunControlRequestResult> TryRequestRunSuspendAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return TryRequestRunControlAsync(
            threadId,
            AgentRunControlSignalKind.Suspend,
            sessionId,
            agentId,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<AgentRunControlSignal?> GetLatestRunControlSignalAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return RunControlStore.GetLatestAsync(threadId, cancellationToken);
    }

    public Task ClearRunControlSignalAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default)
    {
        return RunControlStore.ClearAsync(threadId, signalId, cancellationToken);
    }

    private static void AddApprovalResumeIdentityIssues(
        AgentProfile agent,
        ApprovalResumeRequest request,
        ApprovalRequest approval,
        ICollection<ApprovalResumePreflightIssue> issues)
    {
        if (!approval.Session.SessionId.Equals(request.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.SessionMismatch,
                "Approval does not belong to the requested session."));
        }

        if (!approval.Thread.ThreadId.Equals(request.ThreadId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.ThreadMismatch,
                "Approval does not belong to the requested thread."));
        }

        if (!approval.Thread.AgentId.Equals(agent.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ApprovalResumePreflightIssue(
                ApprovalResumePreflightIssueCodes.AgentMismatch,
                "Approval does not belong to the current agent."));
        }
    }

    private static bool UsesDecisionClaimProtocol(ApprovalResolution resolution) =>
        resolution.Metadata is not null &&
        resolution.Metadata.TryGetValue(ApprovalMetadataKeys.ContinuationProtocol, out string? protocol) &&
        string.Equals(protocol, ApprovalContinuationProtocols.DecisionClaimV1, StringComparison.Ordinal);

    private static void AddRunControlIdentityIssues(
        RunControlPreflightRequest request,
        ConversationThread thread,
        ICollection<RunControlPreflightIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(request.SessionId) &&
            !thread.SessionId.Equals(request.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new RunControlPreflightIssue(
                RunControlPreflightIssueCodes.SessionMismatch,
                "Thread does not belong to the requested session."));
        }

        if (!string.IsNullOrWhiteSpace(request.AgentId) &&
            !thread.AgentId.Equals(request.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new RunControlPreflightIssue(
                RunControlPreflightIssueCodes.AgentMismatch,
                "Thread does not belong to the requested agent."));
        }
    }

    private static bool IsTerminalThreadStatus(ConversationThreadStatus status)
    {
        return status is ConversationThreadStatus.Completed
            or ConversationThreadStatus.Failed
            or ConversationThreadStatus.Cancelled;
    }

    private static bool IsTerminalJobStatus(AgentRunJobStatus status)
    {
        return status is AgentRunJobStatus.Completed
            or AgentRunJobStatus.Failed
            or AgentRunJobStatus.Cancelled
            or AgentRunJobStatus.Suspended;
    }

    private static IEnumerable<AgentKernelErrorOccurrence> ToErrorOccurrence(
        OrchestrationEvent @event)
    {
        if (!@event.Metadata.TryReadKernelError(@event.Message, out AgentKernelError? error) || error is null)
        {
            yield break;
        }

        yield return new AgentKernelErrorOccurrence(
            error,
            @event.CreatedAtUtc,
            "orchestration-event",
            GetEventErrorSourceId(@event),
            @event.SessionId,
            ReadMetadata(@event.Metadata, OrchestrationEventMetadataKeys.ThreadId),
            ReadMetadata(@event.Metadata, OrchestrationEventMetadataKeys.AgentId));
    }

    private static IEnumerable<AgentKernelErrorOccurrence> ToErrorOccurrence(
        ToolExecutionRecord record)
    {
        if (!record.Metadata.TryReadKernelError(record.Error ?? record.OutputPreview, out AgentKernelError? error) || error is null)
        {
            yield break;
        }

        yield return new AgentKernelErrorOccurrence(
            error,
            record.CompletedAtUtc,
            "tool-execution",
            record.RecordId,
            record.SessionId,
            record.ThreadId,
            record.AgentId);
    }

    private static IEnumerable<AgentKernelErrorOccurrence> ToErrorOccurrence(
        ModelInvocationRecord record)
    {
        if (!record.Metadata.TryReadKernelError(record.ErrorMessage, out AgentKernelError? error) || error is null)
        {
            yield break;
        }

        yield return new AgentKernelErrorOccurrence(
            error,
            record.CompletedAtUtc,
            "model-invocation",
            record.RecordId,
            record.SessionId,
            record.ThreadId,
            record.AgentId);
    }

    private static bool MatchesErrorQuery(
        AgentKernelErrorOccurrence occurrence,
        AgentKernelErrorQuery query)
    {
        return (string.IsNullOrWhiteSpace(query.SessionId) ||
                string.Equals(occurrence.SessionId, query.SessionId, StringComparison.OrdinalIgnoreCase)) &&
               (string.IsNullOrWhiteSpace(query.ThreadId) ||
                string.Equals(occurrence.ThreadId, query.ThreadId, StringComparison.OrdinalIgnoreCase)) &&
               (string.IsNullOrWhiteSpace(query.AgentId) ||
                string.Equals(occurrence.AgentId, query.AgentId, StringComparison.OrdinalIgnoreCase)) &&
               (query.Category is null || occurrence.Error.Category == query.Category) &&
               (string.IsNullOrWhiteSpace(query.Code) ||
                string.Equals(occurrence.Error.Code, query.Code, StringComparison.OrdinalIgnoreCase)) &&
               (string.IsNullOrWhiteSpace(query.SourceType) ||
                string.Equals(occurrence.SourceType, query.SourceType, StringComparison.OrdinalIgnoreCase)) &&
               (query.FromUtc is null || occurrence.OccurredAtUtc >= query.FromUtc.Value) &&
               (query.ToUtc is null || occurrence.OccurredAtUtc <= query.ToUtc.Value);
    }

    private static int NormalizeErrorTake(int take)
    {
        return take <= 0 ? 0 : Math.Min(take, 1000);
    }

    private Task RecordMemoryAccessAsync(
        MemoryAccessPolicyRequest request,
        MemoryAccessPolicyDecision decision,
        int documentCount,
        int resultCount,
        CancellationToken cancellationToken)
    {
        return MemoryAccessRecorder.RecordAsync(
            new MemoryAccessRecord(
                Guid.NewGuid().ToString("N"),
                request.AccessKind,
                request.Collection,
                decision.IsAllowed,
                DateTimeOffset.UtcNow,
                request.Agent?.AgentId,
                request.SessionId,
                request.ThreadId,
                DefaultMemoryAccessPolicy.ResolveCapabilityId(request),
                request.RequiredPermission,
                documentCount,
                resultCount,
                decision.Reason,
                PolicyMetadataBuilder.Merge(request.Metadata, decision.Metadata, decision.Code)),
            cancellationToken);
    }

    private static IReadOnlyDictionary<string, string> CreateMemoryDocumentDeleteMetadata(
        MemoryDocumentDeleteRequest request)
    {
        Dictionary<string, string> metadata = request.Metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(request.Metadata, StringComparer.OrdinalIgnoreCase);
        metadata[MemoryDocumentMetadataKeys.DocumentId] = request.DocumentId;
        return metadata;
    }

    private static string GetEventErrorSourceId(OrchestrationEvent @event)
    {
        return ReadMetadata(@event.Metadata, AgentRunJobMetadataKeys.JobId)
               ?? ReadMetadata(@event.Metadata, OrchestrationEventMetadataKeys.ToolId)
               ?? ReadMetadata(@event.Metadata, OrchestrationEventMetadataKeys.ApprovalId)
               ?? @event.EventType.ToString();
    }

    private static string? ReadMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string key)
    {
        return metadata is not null &&
               metadata.TryGetValue(key, out string? value) &&
               !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

}
