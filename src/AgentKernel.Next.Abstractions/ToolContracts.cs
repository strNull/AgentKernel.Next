namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 工具风险等级。
/// Runtime 会根据风险等级决定是否需要进入确认流程。
/// </summary>
public enum ToolRiskLevel
{
    /// <summary>低风险，通常是只读查询或无副作用操作。</summary>
    Low = 0,

    /// <summary>中风险，可能访问外部资源或产生轻微副作用。</summary>
    Medium = 1,

    /// <summary>高风险，可能修改本地或远程状态，例如删除、移动、安装。</summary>
    High = 2,

    /// <summary>严重风险，可能造成破坏性、安全敏感或不可逆影响。</summary>
    Critical = 3
}

/// <summary>
/// Describes the kind of side effect a tool may produce.
/// </summary>
public enum ToolSideEffectKind
{
    None = 0,
    Read = 1,
    Execute = 2,
    Modify = 3,
    External = 4,
    Administrative = 5
}

/// <summary>
/// Standard failure category for tool execution.
/// </summary>
public enum ToolExecutionFailureKind
{
    None = 0,
    InvalidArguments = 1,
    PermissionDenied = 2,
    NotFound = 3,
    Timeout = 4,
    Cancelled = 5,
    ProcessFailed = 6,
    Unsupported = 7,
    Exception = 8
}

/// <summary>
/// Stable result codes used by tool execution results, audit records, and events.
/// </summary>
public static class ToolExecutionResultCodes
{
    public const string Succeeded = "tool.execution.succeeded";
    public const string InvalidArguments = "tool.execution.invalidArguments";
    public const string PermissionDenied = "tool.execution.permissionDenied";
    public const string NotFound = "tool.execution.notFound";
    public const string Timeout = "tool.execution.timeout";
    public const string Cancelled = "tool.execution.cancelled";
    public const string ProcessFailed = "tool.execution.processFailed";
    public const string Unsupported = "tool.execution.unsupported";
    public const string Exception = "tool.execution.exception";
    public const string ResultIdentityMismatch = "tool.execution.resultIdentityMismatch";
    public const string Failed = "tool.execution.failed";

    public static string FromResult(bool success, ToolExecutionFailureKind failureKind)
    {
        if (success)
        {
            return Succeeded;
        }

        return failureKind switch
        {
            ToolExecutionFailureKind.InvalidArguments => InvalidArguments,
            ToolExecutionFailureKind.PermissionDenied => PermissionDenied,
            ToolExecutionFailureKind.NotFound => NotFound,
            ToolExecutionFailureKind.Timeout => Timeout,
            ToolExecutionFailureKind.Cancelled => Cancelled,
            ToolExecutionFailureKind.ProcessFailed => ProcessFailed,
            ToolExecutionFailureKind.Unsupported => Unsupported,
            ToolExecutionFailureKind.Exception => Exception,
            _ => Failed
        };
    }
}

/// <summary>
/// 工具执行结果、事件和审计 metadata 字段名。
/// </summary>
public static class ToolExecutionMetadataKeys
{
    public const string ExecutionId = "toolExecutionId";
    public const string StartClaimId = "toolExecutionStartClaimId";
    public const string Lifecycle = "toolExecutionLifecycle";
    public const string EffectKnowledge = "toolEffectKnowledge";
    public const string Success = "success";
    public const string FailureKind = "failureKind";
    public const string ResultCode = "resultCode";
    public const string ValidationError = "validationError";
    public const string ArgumentName = "argumentName";
    public const string DurationMs = "durationMs";
    public const string StartedAtUtc = "startedAtUtc";
    public const string CompletedAtUtc = "completedAtUtc";
    public const string ExitCode = "exitCode";
    public const string OutputTruncated = "outputTruncated";
    public const string Timeout = "timeout";
    public const string SupportsCancellation = "supportsCancellation";
}

