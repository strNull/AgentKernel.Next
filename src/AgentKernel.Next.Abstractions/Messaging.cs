namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 消息角色。
/// 用来标识一条消息是谁产生的，模型 Provider 会根据角色组织最终请求。
/// </summary>
public enum MessageRole
{
    /// <summary>系统消息，例如系统提示词、RAG 检索结果、运行时注入的上下文。</summary>
    System = 0,

    /// <summary>用户消息。</summary>
    User = 1,

    /// <summary>模型或 Agent 返回的助手消息。</summary>
    Assistant = 2,

    /// <summary>工具执行结果消息，会被重新喂给模型，让模型继续推理。</summary>
    Tool = 3
}

/// <summary>
/// 多模态消息中的一个内容片段。
/// 一条消息可以由多个片段组成，例如一段文本 + 一张图片 + 一个文件引用。
/// </summary>
/// <remarks>
/// 这里使用抽象 <c>record</c> 做基类，每个具体内容类型用不同的 <c>Kind</c> 区分。
/// 这种设计比只传 string 更适合未来支持图片、文件、截图、结构化数据。
/// </remarks>
/// <param name="Kind">内容类型标识，例如 text、image、file、structured。</param>
public abstract record MessagePart(string Kind);

/// <summary>
/// 文本内容片段。
/// </summary>
/// <param name="Text">纯文本内容。</param>
public sealed record TextMessagePart(string Text) : MessagePart("text");

/// <summary>
/// 图片内容片段。
/// </summary>
/// <param name="MimeType">图片 MIME 类型，例如 image/png、image/jpeg。</param>
/// <param name="Data">图片二进制数据。</param>
/// <param name="Name">可选图片名称，用于 UI 展示或调试。</param>
public sealed record ImageMessagePart(
    string MimeType,
    byte[] Data,
    string? Name = null) : MessagePart("image");

/// <summary>
/// Binary media content segment for modalities that are not directly interpreted by the model provider.
/// </summary>
public sealed record BinaryMessagePart(
    string MimeType,
    byte[] Data,
    string? Name = null,
    string? Description = null) : MessagePart("binary");

/// <summary>
/// 文件引用片段。
/// Kernel 只保存文件路径或外部存储引用，是否读取文件由具体工具或模型 Provider 决定。
/// </summary>
/// <param name="Path">本地路径或外部存储路径。</param>
/// <param name="Description">可选说明，例如“用户拖入的截图”。</param>
public sealed record FileReferenceMessagePart(
    string Path,
    string? Description = null) : MessagePart("file");

/// <summary>
/// Artifact reference content segment.
/// </summary>
public sealed record ArtifactMessagePart(
    ArtifactRef Artifact,
    string? Description = null) : MessagePart("artifact");

/// <summary>
/// 结构化数据片段。
/// 适合存放 JSON、XML、工具结构化结果等。
/// </summary>
/// <param name="MimeType">内容类型，例如 application/json。</param>
/// <param name="Content">序列化后的结构化内容。</param>
public sealed record StructuredDataMessagePart(
    string MimeType,
    string Content) : MessagePart("structured");

/// <summary>
/// 一条多模态消息。
/// 这是 AgentKernel.Next 里所有输入、输出、工具结果的统一消息模型。
/// </summary>
/// <remarks>
/// <c>IReadOnlyList&lt;MessagePart&gt;</c> 表示调用方不应该在消息创建后随意修改内容。
/// 这对工作流恢复和审计很重要，因为历史消息应该尽量不可变。
/// </remarks>
/// <param name="MessageId">消息唯一标识。</param>
/// <param name="Role">消息角色。</param>
/// <param name="Parts">消息内容片段集合。</param>
/// <param name="CreatedAtUtc">创建时间，统一使用 UTC。</param>
/// <param name="Name">可选名称，例如 Agent 名称或工具名称。</param>
/// <param name="ToolCallId">如果这条消息是工具结果，则保存对应工具调用 id。</param>
/// <param name="ToolCalls">此消息携带的工具请求。</param>
public sealed record MultimodalMessage(
    string MessageId,
    MessageRole Role,
    IReadOnlyList<MessagePart> Parts,
    DateTimeOffset CreatedAtUtc,
    string? Name = null,
    string? ToolCallId = null,
    IReadOnlyList<ToolCall>? ToolCalls = null)
{
    /// <summary>
    /// Optional private provider replay data, separate from visible message parts.
    /// Persist only through an explicit store codec. Context selection keeps this
    /// with its message; it must never restore excluded history or grant authority.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelProviderContinuation? ProviderContinuation { get; init; }

    /// <summary>
    /// 提取消息中的主要文本内容。
    /// </summary>
    /// <remarks>
    /// 这里使用 LINQ 的 <c>OfType&lt;TextMessagePart&gt;()</c>，只筛选文本片段。
    /// 这样即使消息里混有图片或文件，也不会影响文本提取。
    /// </remarks>
    /// <returns>所有文本片段按换行拼接后的字符串；如果没有文本片段则返回空字符串。</returns>
    public string GetPrimaryText()
    {
        return string.Join(
            Environment.NewLine,
            Parts.OfType<TextMessagePart>().Select(part => part.Text));
    }
}

