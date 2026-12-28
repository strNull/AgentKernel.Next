using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 静态工具目录。
/// 用一组固定的 <see cref="ToolDefinition"/> 构造工具目录，适合测试和启动时一次性注册工具的场景。
/// </summary>
public sealed class StaticToolCatalog : IToolCatalog
{
    private readonly IReadOnlyDictionary<string, ToolDefinition> _definitions;
    internal IEnumerable<ToolDefinition> Definitions => _definitions.Values;

    /// <summary>
    /// 创建静态工具目录。
    /// </summary>
    /// <param name="definitions">需要注册的工具定义。</param>
    public StaticToolCatalog(IEnumerable<ToolDefinition> definitions)
    {
        // 值得学习：ToDictionary 的第三个参数传入 StringComparer.OrdinalIgnoreCase，
        // 可以让 ToolId 查找不区分大小写，减少模型输出大小写不一致导致的问题。
        _definitions = definitions.ToDictionary(
            definition => definition.ToolId,
            definition => definition,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>合并已启用能力包提供的工具定义。</summary>
    /// <param name="packs">包含工具定义的能力包。</param>
    public static StaticToolCatalog FromCapabilityPacks(
        IEnumerable<CapabilityPackDefinition> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        return new StaticToolCatalog(
            packs
                .Where(pack => pack.IsEnabled)
                .SelectMany(pack => pack.Tools));
    }

    /// <summary>
    /// 获取指定 Agent 可见的工具。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <returns>工具定义列表。</returns>
    public IReadOnlyList<ToolDefinition> GetAvailableTools(AgentProfile agent)
    {
        // 如果 Agent 没有配置工具白名单，则默认返回全部工具。
        if (agent.AllowedToolIds is null || agent.AllowedToolIds.Count == 0)
        {
            return _definitions.Values.ToArray();
        }

        // 如果配置了白名单，只返回白名单中存在于目录里的工具。
        // 值得学习：这里用 TryGetValue 避免 KeyNotFoundException。
        return agent.AllowedToolIds
            .Select(toolId => _definitions.TryGetValue(toolId, out ToolDefinition? definition) ? definition : null)
            .Where(definition => definition is not null)
            .Cast<ToolDefinition>()
            .ToArray();
    }

    /// <summary>
    /// 根据工具 id 查找工具定义。
    /// </summary>
    /// <param name="toolId">工具 id。</param>
    /// <param name="definition">找到时输出工具定义。</param>
    /// <returns>找到返回 true，否则返回 false。</returns>
    public bool TryGetDefinition(string toolId, out ToolDefinition? definition)
    {
        return _definitions.TryGetValue(toolId, out definition);
    }
}
