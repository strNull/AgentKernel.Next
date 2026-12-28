using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

internal enum AuthoritativeToolCallDisposition
{
    RejectedBeforeExecution = 0,
    CancelledBeforeExecution = 1
}

internal enum ToolCallProtocolCompletionSource
{
    ApprovalDecision = 0
}

internal enum ProviderMessageOrigin
{
    RawConversation = 0,
    AuthorityDerivedToolCompletion = 1,
    ApprovalDisposition = 2
}

internal enum ProviderMessageVisibility
{
    ModelContext = 0,
    ConversationOnly = 1
}

internal sealed record ApprovalDispositionMessageProvenance(
    string AssistantMessageId,
    IReadOnlyList<string> BatchCallIds,
    string ApprovalId,
    ApprovalDecisionKind Decision)
{
    public string CreateMessageId()
    {
        string identity = string.Join(
            "\n",
            "tool-call-batch-approval-disposition-v1",
            AssistantMessageId,
            string.Join("\n", BatchCallIds),
            ApprovalId,
            Decision);
        return $"approval-disposition-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()}";
    }

    public bool MatchesConversationMessage(
        MultimodalMessage message,
        DateTimeOffset resolvedAtUtc,
        string agentId) =>
        string.Equals(message.MessageId, CreateMessageId(), StringComparison.Ordinal) &&
        message.Role == MessageRole.Assistant &&
        message.CreatedAtUtc == resolvedAtUtc &&
        string.Equals(message.Name, agentId, StringComparison.Ordinal) &&
        string.IsNullOrEmpty(message.ToolCallId) &&
        (message.ToolCalls?.Count ?? 0) == 0 &&
        message.Parts.Count == 1 &&
        message.Parts[0] is TextMessagePart;
}

internal static class ApprovalDispositionConversationMessage
{
    public static MultimodalMessage Create(
        ApprovalDispositionMessageProvenance provenance,
        DateTimeOffset resolvedAtUtc,
        string agentId)
    {
        string text = provenance.Decision switch
        {
            ApprovalDecisionKind.Cancelled =>
                "The pending tool call was cancelled and was not executed.",
            ApprovalDecisionKind.Rejected =>
                "The pending tool call was not approved and was not executed.",
            _ => throw new InvalidOperationException(
                "Only rejected or cancelled approvals have a conversation-only disposition.")
        };

        return new MultimodalMessage(
            provenance.CreateMessageId(),
            MessageRole.Assistant,
            new MessagePart[] { new TextMessagePart(text) },
            resolvedAtUtc,
            agentId);
    }
}

internal sealed record ProviderMessageProjectionDiagnostic(
    int SourceMessageIndex,
    int? ProviderMessageIndex,
    MessageRole Role,
    string? CallIdHash,
    string? ToolIdHash,
    ProviderMessageOrigin Origin,
    ProviderMessageVisibility Visibility,
    string IdentityHash);

internal sealed record ProviderHistoryProjection(
    IReadOnlyList<MultimodalMessage> Messages,
    IReadOnlyList<ProviderMessageProjectionDiagnostic> Diagnostics);

internal static class ToolCallProtocolCompletionIssueCodes
{
    public const string AuthorityUnavailable = "model.protocolCompletion.authorityUnavailable";
    public const string AuthorityInconsistent = "model.protocolCompletion.authorityInconsistent";
}

internal sealed record AuthoritativeToolCallProtocolCompletion(
    string AssistantMessageId,
    string CallId,
    string ToolId,
    string ApprovalId,
    AuthoritativeToolCallDisposition Disposition,
    ToolCallProtocolCompletionSource Source,
    string ResolutionCode,
    DateTimeOffset ResolvedAtUtc)
{
    public MultimodalMessage ToProviderMessage()
    {
        string content = Disposition switch
        {
            AuthoritativeToolCallDisposition.RejectedBeforeExecution =>
                "The user rejected this tool call before execution. No tool was run.",
            AuthoritativeToolCallDisposition.CancelledBeforeExecution =>
                "The user cancelled this tool call before execution. No tool was run.",
            _ => throw new InvalidOperationException("Unsupported authoritative tool-call disposition.")
        };

        string identity = string.Join(
            "\n",
            "authority-derived-tool-call-completion-v1",
            AssistantMessageId,
            CallId,
            ToolId,
            ApprovalId,
            Disposition,
            Source,
            ResolutionCode);
        string messageId = $"authority-tool-completion-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()}";

        return new MultimodalMessage(
            messageId,
            MessageRole.Tool,
            new MessagePart[] { new TextMessagePart(content) },
            ResolvedAtUtc,
            ToolId,
            CallId);
    }
}

