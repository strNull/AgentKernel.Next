namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Agent 的运行策略。
/// 它不是“模型参数”，而是 Kernel 在执行过程中用来做安全控制和循环控制的规则集合。
/// </summary>
/// <remarks>
/// 这里使用 C# 的 <c>record</c>，适合表达不可变配置对象。
/// <c>record</c> 默认按值比较，并且很适合用 <c>with</c> 表达式复制后局部修改。
/// </remarks>
/// <param name="AllowToolCalls">
/// 是否允许该 Agent 调用工具。
/// 如果为 false，模型即使规划了工具调用，运行时也应该把它当作普通聊天处理或拒绝执行。
/// </param>
/// <param name="RequireConfirmationForHighRiskTools">
/// 高风险工具是否必须进入确认流程。
/// 这是宿主执行高风险工具前的重要开关，例如删除文件、执行脚本、修改系统配置等。
/// </param>
/// <param name="MaxToolIterations">
/// 单次任务中“模型 -> 工具 -> 模型”最多循环多少轮。
/// 这个值可以防止 ReAct 循环失控，避免模型不断调用工具导致死循环。
/// </param>
/// <param name="ConversationWindowSize">
/// 构建上下文时最多取最近多少条消息。
/// 这是短期记忆窗口，后续会和 RAG、长期记忆一起组成完整上下文。
/// </param>
/// <param name="ToolPolicyMetadata">工具策略扩展元数据。Kernel 不解释具体业务含义，供通用策略模块或 Host 扩展使用。</param>
public sealed record AgentExecutionPolicy(
    bool AllowToolCalls = true,
    bool RequireConfirmationForHighRiskTools = true,
    int MaxToolIterations = 6,
    int ConversationWindowSize = 48,
    IReadOnlyDictionary<string, string>? ToolPolicyMetadata = null);

/// <summary>
/// Metadata keys used when execution-policy settings are projected into runtime diagnostics.
/// </summary>
public static class AgentExecutionPolicyMetadataKeys
{
    public const string MaxToolIterations = "maxToolIterations";
}

/// <summary>
/// Grants an Agent permission to use a capability.
/// </summary>
public sealed record AgentCapabilityGrant(
    string CapabilityId,
    CapabilityPermission Permission,
    bool RequiresApproval = false,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IReadOnlyList<CapabilityScope>? Scopes = null);

