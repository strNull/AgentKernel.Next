using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private const string EphemeralObservationStateKey = "agentkernel.ephemeralObservation.state";
    private const string EphemeralObservationCountKey = "agentkernel.ephemeralObservation.count";
    private const string EphemeralObservationPartCountKey = "agentkernel.ephemeralObservation.partCount";
    private const string EphemeralObservationStateRuntimeOnly = "runtime_only";
    private const string EphemeralObservationLimitExceededCode = "tool.observation.limitExceeded";

    internal static bool HasExpiredEphemeralObservation(WorkflowCheckpoint? checkpoint)
    {
        return checkpoint?.Metadata is not null &&
               checkpoint.Metadata.TryGetValue(EphemeralObservationStateKey, out string? state) &&
               string.Equals(state, EphemeralObservationStateRuntimeOnly, StringComparison.Ordinal);
    }

    internal static IReadOnlyList<MultimodalMessage> AddExpiredObservationNotice(
        IReadOnlyList<MultimodalMessage> messages)
    {
        List<MultimodalMessage> projected = messages.ToList();
        projected.Add(MultimodalMessageFactory.Text(
            MessageRole.System,
            "An ephemeral tool observation from the prior runtime process is unavailable after resume. " +
            "If it is still needed, call the relevant tool again; normal policy and approval rules apply.",
            "ephemeral_tool_observation"));
        return projected;
    }

    private sealed class EphemeralObservationBatch : IDisposable
    {
        private readonly List<Entry> _entries = new();
        private long _binaryBytes;

        public bool HasPending => _entries.Count > 0;

        public ToolResult Capture(ToolResult result)
        {
            EphemeralToolObservation? observation = result.EphemeralObservation;
            if (observation is null)
            {
                return result;
            }

            ToolResult durableResult = result with { EphemeralObservation = null };
            if (!result.Success)
            {
                observation.Dispose();
                return durableResult;
            }

            bool exceedsCount = _entries.Count >= EphemeralToolObservationLimits.MaxObservationsPerModelInvocation;
            bool exceedsBytes = observation.BinaryByteCount >
                EphemeralToolObservationLimits.MaxBinaryBytesPerModelInvocation - _binaryBytes;
            if (exceedsCount || exceedsBytes)
            {
                observation.Dispose();
                return durableResult with
                {
                    Success = false,
                    Output = string.Empty,
                    Metadata = MergeMetadata(
                        durableResult.Metadata,
                        new Dictionary<string, string>
                        {
                            [ToolExecutionMetadataKeys.Success] = bool.FalseString,
                            [ToolExecutionMetadataKeys.FailureKind] = ToolExecutionFailureKind.Unsupported.ToString(),
                            [ToolExecutionMetadataKeys.ResultCode] = EphemeralObservationLimitExceededCode
                        }),
                    Error = "The ephemeral tool observation exceeded the runtime's bounded one-turn limits.",
                    FailureKind = ToolExecutionFailureKind.Unsupported,
                    Code = EphemeralObservationLimitExceededCode
                };
            }

            _entries.Add(new Entry(durableResult, observation));
            _binaryBytes += observation.BinaryByteCount;
            return durableResult;
        }

        public IReadOnlyDictionary<string, string>? CreateCheckpointMetadata()
        {
            if (_entries.Count == 0)
            {
                return null;
            }

            int partCount = _entries.Sum(entry => entry.Observation.Parts.Count);
            return new Dictionary<string, string>
            {
                [EphemeralObservationStateKey] = EphemeralObservationStateRuntimeOnly,
                [EphemeralObservationCountKey] = _entries.Count.ToString(),
                [EphemeralObservationPartCountKey] = partCount.ToString()
            };
        }

        public IReadOnlyList<MultimodalMessage> Project(IReadOnlyList<MultimodalMessage> messages)
        {
            if (_entries.Count == 0)
            {
                return messages;
            }

            List<MultimodalMessage> projected = messages.ToList();
            foreach (Entry entry in _entries)
            {
                int messageIndex = projected.FindLastIndex(message =>
                    message.Role == MessageRole.Tool &&
                    string.Equals(message.ToolCallId, entry.Result.CallId, StringComparison.Ordinal));

                if (messageIndex >= 0)
                {
                    MultimodalMessage toolMessage = projected[messageIndex];
                    projected[messageIndex] = toolMessage with
                    {
                        Parts = toolMessage.Parts.Concat(entry.Observation.Parts).ToArray()
                    };
                    continue;
                }

                List<MessagePart> fallbackParts = new()
                {
                    new TextMessagePart(
                        $"Ephemeral observation produced by tool '{entry.Result.ToolId}' for call '{entry.Result.CallId}'.")
                };
                fallbackParts.AddRange(entry.Observation.Parts);
                projected.Add(new MultimodalMessage(
                    Guid.NewGuid().ToString("N"),
                    MessageRole.System,
                    fallbackParts,
                    DateTimeOffset.UtcNow,
                    "ephemeral_tool_observation"));
            }

            return projected;
        }

        public void Consume()
        {
            foreach (Entry entry in _entries)
            {
                entry.Observation.Dispose();
            }

            _entries.Clear();
            _binaryBytes = 0;
        }

        public void Dispose()
        {
            Consume();
        }

        private sealed record Entry(ToolResult Result, EphemeralToolObservation Observation);
    }
}