/// <summary>
/// Metadata keys used when messages are projected into kernel events or timelines.
/// </summary>
public static class MessageMetadataKeys
{
    public const string Role = "role";
    public const string PartCount = "partCount";
    public const string ToolCallId = "toolCallId";
    public const string ToolCallCount = "toolCallCount";
}

/// <summary>
/// 常用消息工厂。
/// 用静态方法集中创建消息，避免运行时到处手写 MessageId、时间戳和 Parts。
/// </summary>
public static class MultimodalMessageFactory
{
    /// <summary>
    /// 创建纯文本消息。
    /// </summary>
    /// <param name="role">消息角色。</param>
    /// <param name="text">文本内容。</param>
    /// <param name="name">可选名称。</param>
    /// <param name="toolCallId">可选工具调用 id。</param>
    /// <returns>包含一个文本片段的新消息。</returns>
    /// <param name="toolCalls">需要附在消息上的工具请求。</param>
    public static MultimodalMessage Text(
        MessageRole role,
        string text,
        string? name = null,
        string? toolCallId = null,
        IReadOnlyList<ToolCall>? toolCalls = null)
    {
        return new MultimodalMessage(
            Guid.NewGuid().ToString("N"),
            role,
            new[] { new TextMessagePart(text) },
            DateTimeOffset.UtcNow,
            name,
            toolCallId,
            toolCalls);
    }

    /// <summary>
    /// Creates a message that references a kernel artifact.
    /// </summary>
    public static MultimodalMessage Artifact(
        MessageRole role,
        ArtifactRef artifact,
        string? description = null,
        string? name = null)
    {
        return new MultimodalMessage(
            Guid.NewGuid().ToString("N"),
            role,
            new[] { new ArtifactMessagePart(artifact, description) },
            DateTimeOffset.UtcNow,
            name);
    }

    /// <summary>
    /// 把工具执行结果转换成消息。
    /// 工具结果会进入对话历史，下一轮模型可以基于这个结果继续推理。
    /// </summary>
    /// <param name="result">工具执行结果。</param>
    /// <returns>角色为 Tool 的消息。</returns>
    public static MultimodalMessage ToolResult(ToolResult result)
    {
        string text = result.Success
            ? result.Output
            : $"Tool execution failed: {result.Error ?? result.Output}";

        List<MessagePart> parts = new()
        {
            new TextMessagePart(text)
        };

        if (result.Artifacts is not null)
        {
            foreach (ToolExecutionArtifact artifact in result.Artifacts)
            {
                ArtifactRef artifactRef = artifact.ArtifactRef ?? new ArtifactRef(
                    artifact.ArtifactId,
                    artifact.Uri,
                    artifact.Kind,
                    artifact.DisplayName,
                    artifact.MimeType,
                    artifact.SizeBytes);

                parts.Add(new ArtifactMessagePart(artifactRef, artifact.DisplayName));
            }
        }

        return new MultimodalMessage(
            Guid.NewGuid().ToString("N"),
            MessageRole.Tool,
            parts,
            DateTimeOffset.UtcNow,
            result.ToolId,
            result.CallId);
    }
}