/// <summary>
/// Agent 能力授权报告请求。
/// </summary>
public sealed record AgentCapabilityAccessReportRequest(
    AgentProfile Agent,
    bool IncludeUngranted = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 单个能力在某个 Agent 视角下的授权状态。
/// </summary>
public sealed record AgentCapabilityAccessReportItem(
    CapabilityDefinition Capability,
    IReadOnlyList<AgentCapabilityGrant> Grants,
    bool IsGranted,
    CapabilityPermission EffectivePermission,
    bool RequiresApproval,
    IReadOnlyList<CapabilityScope> EffectiveScopes);

/// <summary>
/// Agent 能力授权报告。
/// </summary>
public sealed record AgentCapabilityAccessReport(
    AgentProfile Agent,
    IReadOnlyList<AgentCapabilityAccessReportItem> Capabilities,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Agent 的身份定义。
/// 配置身份、指令、运行策略和可用能力。
/// </summary>
/// <remarks>
/// 这里同样使用 <c>record</c>，因为 AgentProfile 更偏配置数据，不应该在运行中被随意修改。
/// <c>AllowedToolIds</c> 和 <c>EnabledSkillIds</c> 使用可空集合，是为了表达两种状态：
/// null/空集合代表“不限制”，有值代表“只允许这些项”。
/// </remarks>
/// <param name="AgentId">Agent 的稳定唯一标识。</param>
/// <param name="DisplayName">展示名称，例如“小智”“军师”“执行者”。</param>
/// <param name="SystemPrompt">Agent 的系统提示词，用来定义角色、人设和行为边界。</param>
/// <param name="ExecutionPolicy">该 Agent 的运行策略和安全策略。</param>
/// <param name="AllowedToolIds">
/// 可使用的工具白名单。
/// 如果为 null 或空集合，表示不做工具层白名单限制。
/// </param>
/// <param name="EnabledSkillIds">
/// 启用的 Skill 白名单。
/// 如果为 null 或空集合，表示所有已加载 Skill 都可以提供给该 Agent。
/// </param>
/// <param name="Metadata">
/// 扩展元数据，例如头像、租户、记忆集合名称、产品侧标签等。
/// 字典允许宿主扩展元数据，避免频繁修改构造函数。
/// </param>
/// <param name="CapabilityGrants">该身份获得的能力授权与范围。</param>
public sealed record AgentProfile(
    string AgentId,
    string DisplayName,
    string SystemPrompt,
    AgentExecutionPolicy ExecutionPolicy,
    IReadOnlyList<string>? AllowedToolIds = null,
    IReadOnlyList<string>? EnabledSkillIds = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IReadOnlyList<AgentCapabilityGrant>? CapabilityGrants = null)
{
    /// <summary>
    /// Creates a simple Agent profile for quick-start scenarios.
    /// </summary>
    public static AgentProfile CreateBasic(
        string agentId,
        string displayName,
        string systemPrompt,
        AgentExecutionPolicy? executionPolicy = null,
        IReadOnlyList<string>? allowedToolIds = null,
        IReadOnlyList<string>? enabledSkillIds = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentProfile(
            agentId,
            displayName,
            systemPrompt,
            executionPolicy ?? new AgentExecutionPolicy(),
            allowedToolIds,
            enabledSkillIds,
            metadata,
            CapabilityGrants: null);
    }

    /// <summary>
    /// Creates an Agent profile with explicit capability grants for governed execution.
    /// </summary>
    public static AgentProfile CreateWithCapabilities(
        string agentId,
        string displayName,
        string systemPrompt,
        IReadOnlyList<AgentCapabilityGrant> capabilityGrants,
        AgentExecutionPolicy? executionPolicy = null,
        IReadOnlyList<string>? allowedToolIds = null,
        IReadOnlyList<string>? enabledSkillIds = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentProfile(
            agentId,
            displayName,
            systemPrompt,
            executionPolicy ?? new AgentExecutionPolicy(),
            allowedToolIds,
            enabledSkillIds,
            metadata,
            capabilityGrants);
    }
}

/// <summary>
/// Agent 配置校验问题严重级别。
/// </summary>
public enum AgentProfileValidationSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Agent 配置校验问题类型。
/// </summary>
public enum AgentProfileValidationIssueKind
{
    RequiredField = 0,
    ExecutionPolicy = 1,
    ToolAllowlist = 2,
    SkillAllowlist = 3,
    CapabilityGrant = 4,
    CapabilityScope = 5,
    PolicyDecision = 6
}

/// <summary>
/// Agent 配置校验使用的稳定问题代码。
/// </summary>
public static class AgentProfileValidationIssueCodes
{
    public const string AgentIdRequired = "agent.profile.agentIdRequired";
    public const string DisplayNameRequired = "agent.profile.displayNameRequired";
    public const string SystemPromptEmpty = "agent.profile.systemPromptEmpty";
    public const string MaxToolIterationsInvalid = "agent.profile.maxToolIterationsInvalid";
    public const string ConversationWindowSizeInvalid = "agent.profile.conversationWindowSizeInvalid";
    public const string ToolIdRequired = "agent.profile.toolIdRequired";
    public const string ToolNotFound = "agent.profile.toolNotFound";
    public const string DuplicateToolId = "agent.profile.duplicateToolId";
    public const string SkillIdRequired = "agent.profile.skillIdRequired";
    public const string SkillNotFound = "agent.profile.skillNotFound";
    public const string DuplicateSkillId = "agent.profile.duplicateSkillId";
    public const string CapabilityIdRequired = "agent.profile.capabilityIdRequired";
    public const string CapabilityNotFound = "agent.profile.capabilityNotFound";
    public const string DuplicateCapabilityGrant = "agent.profile.duplicateCapabilityGrant";
    public const string CapabilityPermissionNone = "agent.profile.capabilityPermissionNone";
    public const string ScopeTypeRequired = "agent.profile.scopeTypeRequired";
    public const string ScopeValueRequired = "agent.profile.scopeValueRequired";
    public const string ExplicitToolDeniedByPolicy = "agent.profile.explicitToolDeniedByPolicy";
}

/// <summary>
/// 单条 Agent 配置校验问题。
/// </summary>
public sealed record AgentProfileValidationIssue(
    string Code,
    AgentProfileValidationSeverity Severity,
    AgentProfileValidationIssueKind Kind,
    string Message,
    string? ToolId = null,
    string? CapabilityId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Agent 配置校验请求。
/// </summary>
public sealed record AgentProfileValidationRequest(
    AgentProfile Agent,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Agent 配置校验结果。
/// </summary>
public sealed record AgentProfileValidationResult(
    AgentProfile Agent,
    IReadOnlyList<AgentProfileValidationIssue> Issues)
{
    public bool IsValid => Issues.All(issue => issue.Severity != AgentProfileValidationSeverity.Error);
}

/// <summary>
/// Agent 综合配置报告请求。
/// </summary>
public sealed record AgentConfigurationReportRequest(
    AgentProfile Agent,
    bool IncludeUngrantedCapabilities = true,
    bool IncludeDeniedTools = true,
    bool IncludeRiskSummaries = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Agent 综合配置报告。
/// 它把 Profile 校验、能力授权、工具访问和可用 Skill 聚合给 Host 使用。
/// </summary>
public sealed record AgentConfigurationReport(
    AgentProfile Agent,
    AgentProfileValidationResult Validation,
    AgentCapabilityAccessReport CapabilityAccess,
    AgentToolAccessReport ToolAccess,
    IReadOnlyList<SkillDefinition> AvailableSkills,
    IReadOnlyDictionary<string, string>? Metadata = null,
    AgentSkillAccessReport? SkillAccess = null)
{
    public bool IsValid => Validation.IsValid;
}

/// <summary>
/// 可替换的 Agent 配置校验器。
/// 它只校验配置和目录一致性，不执行工具、不调用模型。
/// </summary>
public interface IAgentProfileValidator
{
    Task<AgentProfileValidationResult> ValidateAsync(
        AgentProfileValidationRequest request,
        IToolCatalog toolCatalog,
        ICapabilityRegistry capabilityRegistry,
        ISkillRegistry skillRegistry,
        IAgentPolicyEvaluator policyEvaluator,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 一次会话的描述信息。
/// Session 是比 Thread 更大的概念，一个 Session 下面可以有多条 Thread。
/// </summary>
/// <param name="SessionId">会话唯一标识，通常由 Host 传入，也可以由基础设施生成。</param>
/// <param name="AgentId">该会话绑定的 Agent。</param>
/// <param name="CreatedAtUtc">会话创建时间，统一使用 UTC 便于跨时区和服务端处理。</param>
/// <param name="Metadata">会话扩展信息，例如用户 id、设备 id、来源 Host 等。</param>
public sealed record SessionDescriptor(
    string SessionId,
    string AgentId,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Session query options for host-side conversation lists.
/// </summary>
/// <remarks>
/// The time range is matched against <see cref="SessionDescriptor.CreatedAtUtc"/>.
/// Per-thread activity ordering is exposed by <see cref="ConversationThreadQuery"/>.
/// </remarks>
/// <param name="AgentId">Optional agent id filter.</param>
/// <param name="FromUtc">Optional inclusive lower bound for session creation time.</param>
/// <param name="ToUtc">Optional inclusive upper bound for session creation time.</param>
/// <param name="Take">Maximum number of sessions to return.</param>
public sealed record SessionQuery(
    string? AgentId = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);