internal sealed class ToolCallProtocolCompletionException : InvalidOperationException
{
    public ToolCallProtocolCompletionException(string code, string message, Exception? innerException = null)
        : base($"{code}: {message}", innerException)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// Produces a provider-only protocol view from durable approval authority. It never mutates raw
/// conversation history and never creates Tool execution state.
/// </summary>
internal sealed class AuthorityDerivedToolCallProtocolCompletionComposer
{
    private const int ApprovalQueryLimit = 1000;

    private sealed record ProviderMessageProjectionCandidate(
        int SourceMessageIndex,
        MultimodalMessage Message,
        ProviderMessageOrigin Origin,
        ProviderMessageVisibility Visibility);

    private sealed record ApprovalDispositionProjectionWitness(
        ApprovalDispositionMessageProvenance Provenance,
        DateTimeOffset ResolvedAtUtc,
        string AgentId)
    {
        public bool Matches(MultimodalMessage message) =>
            Provenance.MatchesConversationMessage(message, ResolvedAtUtc, AgentId);
    }

    private readonly IApprovalStore _approvalStore;
    private readonly IToolExecutionStateStore _toolExecutionStateStore;
    private readonly ILogger<AuthorityDerivedToolCallProtocolCompletionComposer> _logger;

    public AuthorityDerivedToolCallProtocolCompletionComposer(
        IApprovalStore approvalStore,
        IToolExecutionStateStore toolExecutionStateStore,
        ILogger<AuthorityDerivedToolCallProtocolCompletionComposer>? logger = null)
    {
        _approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        _toolExecutionStateStore = toolExecutionStateStore
            ?? throw new ArgumentNullException(nameof(toolExecutionStateStore));
        _logger = logger ?? NullLogger<AuthorityDerivedToolCallProtocolCompletionComposer>.Instance;
    }

