using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Skills;

/// <summary>
/// 基于文件系统的 Skill 注册表。
/// </summary>
/// <remarks>
/// 它会扫描指定目录下的 Markdown 文件，并把每个文件解析为一个 <see cref="SkillDefinition"/>。
/// 当前实现很轻量，只支持简单 front matter；未来可以扩展成完整的 Skill 包、版本管理和依赖声明。
/// </remarks>
public sealed class FileSystemSkillRegistry : ISkillRegistry
{
    private readonly string _skillsDirectory;

    /// <summary>
    /// 创建文件系统 Skill 注册表。
    /// </summary>
    /// <param name="skillsDirectory">Skill Markdown 文件所在目录。</param>
    public FileSystemSkillRegistry(string skillsDirectory)
    {
        _skillsDirectory = skillsDirectory;
    }

    /// <summary>
    /// 获取当前 Agent 可用的 Skills。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Skill 定义列表。</returns>
    public async Task<IReadOnlyList<SkillDefinition>> GetSkillsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_skillsDirectory))
        {
            return Array.Empty<SkillDefinition>();
        }

        List<SkillDefinition> skills = new();

        foreach (string path in Directory.EnumerateFiles(_skillsDirectory, "*.md", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 值得学习：File.ReadAllTextAsync 是异步读取，适合避免阻塞 UI 或服务线程。
            string content = await File.ReadAllTextAsync(path, cancellationToken);
            SkillDefinition definition = Parse(path, content);
            skills.Add(definition);
        }

        // 如果 Agent 没有限制 EnabledSkillIds，则返回全部加载到的 Skills。
        if (agent.EnabledSkillIds is null || agent.EnabledSkillIds.Count == 0)
        {
            return skills;
        }

        // 否则只返回 Agent 明确启用的 Skills。
        return skills
            .Where(skill => agent.EnabledSkillIds.Contains(skill.SkillId, StringComparer.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>
    /// 把 Markdown 文件内容解析成 SkillDefinition。
    /// </summary>
    /// <param name="path">Markdown 文件路径。</param>
    /// <param name="content">Markdown 文件内容。</param>
    /// <returns>解析出的 Skill 定义。</returns>
    private static SkillDefinition Parse(string path, string content)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        string skillId = fileName;
        string name = fileName;
        string description = $"Skill loaded from {Path.GetFileName(path)}.";
        string prompt = content.Trim();
        Dictionary<string, string>? metadata = null;

        // 简易 front matter 支持：
        // ---
        // id: my-skill
        // name: My Skill
        // description: ...
        // ---
        // prompt body
        if (content.StartsWith("---", StringComparison.Ordinal))
        {
            string[] segments = content.Split(
                new[] { $"{Environment.NewLine}---{Environment.NewLine}" },
                2,
                StringSplitOptions.None);

            if (segments.Length == 2)
            {
                string header = segments[0].Replace("---", string.Empty).Trim();
                prompt = segments[1].Trim();
                metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string line in header.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                {
                    int separatorIndex = line.IndexOf(':');
                    if (separatorIndex <= 0)
                    {
                        continue;
                    }

                    // 值得学习：这里用的是 C# 的范围运算符。
                    // line[..separatorIndex] 表示从开头截到冒号前；
                    // line[(separatorIndex + 1)..] 表示从冒号后一直截到末尾。
                    // 它比 Substring 更直观，也更不容易写错起止位置。
                    string key = line[..separatorIndex].Trim();
                    string value = line[(separatorIndex + 1)..].Trim();
                    metadata[key] = value;
                }

                if (metadata.TryGetValue("id", out string? parsedId) && !string.IsNullOrWhiteSpace(parsedId))
                {
                    skillId = parsedId;
                }

                if (metadata.TryGetValue("name", out string? parsedName) && !string.IsNullOrWhiteSpace(parsedName))
                {
                    name = parsedName;
                }

                if (metadata.TryGetValue("description", out string? parsedDescription) && !string.IsNullOrWhiteSpace(parsedDescription))
                {
                    description = parsedDescription;
                }
            }
        }

        return new SkillDefinition(skillId, name, description, prompt, Metadata: metadata);
    }
}
