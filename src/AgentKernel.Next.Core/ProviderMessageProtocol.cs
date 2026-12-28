using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal enum ModelMessageStructureFailureKind
{
    NullMessage = 0,
    ToolCallsOnInvalidRole = 1,
    ToolResultIdOnInvalidRole = 2,
    ToolCallIdRequired = 3,
    ToolResultCallIdRequired = 4,
    DuplicateToolCallId = 5,
    OrphanToolResult = 6,
    IncompleteToolGroup = 7,
    UnexpectedMessageInToolGroup = 8,
    UnknownToolResultCallId = 9,
    DuplicateToolResult = 10,
    ToolResultOrderMismatch = 11
}

internal static class ModelMessageStructureIssueCodes
{
    public const string NullMessage = "model.request.structure.nullMessage";
    public const string ToolCallsOnInvalidRole = "model.request.structure.toolCallsOnInvalidRole";
    public const string ToolResultIdOnInvalidRole = "model.request.structure.toolResultIdOnInvalidRole";
    public const string ToolCallIdRequired = "model.request.structure.toolCallIdRequired";
    public const string ToolResultCallIdRequired = "model.request.structure.toolResultCallIdRequired";
    public const string DuplicateToolCallId = "model.request.structure.duplicateToolCallId";
    public const string OrphanToolResult = "model.request.structure.orphanToolResult";
    public const string IncompleteToolGroup = "model.request.structure.incompleteToolGroup";
    public const string UnexpectedMessageInToolGroup = "model.request.structure.unexpectedMessageInToolGroup";
    public const string UnknownToolResultCallId = "model.request.structure.unknownToolResultCallId";
    public const string DuplicateToolResult = "model.request.structure.duplicateToolResult";
    public const string ToolResultOrderMismatch = "model.request.structure.toolResultOrderMismatch";
}

internal sealed record ModelMessageStructureIssue(
    string Code,
    ModelMessageStructureFailureKind FailureKind,
    int MessageIndex,
    int MessageCount,
    int ProtocolUnitCount,
    MessageRole? FirstRole,
    MessageRole? LastRole,
    string? CallIdFingerprint = null);

internal sealed class ModelMessageStructureException : InvalidOperationException
{
    public ModelMessageStructureException(ModelMessageStructureIssue issue)
        : base(CreateMessage(issue))
    {
        Issue = issue;
    }

    public ModelMessageStructureIssue Issue { get; }

    private static string CreateMessage(ModelMessageStructureIssue issue)
    {
        string fingerprint = issue.CallIdFingerprint is null
            ? string.Empty
            : $"; CallIdFingerprint={issue.CallIdFingerprint}";
        return $"{issue.Code}: Provider-visible message structure is invalid. " +
               $"FailureKind={issue.FailureKind}; MessageIndex={issue.MessageIndex}; " +
               $"MessageCount={issue.MessageCount}; ProtocolUnitCount={issue.ProtocolUnitCount}; " +
               $"FirstRole={issue.FirstRole?.ToString() ?? "None"}; " +
               $"LastRole={issue.LastRole?.ToString() ?? "None"}{fingerprint}.";
    }
}

internal sealed record HistoryProtocolUnit(
    int StartIndex,
    IReadOnlyList<MultimodalMessage> Messages);

internal sealed record ProtocolHistorySelection(
    IReadOnlyList<MultimodalMessage> Messages,
    int RawMessageCount,
    int ProtocolUnitCount,
    int SelectedProtocolUnitCount,
    int TargetMessageCount,
    bool ExceedsTargetMessageCount);

