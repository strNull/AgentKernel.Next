namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 编排事件类型。
/// Host 可以订阅这些事件，用来展示“正在思考、正在执行工具、等待确认、已完成”等状态。
/// </summary>
public enum OrchestrationEventType
{
    /// <summary>工作流开始。</summary>
    Started = 0,

    /// <summary>上下文已经构建完成。</summary>
    ContextBuilt = 1,

    /// <summary>即将请求模型。</summary>
    ModelRequested = 2,

    /// <summary>模型已经返回结果。</summary>
    ModelCompleted = 3,

    /// <summary>模型规划了一个工具调用。</summary>
    ToolPlanned = 4,

    /// <summary>工具调用需要确认。</summary>
    ToolConfirmationRequired = 5,

    /// <summary>审批已经被处理。</summary>
    ApprovalResolved = 6,

    /// <summary>工作流快照已经保存。</summary>
    CheckpointSaved = 7,

    /// <summary>工具已经执行。</summary>
    ToolExecuted = 8,

    /// <summary>工作流从审批点恢复。</summary>
    Resumed = 9,

    /// <summary>工作流完成。</summary>
    Completed = 10,

    /// <summary>工作流失败。</summary>
    Failed = 11,

    /// <summary>A tool execution has started.</summary>
    ToolStarted = 12,

    /// <summary>A tool execution completed successfully.</summary>
    ToolCompleted = 13,

    /// <summary>A tool execution completed with a failure result or exception.</summary>
    ToolFailed = 14,

    /// <summary>The workflow was suspended by an external control signal.</summary>
    Suspended = 15,

    /// <summary>The workflow was cancelled by an external control signal.</summary>
    Cancelled = 16,

    /// <summary>A durable job was queued.</summary>
    JobQueued = 17,

    /// <summary>A queued durable job was dispatched.</summary>
    JobDispatched = 18,

    /// <summary>A durable job lease was acquired by a runner.</summary>
    JobAcquired = 19,

    /// <summary>A durable job execution started.</summary>
    JobStarted = 20,

    /// <summary>A durable job was scheduled for retry.</summary>
    JobRetryScheduled = 21,

    /// <summary>A durable job completed.</summary>
    JobCompleted = 22,

    /// <summary>A durable job failed.</summary>
    JobFailed = 23,

    /// <summary>A durable job was recovered after an expired lease.</summary>
    JobRecovered = 24,

    /// <summary>A durable job received an external control request.</summary>
    JobControlRequested = 25,

    /// <summary>The workflow requested required external input.</summary>
    ExternalInputRequested = 26,

    /// <summary>An external-input resume attempt started.</summary>
    ExternalInputResolutionStarted = 27,

    /// <summary>External input was applied and the workflow resumed.</summary>
    ExternalInputResolved = 28
}

/// <summary>
/// 编排事件通用 metadata 字段名。
/// </summary>
public static class OrchestrationEventMetadataKeys
{
    public const string RunId = "runId";
    public const string SessionId = "sessionId";
    public const string ThreadId = "threadId";
    public const string AgentId = "agentId";
    public const string ExternalInputRequestId = "externalInputRequestId";
    public const string ExternalInputKind = "externalInputKind";
    public const string ResumeAttemptId = "resumeAttemptId";
    public const string StepId = "stepId";
    public const string ToolId = "toolId";
    public const string CallId = "callId";
    public const string ApprovalId = "approvalId";
    public const string CheckpointId = "checkpointId";
    public const string CapabilityId = "capabilityId";
    public const string PolicyDecision = "policyDecision";
    public const string ExecutionStatus = "executionStatus";
    public const string WaitingReason = "waitingReason";
    public const string CompletedAction = "completedAction";
    public const string Reason = "reason";
    public const string ThreadStatus = "threadStatus";
    public const string IsCompleted = "isCompleted";
}

/// <summary>
/// 编排事件。
/// Runtime 在关键节点上报事件，Host 可以把它渲染成右侧日志、进度条、审批卡片等。
/// </summary>
/// <param name="EventType">事件类型。</param>
/// <param name="SessionId">会话 id。</param>
/// <param name="Message">给人看的事件说明。</param>
/// <param name="CreatedAtUtc">事件时间。</param>
/// <param name="Metadata">扩展信息，例如 threadId、toolId、approvalId。</param>
public sealed record OrchestrationEvent(
    OrchestrationEventType EventType,
    string SessionId,
    string Message,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public string EventId { get; init; } = Guid.NewGuid().ToString("N");
}

/// <summary>
/// Query shape for orchestration events.
/// </summary>
public sealed record OrchestrationEventQuery(
    string? SessionId = null,
    string? ThreadId = null,
    OrchestrationEventType? EventType = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 200);

/// <summary>
/// Optional per-run controls that the host can attach to a workflow request.
/// </summary>
public sealed record AgentRunOptions(
    string? RunId = null,
    TimeSpan? Timeout = null,
    ModelResponseFormat? ResponseFormat = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public AgentExecutionActivationFence? ExecutionAdmission { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }

    /// <summary>Optional same-Run continuity; an absent policy preserves old payload identities.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GoalContinuityOptions? GoalContinuity { get; init; }

    /// <summary>Initial opt-in only; enrolled later Runs inherit this finite total.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionIterationBudgetPolicy? ExecutionIterationBudget { get; init; }
    /// <summary>Start-only enrollment in durable managed model-issued Text input.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedExternalInputPolicy? ManagedExternalInput { get; init; }

    /// <summary>Start-only report-and-wait enrollment; later Runs inherit the original policy.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionStageHandoffPolicy? StageHandoff { get; init; }
}

