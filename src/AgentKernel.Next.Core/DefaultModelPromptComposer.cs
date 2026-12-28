using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认模型系统提示词组合器。
/// </summary>
/// <remarks>
/// 它负责把 Agent system prompt、Kernel 通用工具指令、响应格式说明和已渲染 Skill 注入到 system message。
/// 具体模型 Provider 不再需要理解这些 Kernel 语义，只负责发送消息。
/// </remarks>
public sealed class DefaultModelPromptComposer : IModelPromptComposer
{
    public static readonly DefaultModelPromptComposer Instance = new();

    public Task<MultimodalMessage?> ComposeSystemMessageAsync(
        ModelPromptCompositionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        StringBuilder builder = new();
        if (!string.IsNullOrWhiteSpace(request.Agent.SystemPrompt))
        {
            builder.AppendLine(request.Agent.SystemPrompt);
            builder.AppendLine();
        }

        builder.AppendLine("You are running inside AgentKernel.Next.");
        builder.AppendLine("When tools are useful, you may call one or more of the provided tools with a JSON object as arguments for each call.");
        builder.AppendLine("Only group independent tool calls in the same response.");
        builder.AppendLine("If one tool call depends on another result, call it in a later response after receiving that result.");
        builder.AppendLine("If no tool is needed, answer directly.");
        builder.AppendLine("If the reserved tool 'kernel.request_external_input' is provided, call it only when required input cannot be obtained from the current context or available tools.");
        builder.AppendLine("That control tool must be the only tool call in its response, and its prompt must clearly tell the user what input is needed without exposing internal reasoning.");

        if (!string.IsNullOrWhiteSpace(request.ResponseFormat?.Instructions))
        {
            builder.AppendLine();
            builder.AppendLine("Response format instructions:");
            builder.AppendLine(request.ResponseFormat.Instructions);
        }

        if (request.Skills.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Available skills:");
            foreach (SkillDefinition skill in request.Skills)
            {
                builder.AppendLine($"# {skill.Name} ({skill.SkillId})");
                builder.AppendLine(skill.Description);
                builder.AppendLine(skill.PromptTemplate);
            }
        }

        string prompt = builder.ToString().TrimEnd();
        return Task.FromResult<MultimodalMessage?>(
            string.IsNullOrWhiteSpace(prompt)
                ? null
                : MultimodalMessageFactory.Text(MessageRole.System, prompt, "kernel"));
    }
}
