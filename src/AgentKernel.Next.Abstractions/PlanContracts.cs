namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Agent 计划步骤状态。
/// </summary>
public enum AgentPlanStepStatus
{
    /// <summary>步骤尚未开始。</summary>
    Pending = 0,

    /// <summary>步骤正在执行。</summary>
    Running = 1,

    /// <summary>步骤已经完成。</summary>
    Completed = 2,

    /// <summary>步骤执行失败。</summary>
    Failed = 3,

    /// <summary>步骤被跳过。</summary>
    Skipped = 4
}

/// <summary>
/// Agent 计划整体状态。
/// </summary>
public enum AgentPlanStatus
{
    /// <summary>计划已经创建，但尚未开始执行。</summary>
    Pending = 0,

    /// <summary>计划正在执行。</summary>
    Running = 1,

    /// <summary>计划等待外部审批。</summary>
    WaitingForApproval = 2,

    /// <summary>计划已经完成。</summary>
    Completed = 3,

    /// <summary>计划执行失败。</summary>
    Failed = 4,

    /// <summary>计划被外部控制信号挂起。</summary>
    Suspended = 5,

    /// <summary>计划被外部控制信号取消。</summary>
    Cancelled = 6,

    /// <summary>The plan is waiting for required external input.</summary>
    WaitingForExternalInput = 7
}

/// <summary>
/// 一个通用 Agent 计划步骤。
/// </summary>
/// <param name="StepId">步骤唯一编号。</param>
/// <param name="Title">步骤标题。</param>
/// <param name="Description">步骤说明，可为空。</param>
/// <param name="Status">步骤状态。</param>
/// <param name="Metadata">扩展元数据。</param>
public sealed record AgentPlanStep(
    string StepId,
    string Title,
    string? Description = null,
    AgentPlanStepStatus Status = AgentPlanStepStatus.Pending,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 一个通用 Agent 执行计划。
/// </summary>
/// <remarks>
/// Plan 是 Kernel 层的通用结构，只描述目标、步骤和状态，不绑定任何垂直领域。
/// 具体如何生成多步骤计划、如何把步骤映射成工具调用，由策略或 Host 扩展决定。
/// </remarks>
/// <param name="PlanId">计划唯一编号。</param>
/// <param name="ThreadId">所属任务线程编号。</param>
/// <param name="AgentId">所属 Agent 编号。</param>
/// <param name="CreatedAtUtc">创建时间。</param>
/// <param name="Steps">计划步骤。</param>
/// <param name="Goal">计划目标，可为空。</param>
/// <param name="Metadata">扩展元数据。</param>
public sealed record AgentPlan(
    string PlanId,
    string ThreadId,
    string AgentId,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<AgentPlanStep> Steps,
    string? Goal = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// 为当前任务创建一个最小单步骤计划。
    /// </summary>
    public static AgentPlan CreateSingleStep(
        string threadId,
        string agentId,
        string? goal = null,
        DateTimeOffset? createdAtUtc = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ArgumentException("Thread id is required.", nameof(threadId));
        }

        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new ArgumentException("Agent id is required.", nameof(agentId));
        }

        string planId = Guid.NewGuid().ToString("N");
        AgentPlanStep step = new(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(goal) ? "Execute current turn" : goal);

        return new AgentPlan(
            planId,
            threadId,
            agentId,
            createdAtUtc ?? DateTimeOffset.UtcNow,
            new[] { step },
            goal,
            metadata);
    }
}