internal static class ProviderMessageProtocol
{
    public static ProtocolHistorySelection SelectConversationHistory(
        IReadOnlyList<MultimodalMessage> rawMessages,
        int targetMessageCount)
    {
        ArgumentNullException.ThrowIfNull(rawMessages);
        if (targetMessageCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetMessageCount),
                targetMessageCount,
                "Conversation history target must be greater than zero.");
        }

        IReadOnlyList<HistoryProtocolUnit> units = Parse(rawMessages);
        if (units.Count == 0)
        {
            return new ProtocolHistorySelection(
                Array.Empty<MultimodalMessage>(),
                rawMessages.Count,
                0,
                0,
                targetMessageCount,
                ExceedsTargetMessageCount: false);
        }

        int selectedMessageCount = 0;
        int firstSelectedUnitIndex = units.Count;
        bool exceedsTarget = false;

        for (int index = units.Count - 1; index >= 0; index--)
        {
            HistoryProtocolUnit unit = units[index];
            int candidateCount = selectedMessageCount + unit.Messages.Count;
            if (selectedMessageCount > 0 && candidateCount > targetMessageCount)
            {
                break;
            }

            firstSelectedUnitIndex = index;
            selectedMessageCount = candidateCount;
            if (selectedMessageCount > targetMessageCount)
            {
                exceedsTarget = true;
                break;
            }
        }

        MultimodalMessage[] selectedMessages = units
            .Skip(firstSelectedUnitIndex)
            .SelectMany(unit => unit.Messages)
            .ToArray();

        return new ProtocolHistorySelection(
            selectedMessages,
            rawMessages.Count,
            units.Count,
            units.Count - firstSelectedUnitIndex,
            targetMessageCount,
            exceedsTarget);
    }

    public static void Validate(IReadOnlyList<MultimodalMessage> messages)
    {
        _ = Parse(messages);
    }

    private static IReadOnlyList<HistoryProtocolUnit> Parse(
        IReadOnlyList<MultimodalMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        List<HistoryProtocolUnit> units = new();
        HashSet<string> declaredCallIds = new(StringComparer.Ordinal);
        for (int index = 0; index < messages.Count;)
        {
            if (messages[index] is not { } message)
            {
                throw CreateException(
                    messages,
                    units.Count,
                    ModelMessageStructureIssueCodes.NullMessage,
                    ModelMessageStructureFailureKind.NullMessage,
                    index);
            }

            IReadOnlyList<ToolCall> toolCalls = message.ToolCalls ?? Array.Empty<ToolCall>();
            if (message.Role != MessageRole.Assistant && toolCalls.Count > 0)
            {
                throw CreateException(
                    messages,
                    units.Count,
                    ModelMessageStructureIssueCodes.ToolCallsOnInvalidRole,
                    ModelMessageStructureFailureKind.ToolCallsOnInvalidRole,
                    index,
                    toolCalls[0].CallId);
            }

            if (message.Role != MessageRole.Tool && !string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                throw CreateException(
                    messages,
                    units.Count,
                    ModelMessageStructureIssueCodes.ToolResultIdOnInvalidRole,
                    ModelMessageStructureFailureKind.ToolResultIdOnInvalidRole,
                    index,
                    message.ToolCallId);
            }

            if (message.Role == MessageRole.Tool)
            {
                if (string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.ToolResultCallIdRequired,
                        ModelMessageStructureFailureKind.ToolResultCallIdRequired,
                        index);
                }

                throw CreateException(
                    messages,
                    units.Count,
                    ModelMessageStructureIssueCodes.OrphanToolResult,
                    ModelMessageStructureFailureKind.OrphanToolResult,
                    index,
                    message.ToolCallId);
            }

            if (toolCalls.Count == 0)
            {
                units.Add(new HistoryProtocolUnit(index, new[] { message }));
                index++;
                continue;
            }

            HashSet<string> groupCallIds = new(StringComparer.Ordinal);
            foreach (ToolCall toolCall in toolCalls)
            {
                if (string.IsNullOrWhiteSpace(toolCall.CallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.ToolCallIdRequired,
                        ModelMessageStructureFailureKind.ToolCallIdRequired,
                        index);
                }

                if (!groupCallIds.Add(toolCall.CallId) || !declaredCallIds.Add(toolCall.CallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.DuplicateToolCallId,
                        ModelMessageStructureFailureKind.DuplicateToolCallId,
                        index,
                        toolCall.CallId);
                }
            }

            if (messages.Count - index - 1 < toolCalls.Count)
            {
                throw CreateException(
                    messages,
                    units.Count,
                    ModelMessageStructureIssueCodes.IncompleteToolGroup,
                    ModelMessageStructureFailureKind.IncompleteToolGroup,
                    index,
                    toolCalls[messages.Count - index - 1].CallId);
            }

            List<MultimodalMessage> unitMessages = new(toolCalls.Count + 1) { message };
            HashSet<string> observedResultIds = new(StringComparer.Ordinal);
            for (int resultOffset = 0; resultOffset < toolCalls.Count; resultOffset++)
            {
                int resultIndex = index + resultOffset + 1;
                if (messages[resultIndex] is not { } resultMessage)
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.NullMessage,
                        ModelMessageStructureFailureKind.NullMessage,
                        resultIndex);
                }

                if (resultMessage.Role != MessageRole.Tool)
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.UnexpectedMessageInToolGroup,
                        ModelMessageStructureFailureKind.UnexpectedMessageInToolGroup,
                        resultIndex,
                        toolCalls[resultOffset].CallId);
                }

                if ((resultMessage.ToolCalls?.Count ?? 0) > 0)
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.ToolCallsOnInvalidRole,
                        ModelMessageStructureFailureKind.ToolCallsOnInvalidRole,
                        resultIndex,
                        resultMessage.ToolCalls![0].CallId);
                }

                if (string.IsNullOrWhiteSpace(resultMessage.ToolCallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.ToolResultCallIdRequired,
                        ModelMessageStructureFailureKind.ToolResultCallIdRequired,
                        resultIndex);
                }

                string resultCallId = resultMessage.ToolCallId;
                if (!groupCallIds.Contains(resultCallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.UnknownToolResultCallId,
                        ModelMessageStructureFailureKind.UnknownToolResultCallId,
                        resultIndex,
                        resultCallId);
                }

                if (!observedResultIds.Add(resultCallId))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.DuplicateToolResult,
                        ModelMessageStructureFailureKind.DuplicateToolResult,
                        resultIndex,
                        resultCallId);
                }

                if (!string.Equals(toolCalls[resultOffset].CallId, resultCallId, StringComparison.Ordinal))
                {
                    throw CreateException(
                        messages,
                        units.Count,
                        ModelMessageStructureIssueCodes.ToolResultOrderMismatch,
                        ModelMessageStructureFailureKind.ToolResultOrderMismatch,
                        resultIndex,
                        resultCallId);
                }

                unitMessages.Add(resultMessage);
            }

            units.Add(new HistoryProtocolUnit(index, unitMessages));
            index += unitMessages.Count;
        }

        return units;
    }

    private static ModelMessageStructureException CreateException(
        IReadOnlyList<MultimodalMessage> messages,
        int protocolUnitCount,
        string code,
        ModelMessageStructureFailureKind failureKind,
        int messageIndex,
        string? callId = null)
    {
        MessageRole? firstRole = messages.Count > 0 && messages[0] is not null
            ? messages[0].Role
            : null;
        MessageRole? lastRole = messages.Count > 0 && messages[^1] is not null
            ? messages[^1].Role
            : null;

        return new ModelMessageStructureException(new ModelMessageStructureIssue(
            code,
            failureKind,
            messageIndex,
            messages.Count,
            protocolUnitCount,
            firstRole,
            lastRole,
            Fingerprint(callId)));
    }

    private static string? Fingerprint(string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return null;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(callId));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }
}
