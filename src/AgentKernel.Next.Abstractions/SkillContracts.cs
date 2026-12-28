namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 声明式 Skill 定义。
/// Skill 可以理解为一段可加载的能力说明、Prompt 模板或工具使用指南。
/// </summary>
/// <param name="SkillId">Skill 唯一 id。</param>
/// <param name="Name">展示名称。</param>
/// <param name="Description">Skill 简要说明。</param>
/// <param name="PromptTemplate">Skill 注入给模型的提示词模板。</param>
/// <param name="Tags">可选标签，便于分类和搜索。</param>
/// <param name="Metadata">扩展信息，例如版本、作者、适用工具等。</param>
public sealed record SkillDefinition(
    string SkillId,
    string Name,
    string Description,
    string PromptTemplate,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Agent Skill 访问报告请求。
/// </summary>
public sealed record AgentSkillAccessReportRequest(
    AgentProfile Agent,
    bool IncludeDisabled = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 单个 Skill 在某个 Agent 视角下的启用状态。
/// </summary>
public sealed record AgentSkillAccessReportItem(
    SkillDefinition Skill,
    bool IsEnabled,
    bool MatchedExplicitAllowlist);

/// <summary>
/// Agent Skill 访问报告。
/// </summary>
public sealed record AgentSkillAccessReport(
    AgentProfile Agent,
    IReadOnlyList<AgentSkillAccessReportItem> Skills,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Skill 注册表。
/// Runtime 在调用模型之前，会通过它获取当前 Agent 可用的 Skills。
/// </summary>
public interface ISkillRegistry
{
    /// <summary>
    /// 获取指定 Agent 可用的 Skill 列表。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Skill 定义列表。</returns>
    Task<IReadOnlyList<SkillDefinition>> GetSkillsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default);
}