    public async Task<ProviderHistoryProjection> ComposeAsync(
        MemoryContextRequest request,
        IReadOnlyList<MultimodalMessage> rawHistory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(rawHistory);

        IReadOnlyList<IncompleteToolCallGroup> groups = FindIncompleteGroups(rawHistory);
        if (groups.Count == 0)
        {
            return new ProviderHistoryProjection(
                rawHistory,
                Array.Empty<ProviderMessageProjectionDiagnostic>());
        }

        IReadOnlyList<ApprovalRequest> approvals;
        try
        {
            approvals = await _approvalStore.QueryAsync(
                new ApprovalQuery(
                    request.Session.SessionId,
                    request.Thread.ThreadId,
                    request.Agent.AgentId,
                    SubjectKind: ApprovalSubjectKind.ToolCall,
                    Take: ApprovalQueryLimit),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw Unavailable("Approval authority could not be read.", exception);
        }

        if (approvals.Count >= ApprovalQueryLimit)
        {
            throw Inconsistent(
                "Approval authority query reached its bounded limit, so uniqueness cannot be proven.");
        }

        Dictionary<(string AssistantMessageId, string CallId), List<ApprovalRequest>> approvalIndex = new();
        foreach (ApprovalRequest approval in approvals)
        {
            string? assistantMessageId = approval.Checkpoint.LastAssistantMessageId;
            string? callId = approval.ToolCall?.CallId;
            if (string.IsNullOrWhiteSpace(assistantMessageId) || string.IsNullOrWhiteSpace(callId))
            {
                continue;
            }

            (string AssistantMessageId, string CallId) key = (assistantMessageId, callId);
            if (!approvalIndex.TryGetValue(key, out List<ApprovalRequest>? matching))
            {
                matching = new List<ApprovalRequest>();
                approvalIndex.Add(key, matching);
            }

            matching.Add(approval);
        }

        Dictionary<int, List<ProviderMessageProjectionCandidate>> insertions = new();
        Dictionary<string, ApprovalDispositionProjectionWitness> conversationOnlyMessages =
            new(StringComparer.Ordinal);
        foreach (IncompleteToolCallGroup group in groups)
        {
            List<(int InsertionIndex, AuthoritativeToolCallProtocolCompletion Completion)> groupCompletions =
                new(group.MissingCalls.Count);
            bool groupHasCompleteAuthority = true;
            foreach (MissingToolCall missing in group.MissingCalls)
            {
                ToolCall call = missing.Call;
                if (!approvalIndex.TryGetValue(
                        (group.Assistant.MessageId, call.CallId),
                        out List<ApprovalRequest>? matching))
                {
                    groupHasCompleteAuthority = false;
                    break;
                }

                if (matching.Count != 1)
                {
                    throw Inconsistent("Multiple approval authorities match one declared tool call.");
                }

                AuthoritativeToolCallProtocolCompletion? completion = await ResolveCompletionAsync(
                    request,
                    group.Assistant,
                    call,
                    matching[0],
                    cancellationToken);
                if (completion is null)
                {
                    groupHasCompleteAuthority = false;
                    break;
                }

                groupCompletions.Add((missing.InsertionIndex, completion));
            }

            // Complete a protocol group atomically. An unresolved sibling remains visible to the
            // unchanged strict validator instead of being invented or hidden.
            if (!groupHasCompleteAuthority)
            {
                return new ProviderHistoryProjection(
                    rawHistory,
                    Array.Empty<ProviderMessageProjectionDiagnostic>());
            }

            foreach ((int insertionIndex, AuthoritativeToolCallProtocolCompletion completion) in groupCompletions)
            {
                if (!insertions.TryGetValue(
                        insertionIndex,
                        out List<ProviderMessageProjectionCandidate>? messages))
                {
                    messages = new List<ProviderMessageProjectionCandidate>();
                    insertions.Add(insertionIndex, messages);
                }

                messages.Add(new ProviderMessageProjectionCandidate(
                    insertionIndex,
                    completion.ToProviderMessage(),
                    ProviderMessageOrigin.AuthorityDerivedToolCompletion,
                    ProviderMessageVisibility.ModelContext));

                ApprovalDecisionKind decision = completion.Disposition switch
                {
                    AuthoritativeToolCallDisposition.RejectedBeforeExecution =>
                        ApprovalDecisionKind.Rejected,
                    AuthoritativeToolCallDisposition.CancelledBeforeExecution =>
                        ApprovalDecisionKind.Cancelled,
                    _ => throw new UnreachableException()
                };
                ApprovalDispositionMessageProvenance provenance = new(
                    group.Assistant.MessageId,
                    group.Assistant.ToolCalls!.Select(call => call.CallId).ToArray(),
                    completion.ApprovalId,
                    decision);
                if (!conversationOnlyMessages.TryAdd(
                        provenance.CreateMessageId(),
                        new ApprovalDispositionProjectionWitness(
                            provenance,
                            completion.ResolvedAtUtc,
                            request.Agent.AgentId)))
                {
                    throw Inconsistent("Multiple approval dispositions have the same authoritative identity.");
                }
            }
        }

        List<ProviderMessageProjectionCandidate> candidates =
            new(rawHistory.Count + insertions.Values.Sum(x => x.Count));
        HashSet<string> matchedConversationOnlyMessages = new(StringComparer.Ordinal);
        for (int index = 0; index <= rawHistory.Count; index++)
        {
            if (insertions.TryGetValue(
                    index,
                    out List<ProviderMessageProjectionCandidate>? completions))
            {
                candidates.AddRange(completions);
            }

            if (index < rawHistory.Count)
            {
                MultimodalMessage message = rawHistory[index];
                bool conversationOnly =
                    conversationOnlyMessages.TryGetValue(
                        message.MessageId,
                        out ApprovalDispositionProjectionWitness? witness) &&
                    witness.Matches(message);
                if (conversationOnly && !matchedConversationOnlyMessages.Add(message.MessageId))
                {
                    throw Inconsistent("Multiple raw approval disposition messages match one authoritative identity.");
                }
                candidates.Add(new ProviderMessageProjectionCandidate(
                    index,
                    message,
                    conversationOnly
                        ? ProviderMessageOrigin.ApprovalDisposition
                        : ProviderMessageOrigin.RawConversation,
                    conversationOnly
                        ? ProviderMessageVisibility.ConversationOnly
                        : ProviderMessageVisibility.ModelContext));
            }
        }

        _logger.LogInformation(
            "Derived provider-only ToolCall protocol projection. CompletionCount={CompletionCount}, ConversationOnlyCount={ConversationOnlyCount}",
            insertions.Values.Sum(messages => messages.Count),
            candidates.Count(candidate =>
                candidate.Visibility == ProviderMessageVisibility.ConversationOnly));
        return CreateProjection(candidates);
    }

    private ProviderHistoryProjection CreateProjection(
        IReadOnlyList<ProviderMessageProjectionCandidate> candidates)
    {
        List<MultimodalMessage> messages = new(candidates.Count);
        List<ProviderMessageProjectionDiagnostic> diagnostics = new(candidates.Count);
        foreach (ProviderMessageProjectionCandidate candidate in candidates)
        {
            int? providerIndex = null;
            if (candidate.Visibility == ProviderMessageVisibility.ModelContext)
            {
                providerIndex = messages.Count;
                messages.Add(candidate.Message);
            }

            IEnumerable<string?>? callIds = candidate.Message.ToolCallId is not null
                ? new string?[] { candidate.Message.ToolCallId }
                : candidate.Message.ToolCalls?.Select(call => (string?)call.CallId);
            IEnumerable<string?>? toolIds = candidate.Message.Role == MessageRole.Tool
                ? new string?[] { candidate.Message.Name }
                : candidate.Message.ToolCalls?.Select(call => (string?)call.ToolId);
            string? callIdHash = Fingerprint(callIds);
            string? toolIdHash = Fingerprint(toolIds);
            ProviderMessageProjectionDiagnostic diagnostic = new(
                candidate.SourceMessageIndex,
                providerIndex,
                candidate.Message.Role,
                callIdHash,
                toolIdHash,
                candidate.Origin,
                candidate.Visibility,
                Fingerprint(new[] { candidate.Message.MessageId })!);
            diagnostics.Add(diagnostic);

            _logger.LogDebug(
                "Provider message visibility evaluated. SourceMessageIndex={SourceMessageIndex}, ProviderMessageIndex={ProviderMessageIndex}, Role={Role}, CallIdHash={CallIdHash}, ToolIdHash={ToolIdHash}, Origin={Origin}, Visibility={Visibility}, IdentityHash={IdentityHash}",
                diagnostic.SourceMessageIndex,
                diagnostic.ProviderMessageIndex,
                diagnostic.Role,
                diagnostic.CallIdHash,
                diagnostic.ToolIdHash,
                diagnostic.Origin,
                diagnostic.Visibility,
                diagnostic.IdentityHash);
        }

        return new ProviderHistoryProjection(messages, diagnostics);
    }

    private static string? Fingerprint(IEnumerable<string?>? values)
    {
        string[] material = values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray() ?? Array.Empty<string>();
        if (material.Length == 0)
        {
            return null;
        }

        StringBuilder identity = new();
        foreach (string value in material)
        {
            identity.Append(value.Length).Append(':').Append(value).Append('|');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    internal async Task<AuthoritativeToolCallProtocolCompletion?> ResolveCompletionAsync(
        MemoryContextRequest request,
        MultimodalMessage assistant,
        ToolCall call,
        ApprovalRequest approval,
        CancellationToken cancellationToken)
    {
        ValidateApprovalIdentity(request, assistant, call, approval);

        ApprovalResolution? resolution;
        ApprovalContinuation? continuation;
        IReadOnlyList<ToolExecutionState> executionsByCall;
        IReadOnlyList<ToolExecutionState> executionsByApproval;
        try
        {
            resolution = await _approvalStore.GetResolutionAsync(approval.ApprovalId, cancellationToken);
            continuation = await _approvalStore.GetContinuationAsync(approval.ApprovalId, cancellationToken);
            executionsByCall = await _toolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(
                    request.Session.SessionId,
                    request.Thread.ThreadId,
                    request.Agent.AgentId,
                    CallId: call.CallId,
                    Take: 2),
                cancellationToken);
            executionsByApproval = await _toolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(
                    ApprovalId: approval.ApprovalId,
                    Take: 2),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw Unavailable("Approval completion authority could not be read.", exception);
        }

        if (resolution is null || resolution.Decision == ApprovalDecisionKind.Approved)
        {
            return null;
        }

        if (resolution.Decision is not (ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled))
        {
            throw Inconsistent("Approval resolution has an unsupported decision.");
        }

        if (continuation is not null)
        {
            throw Inconsistent("A rejected or cancelled approval has continuation authority.");
        }

        if (executionsByCall.Count != 0 || executionsByApproval.Count != 0)
        {
            throw Inconsistent("A rejected or cancelled tool call has Tool execution state.");
        }

        ValidateResolutionIdentity(request, call, approval, resolution);

        AuthoritativeToolCallDisposition disposition = resolution.Decision switch
        {
            ApprovalDecisionKind.Rejected => AuthoritativeToolCallDisposition.RejectedBeforeExecution,
            ApprovalDecisionKind.Cancelled => AuthoritativeToolCallDisposition.CancelledBeforeExecution,
            _ => throw new UnreachableException()
        };

        return new AuthoritativeToolCallProtocolCompletion(
            assistant.MessageId,
            call.CallId,
            call.ToolId,
            approval.ApprovalId,
            disposition,
            ToolCallProtocolCompletionSource.ApprovalDecision,
            ApprovalResolutionCodes.FromDecision(resolution.Decision),
            resolution.ResolvedAtUtc);
    }

    private static IReadOnlyList<IncompleteToolCallGroup> FindIncompleteGroups(
        IReadOnlyList<MultimodalMessage> rawHistory)
    {
        List<IncompleteToolCallGroup> groups = new();
        HashSet<string> observedCallIds = new(StringComparer.Ordinal);
        for (int index = 0; index < rawHistory.Count;)
        {
            MultimodalMessage? message = rawHistory[index];
            if (message is null)
            {
                return Array.Empty<IncompleteToolCallGroup>();
            }

            IReadOnlyList<ToolCall> calls = message.ToolCalls ?? Array.Empty<ToolCall>();
            if (message.Role != MessageRole.Assistant || calls.Count == 0)
            {
                index++;
                continue;
            }

            if (calls.Any(call => string.IsNullOrWhiteSpace(call.CallId) || !observedCallIds.Add(call.CallId)) ||
                calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Count)
            {
                return Array.Empty<IncompleteToolCallGroup>();
            }

            int nextIndex = index + 1;
            int lastObservedOrdinal = -1;
            List<MissingToolCall> missingCalls = new();
            while (nextIndex < rawHistory.Count && rawHistory[nextIndex].Role == MessageRole.Tool)
            {
                MultimodalMessage next = rawHistory[nextIndex];
                int[] matchingOrdinals = calls
                    .Select((call, ordinal) => (call, ordinal))
                    .Where(item => string.Equals(
                        item.call.CallId,
                        next.ToolCallId,
                        StringComparison.Ordinal))
                    .Select(item => item.ordinal)
                    .ToArray();
                if (matchingOrdinals.Length != 1 || matchingOrdinals[0] <= lastObservedOrdinal)
                {
                    return Array.Empty<IncompleteToolCallGroup>();
                }

                int observedOrdinal = matchingOrdinals[0];
                for (int ordinal = lastObservedOrdinal + 1; ordinal < observedOrdinal; ordinal++)
                {
                    missingCalls.Add(new MissingToolCall(calls[ordinal], nextIndex));
                }

                lastObservedOrdinal = observedOrdinal;
                nextIndex++;
            }

            for (int ordinal = lastObservedOrdinal + 1; ordinal < calls.Count; ordinal++)
            {
                missingCalls.Add(new MissingToolCall(calls[ordinal], nextIndex));
            }

            if (missingCalls.Count != 0)
            {
                groups.Add(new IncompleteToolCallGroup(message, missingCalls));
            }

            index = nextIndex;
        }

        return groups;
    }

    internal static void ValidateApprovalIdentity(
        MemoryContextRequest request,
        MultimodalMessage assistant,
        ToolCall call,
        ApprovalRequest approval)
    {
        if (approval.SubjectKind != ApprovalSubjectKind.ToolCall ||
            approval.ToolCall is null ||
            approval.ToolDefinition is null ||
            !string.Equals(approval.Session.SessionId, request.Session.SessionId, StringComparison.Ordinal) ||
            !string.Equals(approval.Session.AgentId, request.Agent.AgentId, StringComparison.Ordinal) ||
            !string.Equals(approval.Thread.ThreadId, request.Thread.ThreadId, StringComparison.Ordinal) ||
            !string.Equals(approval.Thread.SessionId, request.Session.SessionId, StringComparison.Ordinal) ||
            !string.Equals(approval.Thread.AgentId, request.Agent.AgentId, StringComparison.Ordinal) ||
            !string.Equals(approval.Checkpoint.SessionId, request.Session.SessionId, StringComparison.Ordinal) ||
            !string.Equals(approval.Checkpoint.ThreadId, request.Thread.ThreadId, StringComparison.Ordinal) ||
            !string.Equals(approval.Checkpoint.AgentId, request.Agent.AgentId, StringComparison.Ordinal) ||
            !string.Equals(approval.Checkpoint.ApprovalId, approval.ApprovalId, StringComparison.Ordinal) ||
            !string.Equals(approval.Checkpoint.LastAssistantMessageId, assistant.MessageId, StringComparison.Ordinal) ||
            !string.Equals(approval.ToolDefinition.ToolId, call.ToolId, StringComparison.Ordinal) ||
            !SameToolCall(approval.ToolCall, call))
        {
            throw Inconsistent("Approval authority does not exactly match the declared tool call identity.");
        }

        ValidateMetadata(approval.Metadata, request, call, approval);
        ValidateMetadata(approval.Checkpoint.Metadata, request, call, approval);

        string approvalRunId = ReadRequiredMetadata(approval.Metadata, OrchestrationEventMetadataKeys.RunId);
        string checkpointRunId = ReadRequiredMetadata(approval.Checkpoint.Metadata, OrchestrationEventMetadataKeys.RunId);
        if (!string.Equals(approvalRunId, checkpointRunId, StringComparison.Ordinal))
        {
            throw Inconsistent("Approval and checkpoint source Run identities differ.");
        }

        // AgentId in metadata records creation-time provenance. A host may later perform an
        // authoritative typed identity rebind across Session/Thread/Checkpoint/Approval while
        // intentionally preserving that historical provenance. Require the two creation records
        // to agree, but never let their string duplicate override the typed current identity above.
        string approvalSourceAgentId = ReadRequiredMetadata(
            approval.Metadata,
            OrchestrationEventMetadataKeys.AgentId);
        string checkpointSourceAgentId = ReadRequiredMetadata(
            approval.Checkpoint.Metadata,
            OrchestrationEventMetadataKeys.AgentId);
        if (!string.Equals(approvalSourceAgentId, checkpointSourceAgentId, StringComparison.Ordinal))
        {
            throw Inconsistent("Approval and checkpoint source Agent identities differ.");
        }
    }

    internal static void ValidateResolutionIdentity(
        MemoryContextRequest request,
        ToolCall call,
        ApprovalRequest approval,
        ApprovalResolution resolution)
    {
        string expectedCode = ApprovalResolutionCodes.FromDecision(resolution.Decision);
        if (!string.Equals(resolution.ApprovalId, approval.ApprovalId, StringComparison.Ordinal) ||
            !string.Equals(resolution.Code, expectedCode, StringComparison.Ordinal) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.ApprovalId, approval.ApprovalId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.SessionId, request.Session.SessionId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.ThreadId, request.Thread.ThreadId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.AgentId, request.Agent.AgentId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.ToolId, call.ToolId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.CallId, call.CallId) ||
            !MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.CheckpointId, approval.Checkpoint.CheckpointId) ||
            !MetadataEquals(resolution.Metadata, ApprovalMetadataKeys.ApprovalDecision, resolution.Decision.ToString()) ||
            !MetadataEquals(resolution.Metadata, ApprovalMetadataKeys.ApprovalResolutionCode, expectedCode))
        {
            throw Inconsistent("Approval resolution identity is incomplete or inconsistent.");
        }

        string approvalRunId = ReadRequiredMetadata(approval.Metadata, OrchestrationEventMetadataKeys.RunId);
        if (!MetadataEquals(resolution.Metadata, OrchestrationEventMetadataKeys.RunId, approvalRunId))
        {
            throw Inconsistent("Approval resolution source Run identity differs from its request.");
        }
    }