/// <summary>
/// Records orchestration events emitted by the runtime.
/// </summary>
public interface IOrchestrationEventRecorder
{
    Task RecordAsync(
        OrchestrationEvent @event,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Stores and reads orchestration events for replay and diagnostics.
/// </summary>
public interface IOrchestrationEventStore : IOrchestrationEventRecorder
{
    Task<OrchestrationEvent?> GetAsync(
        string eventId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrchestrationEvent>> QueryAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 启动或继续一次用户请求。
/// </summary>
/// <param name="SessionId">会话 id。</param>
/// <param name="UserMessage">用户消息。</param>
/// <param name="ThreadId">可选线程 id；为空则创建新线程。</param>
/// <param name="Metadata">扩展信息。</param>
/// <param name="Options">本轮执行选项。</param>
public sealed record AgentRunRequest(
    string SessionId,
    MultimodalMessage UserMessage,
    string? ThreadId = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    AgentRunOptions? Options = null)
{
    /// <summary>
    /// Optional explicit request for task-scoped evidence acquisition before the model turn.
    /// The runtime normalizes run/session/thread/agent ownership to the active run.
    /// </summary>
    public ContextRequest? ContextRequest { get; init; }
}

/// <summary>
/// 运行前预检请求；不写入会话、不调用模型、不执行工具。
/// </summary>
public sealed record AgentRunPreflightRequest(
    AgentProfile Agent,
    AgentRunRequest Request,
    bool RequireStreaming = false,
    bool IncludeDeniedTools = true,
    bool IncludeRiskSummaries = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 运行前预检结果，用于 Host 在真正启动 Agent 前判断当前 Kernel 组合是否能承接这次请求。
/// </summary>
public sealed record AgentRunPreflightResult(
    AgentProfile Agent,
    AgentRunRequest Request,
    AgentProfileValidationResult ProfileValidation,
    AgentToolAccessReport ToolAccess,
    IReadOnlyList<SkillDefinition> AvailableSkills,
    IReadOnlyList<ToolDefinition> ModelVisibleTools,
    ModelRequestPreflightResult ModelPreflight,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool CanRun => ProfileValidation.IsValid && ModelPreflight.IsCompatible;
}

/// <summary>
/// 安全 Agent 运行结果；预检未通过时不会启动工作流、调用模型或执行工具。
/// </summary>
public sealed record AgentRunStartResult(
    AgentRunPreflightResult Preflight,
    AgentRunResult? Result = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool IsStarted => Preflight.CanRun && Result is not null;
}

/// <summary>
/// 审批恢复请求。
/// 当某个工具调用等待用户确认时，Host 用这个请求恢复工作流。
/// </summary>
/// <param name="SessionId">会话 id。</param>
/// <param name="ThreadId">等待恢复的线程 id。</param>
/// <param name="ApprovalId">审批 id。</param>
/// <param name="Decision">审批决策。</param>
/// <param name="Comment">可选审批备注。</param>
/// <param name="UserMessage">可选用户消息，恢复前追加到上下文。</param>
public sealed record ApprovalResumeRequest(
    string SessionId,
    string ThreadId,
    string ApprovalId,
    ApprovalDecisionKind Decision,
    string? Comment = null,
    MultimodalMessage? UserMessage = null)
{
    public AgentExecutionActivationFence? ExecutionAdmission { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackPolicy? VerificationFeedbackPolicy { get; init; }
}

/// <summary>
/// 一次运行返回结果。
/// </summary>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前线程状态。</param>
/// <param name="AssistantMessage">最新助手消息。</param>
/// <param name="ToolResults">本次运行产生的工具结果。</param>
/// <param name="PendingApproval">如果工作流暂停等待审批，这里会有值。</param>
/// <param name="Checkpoint">最新工作流快照。</param>
/// <param name="IsCompleted">是否已经完成。</param>
public sealed record AgentRunResult(
    SessionDescriptor Session,
    ConversationThread Thread,
    MultimodalMessage? AssistantMessage,
    IReadOnlyList<ToolResult> ToolResults,
    ApprovalRequest? PendingApproval,
    WorkflowCheckpoint? Checkpoint,
    bool IsCompleted)
{
    public ExternalInputRequest? PendingExternalInput { get; init; }

    /// <summary>
    /// Resolution produced for an explicit context request. Null means no context request was supplied.
    /// </summary>
    public ContextResolution? ContextResolution { get; init; }

    /// <summary>Typed non-success return reason for an opted-in continuity Run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GoalContinuityResult? GoalContinuity { get; init; }

    /// <summary>Projection of the checkpoint report, never a second persisted authority.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ExecutionStageHandoffReport? StageHandoff => Checkpoint?.StageHandoff;
}

/// <summary>
/// Agent 工作流运行时接口。
/// 这是 Kernel 的核心能力：运行用户请求，以及从审批点恢复执行。
/// </summary>
public interface IAgentWorkflowRuntime
{
    /// <summary>
    /// 运行一次用户请求，直到完成、失败或等待审批。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="request">运行请求。</param>
    /// <param name="progress">可选进度事件回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>运行结果。</returns>
    Task<AgentRunResult> RunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 从审批点恢复工作流。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="request">审批恢复请求。</param>
    /// <param name="progress">可选进度事件回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>恢复后的运行结果。</returns>
    Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Agent 编排器接口。
/// 目前它和 <see cref="IAgentWorkflowRuntime"/> 等价，作为 Host 依赖的稳定入口。
/// </summary>
public interface IAgentOrchestrator : IAgentWorkflowRuntime
{
}
