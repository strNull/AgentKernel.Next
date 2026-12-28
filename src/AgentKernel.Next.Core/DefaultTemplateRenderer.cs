using System.Globalization;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Kernel 默认 Prompt 模板渲染器。
/// </summary>
/// <remarks>
/// 它只支持简单的 <c>{variable}</c> 替换，刻意不引入完整脚本或表达式能力。
/// 这样默认实现足够安全、可预测；Host 需要更强模板语法时可以替换 <see cref="ITemplateRenderer"/>。
/// </remarks>
public sealed class DefaultTemplateRenderer : ITemplateRenderer
{
    public static readonly DefaultTemplateRenderer Instance = new();

    public Task<string> RenderAsync(
        PromptTemplateRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(request.Template) ||
            !request.Template.Contains('{', StringComparison.Ordinal))
        {
            return Task.FromResult(request.Template ?? string.Empty);
        }

        Dictionary<string, string> variables = BuildVariables(request);
        return Task.FromResult(Render(request.Template, variables));
    }

    private static Dictionary<string, string> BuildVariables(
        PromptTemplateRenderRequest request)
    {
        PromptTemplateContext context = request.Context;
        Dictionary<string, string> variables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["currentTimeUtc"] = (context.CurrentTimeUtc ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture),
            ["agent.id"] = context.Agent.AgentId,
            ["agent.name"] = context.Agent.DisplayName,
            ["agent.systemPrompt"] = context.Agent.SystemPrompt
        };

        AddMetadata(variables, "agent.metadata", context.Agent.Metadata);
        AddVariables(variables, context.Variables);
        AddVariables(variables, request.Variables);

        if (context.Session is not null)
        {
            variables["session.id"] = context.Session.SessionId;
            variables["session.agentId"] = context.Session.AgentId;
            variables["session.createdAtUtc"] = context.Session.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            AddMetadata(variables, "session.metadata", context.Session.Metadata);
        }

        if (context.Thread is not null)
        {
            variables["thread.id"] = context.Thread.ThreadId;
            variables["thread.sessionId"] = context.Thread.SessionId;
            variables["thread.agentId"] = context.Thread.AgentId;
            variables["thread.status"] = context.Thread.Status.ToString();
            variables["thread.createdAtUtc"] = context.Thread.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            variables["thread.updatedAtUtc"] = context.Thread.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            AddMetadata(variables, "thread.metadata", context.Thread.Metadata);
        }

        if (context.Skill is not null)
        {
            variables["skill.id"] = context.Skill.SkillId;
            variables["skill.name"] = context.Skill.Name;
            variables["skill.description"] = context.Skill.Description;
            AddMetadata(variables, "skill.metadata", context.Skill.Metadata);
        }

        if (context.RunRequest is not null)
        {
            variables["request.sessionId"] = context.RunRequest.SessionId;
            if (!string.IsNullOrWhiteSpace(context.RunRequest.ThreadId))
            {
                variables["request.threadId"] = context.RunRequest.ThreadId!;
            }

            AddMetadata(variables, "request.metadata", context.RunRequest.Metadata);
            AddMetadata(variables, "request.options.metadata", context.RunRequest.Options?.Metadata);
        }

        return variables;
    }

    private static void AddVariables(
        Dictionary<string, string> variables,
        IReadOnlyDictionary<string, string>? additionalVariables)
    {
        if (additionalVariables is null)
        {
            return;
        }

        foreach (KeyValuePair<string, string> item in additionalVariables)
        {
            variables[item.Key] = item.Value;
            variables[$"variables.{item.Key}"] = item.Value;
        }
    }

    private static void AddMetadata(
        Dictionary<string, string> variables,
        string prefix,
        IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            return;
        }

        foreach (KeyValuePair<string, string> item in metadata)
        {
            variables[$"{prefix}.{item.Key}"] = item.Value;
        }
    }

    private static string Render(
        string template,
        IReadOnlyDictionary<string, string> variables)
    {
        StringBuilder builder = new(template.Length);
        for (int index = 0; index < template.Length; index++)
        {
            char current = template[index];
            if (current != '{')
            {
                builder.Append(current);
                continue;
            }

            if (index + 1 < template.Length && template[index + 1] == '{')
            {
                builder.Append('{');
                index++;
                continue;
            }

            int endIndex = template.IndexOf('}', index + 1);
            if (endIndex < 0)
            {
                builder.Append(current);
                continue;
            }

            string name = template[(index + 1)..endIndex].Trim();
            if (name.Length > 0 && variables.TryGetValue(name, out string? value))
            {
                builder.Append(value);
            }
            else
            {
                builder.Append(template, index, endIndex - index + 1);
            }

            index = endIndex;
        }

        return builder.ToString();
    }
}