    private static void ValidateMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        MemoryContextRequest request,
        ToolCall call,
        ApprovalRequest approval)
    {
        if (!MetadataEquals(metadata, OrchestrationEventMetadataKeys.SessionId, request.Session.SessionId) ||
            !MetadataEquals(metadata, OrchestrationEventMetadataKeys.ThreadId, request.Thread.ThreadId) ||
            string.IsNullOrWhiteSpace(ReadOptionalMetadata(metadata, OrchestrationEventMetadataKeys.AgentId)) ||
            !MetadataEquals(metadata, OrchestrationEventMetadataKeys.ToolId, call.ToolId) ||
            !MetadataEquals(metadata, OrchestrationEventMetadataKeys.CallId, call.CallId) ||
            !MetadataEquals(metadata, OrchestrationEventMetadataKeys.ApprovalId, approval.ApprovalId) ||
            !MetadataEquals(metadata, OrchestrationEventMetadataKeys.CheckpointId, approval.Checkpoint.CheckpointId) ||
            string.IsNullOrWhiteSpace(ReadOptionalMetadata(metadata, OrchestrationEventMetadataKeys.RunId)))
        {
            throw Inconsistent("Approval authority metadata is incomplete or inconsistent.");
        }
    }

    private static bool SameToolCall(ToolCall left, ToolCall right) =>
        string.Equals(left.CallId, right.CallId, StringComparison.Ordinal) &&
        string.Equals(left.ToolId, right.ToolId, StringComparison.Ordinal) &&
        string.Equals(left.ArgumentsJson, right.ArgumentsJson, StringComparison.Ordinal) &&
        string.Equals(left.Reasoning, right.Reasoning, StringComparison.Ordinal);

    private static bool MetadataEquals(
        IReadOnlyDictionary<string, string>? metadata,
        string key,
        string expected) =>
        metadata is not null &&
        metadata.TryGetValue(key, out string? actual) &&
        string.Equals(actual, expected, StringComparison.Ordinal);

    private static string ReadRequiredMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string key)
    {
        string? value = ReadOptionalMetadata(metadata, key);
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw Inconsistent("Required authority metadata is missing.");
    }

    private static string? ReadOptionalMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string key) =>
        metadata is not null && metadata.TryGetValue(key, out string? value) ? value : null;

    private static ToolCallProtocolCompletionException Unavailable(string message, Exception exception) =>
        new(ToolCallProtocolCompletionIssueCodes.AuthorityUnavailable, message, exception);

    private static ToolCallProtocolCompletionException Inconsistent(string message) =>
        new(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, message);

    private sealed record IncompleteToolCallGroup(
        MultimodalMessage Assistant,
        IReadOnlyList<MissingToolCall> MissingCalls);

    private sealed record MissingToolCall(ToolCall Call, int InsertionIndex);
}