/// <summary>
/// Permission level granted to an Agent for a capability.
/// </summary>
public enum CapabilityPermission
{
    None = 0,
    Observe = 1,
    Read = 2,
    Execute = 3,
    Modify = 4,
    Admin = 5
}

/// <summary>
/// Matching rule used when comparing capability scopes.
/// </summary>
public enum CapabilityScopeMatchKind
{
    Exact = 0,
    Prefix = 1,
    Any = 2
}

/// <summary>
/// Generic resource scope used by capability grants and tool definitions.
/// </summary>
public sealed record CapabilityScope(
    string ScopeType,
    string Value,
    CapabilityScopeMatchKind MatchKind = CapabilityScopeMatchKind.Exact,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// A pluggable capability surface exposed to agents through tools and adapters.
/// </summary>
public sealed record CapabilityDefinition(
    string CapabilityId,
    string DisplayName,
    string Description,
    ToolRiskLevel RiskLevel,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Dependency declared by a capability pack.
/// </summary>
public sealed record CapabilityPackDependency(
    string PackId,
    string? MinimumVersion = null,
    bool Optional = false);

/// <summary>
/// A deployable capability pack that contributes capability definitions and tools.
/// </summary>
public sealed record CapabilityPackDefinition(
    string PackId,
    string DisplayName,
    string Description,
    IReadOnlyList<CapabilityDefinition> Capabilities,
    IReadOnlyList<ToolDefinition> Tools,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string Version = "1.0.0",
    IReadOnlyList<CapabilityPackDependency>? Dependencies = null,
    bool IsEnabled = true);

/// <summary>
/// Severity for capability pack diagnostics produced during loading and composition.
/// </summary>
public enum CapabilityPackDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Structured diagnostic emitted while loading or composing capability packs.
/// </summary>
public sealed record CapabilityPackDiagnostic(
    string Code,
    string Message,
    CapabilityPackDiagnosticSeverity Severity = CapabilityPackDiagnosticSeverity.Warning,
    string? PackId = null,
    string? CapabilityId = null,
    string? ToolId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Metadata keys used by capability pack diagnostics and composition records.
/// </summary>
public static class CapabilityPackMetadataKeys
{
    public const string DependencyPackId = "dependencyPackId";
}

/// <summary>
/// Aggregated health state for a loaded capability pack.
/// </summary>
public enum CapabilityPackHealthStatus
{
    Healthy = 0,
    Warning = 1,
    Error = 2,
    Disabled = 3
}

/// <summary>
/// Host-facing health summary for a capability pack.
/// </summary>
public sealed record CapabilityPackHealth(
    string PackId,
    string DisplayName,
    string Version,
    bool IsEnabled,
    int CapabilityCount,
    int ToolCount,
    CapabilityPackHealthStatus Status,
    IReadOnlyList<CapabilityPackDiagnostic> Diagnostics);

/// <summary>
/// Host-facing report for a capability pack.
/// It combines the loaded definition when available with health and diagnostics.
/// </summary>
public sealed record CapabilityPackReport(
    string PackId,
    CapabilityPackDefinition? Definition,
    CapabilityPackHealth Health,
    bool IsLoaded,
    IReadOnlyList<CapabilityDefinition> Capabilities,
    IReadOnlyList<ToolDefinition> Tools,
    IReadOnlyList<CapabilityPackDiagnostic> Diagnostics);

/// <summary>
/// Result produced by loading capability packs from a host-defined source.
/// </summary>
public sealed record CapabilityPackLoadResult(
    IReadOnlyList<CapabilityPackDefinition> Packs,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CapabilityPackDiagnostic>? Diagnostics = null,
    IReadOnlyList<CapabilityPackDefinition>? DisabledPacks = null);

/// <summary>
/// Loads capability packs before the host builds registries and tool catalogs.
/// </summary>
public interface ICapabilityPackLoader
{
    Task<CapabilityPackLoadResult> LoadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Registry of capability definitions available to the host or runtime.
/// </summary>
public interface ICapabilityRegistry
{
    IReadOnlyList<CapabilityDefinition> GetCapabilities();

    bool TryGetDefinition(string capabilityId, out CapabilityDefinition? definition);
}

/// <summary>
/// 工具定义。
/// 它描述“这个工具是什么”，但不负责执行工具。
/// </summary>
/// <param name="ToolId">工具唯一 id，模型规划工具调用时会引用它。</param>
/// <param name="DisplayName">展示名称，常用于 UI 和确认提示。</param>
/// <param name="Description">工具说明，帮助模型和用户理解它的用途。</param>
/// <param name="RiskLevel">风险等级，用于安全策略判断。</param>
/// <param name="RequiresConfirmation">是否无条件要求确认。</param>
/// <param name="Metadata">扩展信息，例如参数 schema、分类、Provider 名称等。</param>
/// <param name="ParametersJsonSchema">描述工具输入参数的 JSON Schema。</param>
/// <param name="CapabilityId">工具关联的能力标识。</param>
/// <param name="RequiredPermission">执行所需的能力权限。</param>
/// <param name="DefaultTimeoutSeconds">工具默认超时秒数。</param>
/// <param name="MaxOutputChars">工具输出的最大字符数。</param>
/// <param name="SupportsCancellation">工具是否支持响应取消请求。</param>
/// <param name="SideEffectKind">工具对外部资源产生的影响类型。</param>
/// <param name="IsDestructive">是否包含破坏性操作。</param>
/// <param name="RequiredScopes">工具所需的资源范围。</param>
public sealed record ToolDefinition(
    string ToolId,
    string DisplayName,
    string Description,
    ToolRiskLevel RiskLevel,
    bool RequiresConfirmation = false,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? ParametersJsonSchema = null,
    string? CapabilityId = null,
    CapabilityPermission RequiredPermission = CapabilityPermission.Execute,
    int? DefaultTimeoutSeconds = null,
    int? MaxOutputChars = null,
    bool SupportsCancellation = true,
    ToolSideEffectKind SideEffectKind = ToolSideEffectKind.Execute,
    bool IsDestructive = false,
    IReadOnlyList<CapabilityScope>? RequiredScopes = null);

/// <summary>
/// 工具风险因素类型。
/// 它用于 Host/UI 按类别展示“为什么这个工具有风险”。
/// </summary>
public enum ToolRiskFactorKind
{
    DeclaredRisk = 0,
    PolicyDecision = 1,
    Confirmation = 2,
    SideEffect = 3,
    Destructive = 4,
    Permission = 5,
    Scope = 6,
    Timeout = 7,
    Cancellation = 8,
    Capability = 9
}

/// <summary>
/// 工具风险解释使用的稳定原因代码。
/// </summary>
public static class ToolRiskFactorCodes
{
    public const string DeclaredRisk = "tool.risk.declaredRisk";
    public const string PolicyDenied = "tool.risk.policyDenied";
    public const string PolicyApprovalRequired = "tool.risk.policyApprovalRequired";
    public const string ConfirmationRequired = "tool.risk.confirmationRequired";
    public const string HasSideEffect = "tool.risk.hasSideEffect";
    public const string Destructive = "tool.risk.destructive";
    public const string RequiresPermission = "tool.risk.requiresPermission";
    public const string RequiresScope = "tool.risk.requiresScope";
    public const string HasTimeout = "tool.risk.hasTimeout";
    public const string NotCancellable = "tool.risk.notCancellable";
    public const string UsesCapability = "tool.risk.usesCapability";
}

/// <summary>
/// 单条工具风险因素。
/// </summary>
public sealed record ToolRiskFactor(
    string Code,
    ToolRiskFactorKind Kind,
    ToolRiskLevel RiskLevel,
    string Title,
    string Description,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 请求解释某个工具的风险。
/// 如果提供 Agent，Kernel 可以同时带上该 Agent 视角下的策略判断。
/// </summary>
public sealed record ToolRiskExplainRequest(
    string ToolId,
    AgentProfile? Agent = null,
    ToolCall? ToolCall = null,
    SessionDescriptor? Session = null,
    ConversationThread? Thread = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 面向 Host/UI/审计系统的工具风险摘要。
/// 它不负责做最终授权，只解释 ToolDefinition 与可选策略判断中已经存在的风险信息。
/// </summary>
public sealed record ToolRiskSummary(
    string ToolId,
    string DisplayName,
    string Description,
    ToolRiskLevel DeclaredRiskLevel,
    ToolRiskLevel EffectiveRiskLevel,
    bool IsAllowed,
    bool RequiresApproval,
    bool RequiresConfirmation,
    ToolSideEffectKind SideEffectKind,
    bool IsDestructive,
    CapabilityPermission RequiredPermission,
    string? CapabilityId,
    IReadOnlyList<CapabilityScope> RequiredScopes,
    IReadOnlyList<ToolRiskFactor> Factors,
    string? PolicyCode = null,
    string? PolicyReason = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 解释工具风险的可替换组件。
/// Host 可以替换它来定制文案、分级或 UI 分组，但不应在这里执行工具业务逻辑。
/// </summary>
public interface IToolRiskExplainer
{
    ToolRiskSummary Explain(
        ToolRiskExplainRequest request,
        ToolDefinition definition,
        ToolPolicyDecision? policyDecision = null);
}

/// <summary>
/// 一次工具调用请求。
/// 它通常由模型输出，Runtime 再根据工具目录和安全策略决定是否执行。
/// </summary>
/// <param name="CallId">本次调用 id，用于关联工具结果。</param>
/// <param name="ToolId">目标工具 id。</param>
/// <param name="ArgumentsJson">工具参数，当前用 JSON 字符串承载。</param>
/// <param name="Reasoning">模型给出的可选调用理由。</param>
public sealed record ToolCall(
    string CallId,
    string ToolId,
    string ArgumentsJson,
    string? Reasoning = null);

/// <summary>
/// 工具参数校验结果。
/// </summary>
public sealed record ToolArgumentValidationResult(
    bool IsValid,
    string? Error = null,
    string? Code = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static ToolArgumentValidationResult Valid() => new(true);

    public static ToolArgumentValidationResult Invalid(
        string error,
        string? code = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ToolArgumentValidationResult(
            false,
            error,
            code ?? ToolExecutionResultCodes.InvalidArguments,
            metadata);
    }
}

/// <summary>
/// 在工具执行器收到调用前，校验模型生成的工具参数。
/// </summary>
/// <summary>
/// 工具调用预检请求。
/// 预检只读取目录、策略和参数 schema，不执行工具。
/// </summary>
public sealed record ToolUsePreflightRequest(
    AgentProfile Agent,
    ToolCall ToolCall,
    SessionDescriptor? Session = null,
    ConversationThread? Thread = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 工具调用预检结果。
/// Host 可用它决定是否直接运行、提示审批、展示参数错误或拒绝原因。
/// </summary>
public sealed record ToolUsePreflightResult(
    ToolCall ToolCall,
    ToolDefinition? ToolDefinition,
    ToolPolicyDecision PolicyDecision,
    ToolArgumentValidationResult ArgumentValidation,
    ToolRiskSummary? RiskSummary = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// 当前预检结果是否允许无需审批地直接执行。
    /// </summary>
    public bool CanExecute =>
        ToolDefinition is not null &&
        PolicyDecision.IsAllowed &&
        !PolicyDecision.RequiresApproval &&
        ArgumentValidation.IsValid;
}

/// <summary>
/// Agent 工具访问报告请求。
/// 它用于评估当前 Agent 面对工具目录时，每个可见工具的策略状态和风险摘要。
/// </summary>
public sealed record AgentToolAccessReportRequest(
    AgentProfile Agent,
    bool IncludeDenied = true,
    bool IncludeRiskSummaries = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 单个工具在某个 Agent 视角下的访问状态。
/// </summary>
public sealed record AgentToolAccessReportItem(
    ToolDefinition ToolDefinition,
    ToolPolicyDecision PolicyDecision,
    ToolRiskSummary? RiskSummary = null)
{
    public bool IsAllowed => PolicyDecision.IsAllowed;

    public bool RequiresApproval => PolicyDecision.RequiresApproval;
}

/// <summary>
/// Agent 工具访问报告。
/// </summary>
public sealed record AgentToolAccessReport(
    AgentProfile Agent,
    IReadOnlyList<AgentToolAccessReportItem> Tools,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface IToolArgumentValidator
{
    ToolArgumentValidationResult Validate(
        ToolDefinition definition,
        ToolCall call);
}

/// <summary>
/// 工具执行上下文。
/// 执行器可以通过这里拿到当前会话、线程、Agent 和 Checkpoint。
/// </summary>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前任务线程。</param>
/// <param name="Agent">发起工具调用的 Agent。</param>
/// <param name="Checkpoint">当前最近的执行快照，可能为空。</param>
public sealed record ToolExecutionContext(
    SessionDescriptor Session,
    ConversationThread Thread,
    AgentProfile Agent,
    WorkflowCheckpoint? Checkpoint = null)
{
    /// <summary>Available only inside an explicitly registered trusted producer.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolEffectBoundary? EffectBoundary { get; internal init; }
}

/// <summary>
/// 工具执行结果。
/// Runtime 会把它转换为 Tool 消息，再喂回模型继续推理。
/// </summary>
/// <param name="CallId">对应的工具调用 id。</param>
/// <param name="ToolId">执行的工具 id。</param>
/// <param name="Success">是否执行成功。</param>
/// <param name="Output">成功输出或主要结果。</param>
/// <param name="Error">错误信息，失败时使用。</param>
/// <param name="Metadata">扩展信息，例如退出码、耗时、输出文件路径等。</param>
/// <param name="StartedAtUtc">工具开始执行的 UTC 时间。</param>
/// <param name="CompletedAtUtc">工具完成执行的 UTC 时间。</param>
/// <param name="ExitCode">进程工具的退出码。</param>
/// <param name="StandardOutput">工具的标准输出。</param>
/// <param name="StandardError">工具的标准错误输出。</param>
/// <param name="OutputTruncated">输出是否已截断。</param>
/// <param name="FailureKind">本次工具调用失败的分类。</param>
/// <param name="Artifacts">与本次调用关联的交付物。</param>
/// <param name="Code">供调用方分类处理的稳定代码。</param>
public sealed record ToolResult(
    string CallId,
    string ToolId,
    bool Success,
    string Output,
    string? Error = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    int? ExitCode = null,
    string? StandardOutput = null,
    string? StandardError = null,
    bool OutputTruncated = false,
    ToolExecutionFailureKind FailureKind = ToolExecutionFailureKind.None,
    IReadOnlyList<ToolExecutionArtifact>? Artifacts = null,
    string? Code = null)
{
    /// <summary>Opaque invocation-bound input; never deserialize authority from Tool output.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolEffectNotStartedReport? EffectNotStartedReport { get; init; }

    /// <summary>
    /// Optional one-turn model observation. This value is runtime-owned and is
    /// intentionally excluded from all serialization and durable projections.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public EphemeralToolObservation? EphemeralObservation { get; init; }

    public TimeSpan? Duration =>
        StartedAtUtc is null || CompletedAtUtc is null
            ? null
            : CompletedAtUtc.Value - StartedAtUtc.Value;
}

/// <summary>
/// Artifact produced by a tool execution.
/// </summary>
public sealed record ToolExecutionArtifact(
    string ArtifactId,
    string Kind,
    string Uri,
    string? DisplayName = null,
    string? MimeType = null,
    long? SizeBytes = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    ArtifactRef? ArtifactRef = null);

/// <summary>
/// Tool execution audit record.
/// </summary>
public sealed record ToolExecutionRecord(
    string RecordId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string? CapabilityId,
    string ToolId,
    string CallId,
    string ArgumentsJson,
    string? ApprovalId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    bool Success,
    string OutputPreview,
    string? Error = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    int? ExitCode = null,
    bool OutputTruncated = false,
    ToolExecutionFailureKind FailureKind = ToolExecutionFailureKind.None,
    IReadOnlyList<ToolExecutionArtifact>? Artifacts = null,
    string? Code = null);

/// <summary>
/// Query shape for tool execution audit records.
/// </summary>
public sealed record ToolExecutionAuditQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? CapabilityId = null,
    string? ToolId = null,
    bool? Success = null,
    ToolExecutionFailureKind? FailureKind = null,
    string? Code = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// 工具目录。
/// 负责告诉 Runtime 当前有哪些工具，以及某个 Agent 能看到哪些工具。
/// </summary>
public interface IToolCatalog
{
    /// <summary>
    /// 获取某个 Agent 可见的工具列表。
    /// </summary>
    /// <param name="agent">请求工具列表的 Agent。</param>
    /// <returns>可见工具定义列表。</returns>
    IReadOnlyList<ToolDefinition> GetAvailableTools(AgentProfile agent);

    /// <summary>
    /// 根据工具 id 查找工具定义。
    /// </summary>
    /// <param name="toolId">工具 id。</param>
    /// <param name="definition">如果找到，则输出工具定义。</param>
    /// <returns>找到返回 true，否则返回 false。</returns>
    bool TryGetDefinition(string toolId, out ToolDefinition? definition);
}

/// <summary>
/// 工具执行器。
/// 真正执行工具的逻辑在这里，Runtime 本身不直接操作文件、Shell 或外部系统。
/// </summary>
public interface IToolExecutor
{
    /// <summary>
    /// 执行一次工具调用。
    /// </summary>
    /// <param name="toolCall">模型规划出来的工具调用。</param>
    /// <param name="context">当前执行上下文。</param>
    /// <param name="cancellationToken">
    /// 取消令牌。
    /// 值得学习：长任务都应该传递 <c>CancellationToken</c>，这样 UI 关闭或用户取消时可以中断执行。
    /// </param>
    /// <returns>工具执行结果。</returns>
    Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Context passed through the tool execution pipeline.
/// </summary>
public sealed record ToolExecutionPipelineContext(
    ToolCall ToolCall,
    ToolDefinition ToolDefinition,
    ToolExecutionContext ExecutionContext,
    string? ApprovalId = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IProgress<OrchestrationEvent>? Progress = null)
{
    public string? ExecutionId { get; init; }

    public string? ApprovalContinuationClaimId { get; init; }
}

/// <summary>
/// Delegate representing the next step in a tool execution pipeline.
/// </summary>
public delegate Task<ToolResult> ToolExecutionDelegate(
    ToolExecutionPipelineContext context,
    CancellationToken cancellationToken);

/// <summary>
/// Middleware that can observe or wrap tool execution without owning tool business logic.
/// </summary>
public interface IToolExecutionMiddleware
{
    Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes a tool call through a composable middleware pipeline.
/// </summary>
public interface IToolExecutionPipeline
{
    Task<ToolResult> ExecuteAsync(
        ToolExecutionPipelineContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Records tool execution audit events.
/// </summary>
public interface IToolExecutionRecorder
{
    Task RecordAsync(
        ToolExecutionRecord record,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Stores and reads tool execution audit records.
/// </summary>
public interface IToolExecutionAuditStore : IToolExecutionRecorder
{
    Task<ToolExecutionRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ToolExecutionRecord>> QueryAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default);
}
