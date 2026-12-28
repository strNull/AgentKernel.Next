namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Kind of a real-time stream event emitted by the kernel or a provider.
/// </summary>
public enum AgentStreamEventKind
{
    RunStarted = 0,
    RunCompleted = 1,
    RunFailed = 2,
    OrchestrationEvent = 3,
    TimelineItem = 4,
    ModelToken = 5,
    ModelMessageDelta = 6,
    ToolOutput = 7,
    Diagnostic = 8,
    /// <summary>Provider-to-Kernel completion, not a user-facing event or a completed Run.</summary>
    ModelResponseCompleted = 9
}

/// <summary>
/// 流式事件通用 metadata 字段名。
/// </summary>
public static class AgentStreamMetadataKeys
{
    public const string Provider = "provider";
    public const string DeltaType = "deltaType";
    public const string ToolCallIndex = "toolCallIndex";
    public const string FunctionName = "functionName";
    public const string ArgumentsDelta = "argumentsDelta";
    public const string StreamDone = "streamDone";
    public const string FinishReason = "finishReason";
}

/// <summary>
/// 模型流式增量类型。
/// </summary>
public static class AgentStreamDeltaTypes
{
    public const string Content = "content";
    public const string ToolCall = "tool_call";
}

/// <summary>
/// Real-time stream event shape for desktop UI, CLI, logs, WebSocket bridges, and test sinks.
/// </summary>
public sealed record AgentStreamEvent(
    string EventId,
    AgentStreamEventKind Kind,
    DateTimeOffset CreatedAtUtc,
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? Text = null,
    OrchestrationEvent? OrchestrationEvent = null,
    AgentRunTimelineItem? TimelineItem = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// Full successful provider response, present only on ModelResponseCompleted.
    /// The invocation executor and Runtime consume this before public stream publication.
    /// Deltas are previews; this payload is the canonical completion for providers that emit it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelCompletionResponse? CompletionResponse { get; init; }
}

/// <summary>
/// Receives real-time stream events from a kernel run.
/// </summary>
public interface IAgentStreamSink
{
    Task PublishAsync(
        AgentStreamEvent @event,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional model-client capability for providers that can stream partial model output.
/// </summary>
public interface IStreamingModelClient : IModelClient
{
    IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default);
}
