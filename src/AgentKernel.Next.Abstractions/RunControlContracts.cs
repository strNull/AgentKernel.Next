namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 外部运行控制信号类型。
/// </summary>
public enum AgentRunControlSignalKind
{
    None = 0,
    Cancel = 1,
    Suspend = 2
}

/// <summary>
/// Host、UI、调度器或策略服务发出的外部运行控制信号。
/// </summary>
public sealed record AgentRunControlSignal(
    string SignalId,
    string ThreadId,
    AgentRunControlSignalKind Kind,
    DateTimeOffset CreatedAtUtc,
    string? SessionId = null,
    string? AgentId = null,
    string? Reason = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Exact handoff being accepted; correlation alone does not grant execution permission.</summary>
    public string? ExecutionExitReceiptId { get; init; }
}

/// <summary>
/// 运行控制预检中的稳定问题代码。
/// </summary>
public static class RunControlPreflightIssueCodes
{
    public const string ThreadIdRequired = "run-control.threadIdRequired";
    public const string ThreadNotFound = "run-control.threadNotFound";
    public const string SessionMismatch = "run-control.sessionMismatch";
    public const string AgentMismatch = "run-control.agentMismatch";
    public const string ThreadAlreadyTerminal = "run-control.threadAlreadyTerminal";
    public const string NoControlRequested = "run-control.noControlRequested";
}

/// <summary>
/// Host 在发送取消或挂起信号前提交给 Kernel 的预检请求。
/// </summary>
/// <param name="ThreadId">目标任务线 id。</param>
/// <param name="Kind">希望发送的控制信号类型。</param>
/// <param name="SessionId">可选会话 id，用于防止跨会话误操作。</param>
/// <param name="AgentId">可选 Agent id，用于防止跨 Agent 误操作。</param>
/// <param name="Metadata">调用方透传的上下文信息。</param>
public sealed record RunControlPreflightRequest(
    string ThreadId,
    AgentRunControlSignalKind Kind,
    string? SessionId = null,
    string? AgentId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 运行控制预检发现的单个问题。
/// </summary>
public sealed record RunControlPreflightIssue(
    string Code,
    string Message,
    string? Detail = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 运行控制预检结果；Host 可据此决定是否真正写入控制信号。
/// </summary>
public sealed record RunControlPreflightResult(
    RunControlPreflightRequest Request,
    ConversationThread? Thread,
    IReadOnlyList<RunControlPreflightIssue> Issues,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool CanSignal => Issues.Count == 0;
}

/// <summary>
/// 安全运行控制请求的结果；预检未通过时不会写入控制信号。
/// </summary>
public sealed record RunControlRequestResult(
    RunControlPreflightResult Preflight,
    AgentRunControlSignal? Signal = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool IsAccepted => Preflight.CanSignal && Signal is not null;
}

/// <summary>
/// 运行控制相关 metadata 字段名。
/// </summary>
public static class AgentRunControlMetadataKeys
{
    public const string ControlSignalId = "controlSignalId";
    public const string ControlSignalKind = "controlSignalKind";
    public const string Reason = "reason";
    public const string JobId = "jobId";
    public const string RequestedBy = "requestedBy";
    public const string RequestedAtUtc = "requestedAtUtc";
}

/// <summary>
/// 存储外部运行控制信号。
/// </summary>
public interface IAgentRunControlStore
{
    /// <summary>Read one exact durable signal observation, including consumed signals. Unsupported or ambiguous identities fail closed.</summary>
    Task<AgentRunControlSignal?> GetSignalAsync(
        string threadId, string signalId, CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentRunControlSignal?>(null);

    Task SignalAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default);

    Task<AgentRunControlSignal?> GetLatestAsync(
        string threadId,
        CancellationToken cancellationToken = default);

    Task ClearAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default);
}
