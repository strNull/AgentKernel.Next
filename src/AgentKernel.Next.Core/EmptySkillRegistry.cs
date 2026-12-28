using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 空 Skill 注册表。
/// 当 Host 暂时没有配置 Skill 系统时，可以使用它让 Runtime 正常运行。
/// </summary>
public sealed class EmptySkillRegistry : ISkillRegistry
{
    /// <summary>
    /// 返回空 Skill 列表。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>空集合。</returns>
    public Task<IReadOnlyList<SkillDefinition>> GetSkillsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        // 值得学习：Array.Empty<T>() 会复用一个空数组实例，比 new T[0] 更高效。
        return Task.FromResult<IReadOnlyList<SkillDefinition>>(Array.Empty<SkillDefinition>());
    }
}
