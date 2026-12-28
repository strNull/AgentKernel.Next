namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 会话线程状态。
/// 这里的 Thread 不是操作系统线程，而是一条 Agent 任务线。
/// </summary>
public enum ConversationThreadStatus
{
    /// <summary>活跃状态，可以继续执行。</summary>
    Active = 0,

    /// <summary>等待审批状态，通常是高风险工具调用被暂停。</summary>
    WaitingForApproval = 1,

    /// <summary>任务已经正常完成。</summary>
    Completed = 2,

    /// <summary>任务失败，例如工具错误、模型循环超限等。</summary>
    Failed = 3,

    /// <summary>任务被挂起，但不一定失败。</summary>
    Suspended = 4,

    /// <summary>任务被外部控制信号取消。</summary>
    Cancelled = 5,

    /// <summary>The agent is waiting for required external input from the host.</summary>
    WaitingForExternalInput = 6
}

/// <summary>
/// 工作流快照类型。
/// Checkpoint 是工作流恢复、审计和排错的关键。
/// </summary>
public enum WorkflowCheckpointKind
{
    /// <summary>一轮任务刚开始。</summary>
    TurnStarted = 0,

    /// <summary>执行到需要审批的地方，暂停等待用户或策略确认。</summary>
    AwaitingApproval = 1,

    /// <summary>工具已经执行完成，并且工具结果已经写回对话历史。</summary>
    ToolExecuted = 2,

    /// <summary>审批被拒绝，工作流不再继续执行原动作。</summary>
    ApprovalRejected = 3,

    /// <summary>工作流正常完成。</summary>
    Completed = 4,

    /// <summary>工作流失败。</summary>
    Failed = 5,

    /// <summary>工作流被外部控制信号挂起。</summary>
    Suspended = 6,

    /// <summary>工作流被外部控制信号取消。</summary>
    Cancelled = 7,

    /// <summary>The workflow paused while waiting for required external input.</summary>
    AwaitingExternalInput = 8,

    /// <summary>External input was applied and the workflow is ready to continue.</summary>
    ExternalInputReceived = 9
}

/// <summary>
/// 一条可恢复的 Agent 任务线。
/// </summary>
/// <remarks>
/// Thread 是为了把“一个会话”拆成多个可管理的任务轨道。
/// 例如同一个用户会话里，可能同时有“删除文件确认中”和“查询系统信息”两个任务。
/// 它们应该有不同的 ThreadId、状态和 Checkpoint。
/// </remarks>
/// <param name="ThreadId">线程唯一 id。</param>
/// <param name="SessionId">所属会话 id。</param>
/// <param name="AgentId">负责该线程的 Agent id。</param>
/// <param name="Status">当前线程状态。</param>
/// <param name="CreatedAtUtc">创建时间。</param>
/// <param name="UpdatedAtUtc">最近更新时间。</param>
/// <param name="Title">可选标题，未来可用于 UI 展示。</param>
/// <param name="Metadata">扩展信息。</param>
public sealed record ConversationThread(
    string ThreadId,
    string SessionId,
    string AgentId,
    ConversationThreadStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? Title = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Metadata keys used when workflow checkpoints are projected into kernel events or timelines.
/// </summary>
public static class WorkflowCheckpointMetadataKeys
{
    public const string CheckpointKind = "checkpointKind";
    public const string Iteration = "iteration";
    public const string LastAssistantMessageId = "lastAssistantMessageId";
}

/// <summary>
/// Conversation thread query options for host-side lists and dashboards.
/// </summary>
/// <remarks>
/// The time range is matched against <see cref="ConversationThread.UpdatedAtUtc"/>, so hosts can
/// list recently active, pending, completed, or failed work without knowing the storage backend.
/// </remarks>
/// <param name="SessionId">Optional session id filter.</param>
/// <param name="AgentId">Optional agent id filter.</param>
/// <param name="Status">Optional thread status filter.</param>
/// <param name="FromUtc">Optional inclusive lower bound for the last update time.</param>
/// <param name="ToUtc">Optional inclusive upper bound for the last update time.</param>
/// <param name="Take">Maximum number of threads to return.</param>
public sealed record ConversationThreadQuery(
    string? SessionId = null,
    string? AgentId = null,
    ConversationThreadStatus? Status = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// 工作流执行快照。
/// </summary>
/// <remarks>
/// 可以把 Checkpoint 理解为“游戏存档”。
/// 当工作流执行到关键节点，例如等待确认、工具执行完成、任务失败时，就保存一个快照。
/// 未来做持久化后，即使程序重启，也可以根据 Checkpoint 找回任务状态。
/// </remarks>
/// <param name="CheckpointId">快照唯一 id。</param>
/// <param name="ThreadId">所属线程 id。</param>
/// <param name="SessionId">所属会话 id。</param>
/// <param name="AgentId">所属 Agent id。</param>
/// <param name="Iteration">当前模型-工具循环轮次。</param>
/// <param name="Kind">快照类型。</param>
/// <param name="CreatedAtUtc">创建时间。</param>
/// <param name="LastAssistantMessageId">该快照关联的最近一条助手消息 id。</param>
/// <param name="ApprovalId">如果该快照等待审批，则记录审批 id。</param>
/// <param name="Metadata">扩展信息，例如失败原因、调试信息等。</param>
public sealed record WorkflowCheckpoint(
    string CheckpointId,
    string ThreadId,
    string SessionId,
    string AgentId,
    int Iteration,
    WorkflowCheckpointKind Kind,
    DateTimeOffset CreatedAtUtc,
    string? LastAssistantMessageId = null,
    string? ApprovalId = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Optional immutable report. The accepted exit binds its complete checkpoint digest.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionStageHandoffReport? StageHandoff { get; init; }
}

/// <summary>
/// Thread 和 Checkpoint 的状态存储接口。
/// </summary>
/// <remarks>
/// 当前有内存实现，未来可以换成 SQLite、PostgreSQL、Redis 或专门的 durable workflow store。
/// Kernel 只依赖接口，不依赖具体数据库。
/// </remarks>
public interface IThreadStateStore
{
    /// <summary>
    /// 获取或创建 Thread。
    /// </summary>
    /// <param name="session">所属会话。</param>
    /// <param name="threadId">可选线程 id；为空时由存储实现生成。</param>
    /// <param name="metadata">创建线程时附加的元数据。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已有或新建的 Thread。</returns>
    Task<ConversationThread> GetOrCreateAsync(
        SessionDescriptor session,
        string? threadId = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据 id 获取 Thread。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回 Thread，否则返回 null。</returns>
    Task<ConversationThread?> GetAsync(
        string threadId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Query threads by common host-facing filters.
    /// </summary>
    /// <param name="query">Thread query options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Matching threads ordered by last update time, newest first.</returns>
    Task<IReadOnlyList<ConversationThread>> QueryAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 更新 Thread 状态。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="status">新状态。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的 Thread。</returns>
    Task<ConversationThread> UpdateStatusAsync(
        string threadId,
        ConversationThreadStatus status,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 保存 Checkpoint，并通常把它设为该 Thread 的最新快照。
    /// </summary>
    /// <param name="checkpoint">要保存的快照。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    Task SaveCheckpointAsync(
        WorkflowCheckpoint checkpoint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据 id 获取 Checkpoint。
    /// </summary>
    /// <param name="checkpointId">快照 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回 Checkpoint，否则返回 null。</returns>
    Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Thread 最新的 Checkpoint。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>最新快照；如果没有则返回 null。</returns>
    Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default);
}
