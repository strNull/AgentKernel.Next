namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Prompt 模板渲染时可用的运行时上下文。
/// </summary>
/// <remarks>
/// Kernel 只提供通用上下文字段，不在这里引入特定业务概念。
/// Host 可以通过 <see cref="Variables"/> 或各对象的 Metadata 扩展自己的变量。
/// </remarks>
public sealed record PromptTemplateContext(
    AgentProfile Agent,
    SessionDescriptor? Session = null,
    ConversationThread? Thread = null,
    SkillDefinition? Skill = null,
    AgentRunRequest? RunRequest = null,
    IReadOnlyDictionary<string, string>? Variables = null,
    DateTimeOffset? CurrentTimeUtc = null);

/// <summary>
/// 单次 Prompt 模板渲染请求。
/// </summary>
public sealed record PromptTemplateRenderRequest(
    string Template,
    PromptTemplateContext Context,
    IReadOnlyDictionary<string, string>? Variables = null);

/// <summary>
/// Prompt 模板渲染器。
/// </summary>
/// <remarks>
/// 默认实现可以很轻量；复杂模板语法应通过替换这个接口扩展，而不是把业务模板引擎绑死在 Kernel 中。
/// </remarks>
public interface ITemplateRenderer
{
    Task<string> RenderAsync(
        PromptTemplateRenderRequest request,
        CancellationToken cancellationToken = default);
}