/// <summary>
/// 计划执行过程中的可审计快照。
/// </summary>
/// <param name="CheckpointId">计划快照唯一编号。</param>
/// <param name="PlanId">所属计划编号。</param>
/// <param name="ThreadId">所属任务线程编号。</param>
/// <param name="AgentId">所属 Agent 编号。</param>
/// <param name="Status">计划当前状态。</param>
/// <param name="CreatedAtUtc">创建时间。</param>
/// <param name="CurrentStepId">当前步骤编号，可为空。</param>
/// <param name="Metadata">扩展元数据。</param>
public sealed record PlanCheckpoint(
    string CheckpointId,
    string PlanId,
    string ThreadId,
    string AgentId,
    AgentPlanStatus Status,
    DateTimeOffset CreatedAtUtc,
    string? CurrentStepId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 计划查询条件。
/// </summary>
/// <param name="SessionId">可选会话编号。</param>
/// <param name="ThreadId">可选任务线程编号。</param>
/// <param name="AgentId">可选 Agent 编号。</param>
/// <param name="FromUtc">可选创建时间下界。</param>
/// <param name="ToUtc">可选创建时间上界。</param>
/// <param name="Take">最多返回条数。</param>
public sealed record AgentPlanQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// 计划生成请求。
/// </summary>
/// <param name="Agent">当前 Agent。</param>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前任务线程。</param>
/// <param name="TurnAnchorMessage">触发本轮运行的用户消息。</param>
/// <param name="IncomingCheckpoint">恢复运行前已有的工作流检查点，可为空。</param>
/// <param name="Metadata">扩展元数据。</param>
public sealed record AgentPlanGenerationRequest(
    AgentProfile Agent,
    SessionDescriptor Session,
    ConversationThread Thread,
    MultimodalMessage TurnAnchorMessage,
    WorkflowCheckpoint? IncomingCheckpoint = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 生成 Agent 执行计划。
/// </summary>
public interface IAgentPlanGenerator
{
    /// <summary>
    /// 生成一个通用 Agent 计划。
    /// </summary>
    Task<AgentPlan> GeneratePlanAsync(
        AgentPlanGenerationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 计划执行请求。
/// </summary>
/// <param name="Agent">当前 Agent。</param>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前任务线程。</param>
/// <param name="Plan">要执行的计划。</param>
/// <param name="PlanStore">计划存储，用于执行器更新计划步骤状态。</param>
/// <param name="IncomingCheckpoint">恢复运行前已有的工作流检查点，可为空。</param>
/// <param name="Metadata">执行元数据。</param>
public sealed record AgentPlanExecutionRequest(
    AgentProfile Agent,
    SessionDescriptor Session,
    ConversationThread Thread,
    AgentPlan Plan,
    IAgentPlanStore PlanStore,
    WorkflowCheckpoint? IncomingCheckpoint = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 计划执行委托。
/// </summary>
public delegate Task<AgentRunResult> AgentPlanExecutionDelegate(
    AgentPlan plan,
    IReadOnlyDictionary<string, string>? metadata,
    CancellationToken cancellationToken);

/// <summary>
/// 执行 Agent 计划。
/// </summary>
public interface IAgentPlanExecutor
{
    /// <summary>
    /// 执行计划。实现可以在调用执行委托前后更新步骤、记录事件或改写执行元数据。
    /// </summary>
    Task<AgentRunResult> ExecutePlanAsync(
        AgentPlanExecutionRequest request,
        AgentPlanExecutionDelegate executeAsync,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Agent 计划存储接口。
/// </summary>
/// <remarks>
/// Kernel 只依赖这个通用接口记录计划生命周期。计划如何生成、如何展示、是否由模型细化成多步骤，
/// 都属于策略或 Host 扩展，不属于具体存储后端职责。
/// </remarks>
public interface IAgentPlanStore
{
    /// <summary>保存或覆盖一个计划。</summary>
    Task SavePlanAsync(
        AgentPlan plan,
        CancellationToken cancellationToken = default);

    /// <summary>根据编号获取计划。</summary>
    Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default);

    /// <summary>按常用条件查询计划。</summary>
    Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>保存计划检查点，并通常把它设为该计划的最新检查点。</summary>
    Task SavePlanCheckpointAsync(
        PlanCheckpoint checkpoint,
        CancellationToken cancellationToken = default);

    /// <summary>获取某个计划的最新检查点。</summary>
    Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 计划相关 metadata key。
/// </summary>
public static class AgentPlanMetadataKeys
{
    public const string PlanId = "agent.plan.planId";
    public const string PlanStatus = "agent.plan.status";
    public const string PlanStepId = "agent.plan.stepId";
    public const string PlanStepStatus = "agent.plan.stepStatus";
    public const string Goal = "agent.plan.goal";
    public const string StrategyId = "agent.plan.strategyId";
}
