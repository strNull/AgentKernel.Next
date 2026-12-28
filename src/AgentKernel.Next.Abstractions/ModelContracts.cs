namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 一次模型调用请求。
/// Runtime 会把会话、线程、Agent、上下文、技能、工具等信息全部组装好，再交给模型 Provider。
/// </summary>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前任务线程。</param>
/// <param name="Agent">当前 Agent 配置。</param>
/// <param name="Checkpoint">最近的工作流快照，可能为空。</param>
/// <param name="Messages">最终发送给模型的消息列表。</param>
/// <param name="MemoryContext">记忆流水线生成的完整上下文信封。</param>
/// <param name="Skills">当前 Agent 可用的 Skills。</param>
/// <param name="AvailableTools">当前 Agent 可用的工具定义。</param>
/// <param name="Iteration">当前模型-工具循环轮次。</param>
/// <param name="ResponseFormat">模型返回格式约束。</param>
public sealed record ModelCompletionRequest(
    SessionDescriptor Session,
    ConversationThread Thread,
    AgentProfile Agent,
    WorkflowCheckpoint? Checkpoint,
    IReadOnlyList<MultimodalMessage> Messages,
    MemoryContextEnvelope MemoryContext,
    IReadOnlyList<SkillDefinition> Skills,
    IReadOnlyList<ToolDefinition> AvailableTools,
    int Iteration,
    ModelResponseFormat? ResponseFormat = null)
{
    /// <summary>Provider-wire identity prepared for this exact request, when supported.</summary>
    public ModelInputSnapshot? InputSnapshot { get; init; }

    /// <summary>Active-context accounting prepared immediately before invocation.</summary>
    public ModelActiveContextSnapshot? ActiveContext { get; init; }

    /// <summary>
    /// Requires original provider call identities for protocol evidence. Adapters must reject
    /// missing/malformed identities instead of inventing them. Default preserves legacy behavior.
    /// </summary>
    public bool RequireProviderToolCallIds { get; init; }

    /// <summary>Required adapter evidence shape; unsupported/conflicting values must fail closed, not degrade.</summary>
    public ModelAssistantResponseRequirement AssistantResponseRequirement { get; init; }
}

/// <summary>
/// SingleCompleteTextV1 requires one completed assistant string, no refusal or calls, and no lossy
/// content extraction. It is non-streaming, with no tools, and Text/null or JsonObject response format.
/// JSON/schema semantics remain the caller's responsibility. Default preserves existing adapters.
/// </summary>
public enum ModelAssistantResponseRequirement { Default = 0, SingleCompleteTextV1 = 1 }

/// <summary>
/// Kernel 组合模型系统提示词时使用的输入。
/// </summary>
public sealed record ModelPromptCompositionRequest(
    AgentProfile Agent,
    SessionDescriptor Session,
    ConversationThread Thread,
    IReadOnlyList<SkillDefinition> Skills,
    ModelResponseFormat? ResponseFormat = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 组合模型可见系统提示词的组件。
/// </summary>
/// <remarks>
/// Provider 只应该负责协议转换；Agent system prompt、Skill 注入和响应格式说明应在 Kernel/Core 层完成。
/// </remarks>
public interface IModelPromptComposer
{
    Task<MultimodalMessage?> ComposeSystemMessageAsync(
        ModelPromptCompositionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kind of model response format requested by a host or runtime.
/// </summary>
public enum ModelResponseFormatKind
{
    Text = 0,
    JsonObject = 1,
    JsonSchema = 2
}

/// <summary>
/// Provider-neutral structured output request.
/// </summary>
/// <param name="Kind">Requested response format kind.</param>
/// <param name="Name">Schema name for provider-native JSON schema modes.</param>
/// <param name="JsonSchema">JSON schema payload when <see cref="Kind"/> is <see cref="ModelResponseFormatKind.JsonSchema"/>.</param>
/// <param name="Strict">Whether provider-native schema validation should be strict when supported.</param>
/// <param name="Instructions">Optional natural-language instruction to pair with the response format.</param>
/// <param name="MaxRepairAttempts">输出校验不通过时允许的最大修复次数。</param>
public sealed record ModelResponseFormat(
    ModelResponseFormatKind Kind,
    string? Name = null,
    string? JsonSchema = null,
    bool Strict = false,
    string? Instructions = null,
    int MaxRepairAttempts = 1)
{
    public static ModelResponseFormat Text(
        string? instructions = null,
        int maxRepairAttempts = 0)
    {
        return new ModelResponseFormat(
            ModelResponseFormatKind.Text,
            Instructions: instructions,
            MaxRepairAttempts: maxRepairAttempts);
    }

    public static ModelResponseFormat JsonObject(
        string? instructions = null,
        int maxRepairAttempts = 1)
    {
        return new ModelResponseFormat(
            ModelResponseFormatKind.JsonObject,
            Instructions: instructions,
            MaxRepairAttempts: maxRepairAttempts);
    }

    public static ModelResponseFormat ForJsonSchema(
        string name,
        string jsonSchema,
        bool strict = true,
        string? instructions = null,
        int maxRepairAttempts = 1)
    {
        return new ModelResponseFormat(
            ModelResponseFormatKind.JsonSchema,
            name,
            jsonSchema,
            strict,
            instructions,
            maxRepairAttempts);
    }
}

/// <summary>
/// Result of validating a model response against the requested response format.
/// </summary>
public sealed record ModelResponseValidationResult(
    bool IsValid,
    string? Error = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static ModelResponseValidationResult Valid(
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ModelResponseValidationResult(true, Metadata: metadata);
    }

    public static ModelResponseValidationResult Invalid(
        string error,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ModelResponseValidationResult(false, error, metadata);
    }
}

/// <summary>
/// Metadata keys used by model response validation and repair events.
/// </summary>
public static class ModelResponseValidationMetadataKeys
{
    public const string Skipped = "skipped";
    public const string Format = "format";
    public const string Validator = "validator";
    public const string RepairAttempt = "repairAttempt";
    public const string ValidationError = "validationError";
    public const string IsValid = "isValid";
}

/// <summary>
/// Validates provider responses against kernel-level response format requests.
/// </summary>
public interface IModelResponseValidator
{
    ModelResponseValidationResult Validate(
        ModelCompletionRequest request,
        ModelCompletionResponse response);
}

/// <summary>
/// 一次模型调用响应。
/// 模型可以只回复文本，也可以规划工具调用，也可以两者都有。
/// </summary>
/// <param name="AssistantMessage">模型生成的助手消息。</param>
/// <param name="ToolCalls">模型规划的工具调用列表。</param>
/// <param name="StopReason">可选停止原因，具体含义由模型 Provider 决定。</param>
public sealed record ModelCompletionResponse(
    MultimodalMessage? AssistantMessage,
    IReadOnlyList<ToolCall> ToolCalls,
    string? StopReason = null)
{
    /// <summary>
    /// Optional actual token counts reported for this successful Provider response.
    /// This is response-scoped observation, not an estimate or run-level cumulative total.
    /// </summary>
    public ModelProviderReportedTokenUsage? ProviderReportedUsage { get; init; }

    /// <summary>Provider-wire identity of the input that produced this response.</summary>
    public ModelInputSnapshot? InputSnapshot { get; init; }

    /// <summary>Active-context accounting used before this response was requested.</summary>
    public ModelActiveContextSnapshot? ActiveContext { get; init; }

    /// <summary>Logical executor invocation that produced this response, when invoked through the Kernel executor.</summary>
    public string? InvocationId { get; init; }

    /// <summary>Successful physical attempt within <see cref="InvocationId"/>, when known.</summary>
    public int? InvocationAttempt { get; init; }
}

/// <summary>
/// Provider-neutral description of the tool-call wire format used by a configured model client.
/// </summary>
public enum ModelToolCallFormat
{
    None = 0,
    OpenAiChatTools = 1,
    OpenAiLegacyFunctionCall = 2,
    ProviderNative = 3
}

/// <summary>
/// Provider-neutral description of the vision input format used by a configured model client.
/// </summary>
public enum ModelVisionInputFormat
{
    None = 0,
    OpenAiImageUrl = 1,
    InlineBase64 = 2,
    FileReference = 3,
    ProviderNative = 4
}

/// <summary>
/// Provider-neutral description of the structured-output wire format used by a configured model client.
/// </summary>
public enum ModelStructuredOutputFormat
{
    None = 0,
    OpenAiResponseFormat = 1,
    JsonMode = 2,
    ProviderNative = 3
}

/// <summary>
/// Describes the configured capabilities of a model client.
/// </summary>
/// <param name="ProviderName">Provider or adapter name, for example OpenAICompatible, Claude, or LocalDebug.</param>
/// <param name="ModelName">Configured model name.</param>
/// <param name="SupportsStreaming">Whether this configured client should be used for streaming output.</param>
/// <param name="SupportsToolCalling">Whether this configured client supports tool/function calling.</param>
/// <param name="SupportsVision">Whether this configured client supports image input.</param>
/// <param name="SupportsStructuredOutput">Whether this configured client supports provider-native structured output.</param>
/// <param name="MaxInputTokens">
/// Optional provider/model input allowance for one request; this is not a raw total context window.
/// </param>
/// <param name="MaxOutputTokens">
/// Optional provider/model output-generation limit; this is not a Runtime output reservation.
/// </param>
/// <param name="ToolCallFormat">Provider-neutral tool-call wire format.</param>
/// <param name="VisionInputFormat">Provider-neutral vision input wire format.</param>
/// <param name="StructuredOutputFormat">Provider-neutral structured-output wire format.</param>
/// <param name="Metadata">Optional provider-specific capability metadata.</param>
public sealed record ModelClientCapabilities(
    string ProviderName,
    string ModelName,
    bool SupportsStreaming = false,
    bool SupportsToolCalling = false,
    bool SupportsVision = false,
    bool SupportsStructuredOutput = false,
    int? MaxInputTokens = null,
    int? MaxOutputTokens = null,
    ModelToolCallFormat ToolCallFormat = ModelToolCallFormat.None,
    ModelVisionInputFormat VisionInputFormat = ModelVisionInputFormat.None,
    ModelStructuredOutputFormat StructuredOutputFormat = ModelStructuredOutputFormat.None,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Adapter guarantees SingleCompleteTextV1 when requested; not a claim of provider-native JSON/schema enforcement.</summary>
    public bool SupportsSingleCompleteTextResponseV1 { get; init; }
}

/// <summary>
/// 模型请求兼容性问题的稳定代码。
/// </summary>
public static class ModelRequestCompatibilityIssueCodes
{
    public const string VisionUnsupported = "model.vision.unsupported";
    public const string StructuredOutputUnsupported = "model.structured-output.unsupported";
    public const string ToolCallingUnsupported = "model.tool-calling.unsupported";
    public const string StreamingUnsupported = "model.streaming.unsupported";
    public const string EstimatedInputTokensExceeded = "model.input-tokens.estimated-limit-exceeded";
}

/// <summary>
/// Host 或 Runtime 在真正调用模型前使用的模型请求预检输入。
/// </summary>
/// <param name="Request">准备发送给模型的标准请求。</param>
/// <param name="RequireStreaming">调用方是否要求模型走流式输出。</param>
/// <param name="Metadata">调用方附加的诊断 metadata。</param>
public sealed record ModelRequestPreflightRequest(
    ModelCompletionRequest Request,
    bool RequireStreaming = false,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Optional provider/model-specific estimate for the fully assembled request.</summary>
    public ModelInputTokenEstimate? InputTokenEstimate { get; init; }

    /// <summary>
    /// Optional active-context evidence explicitly prepared for this preflight.
    /// It is not inferred from <see cref="ModelCompletionRequest.ActiveContext"/> because record copies
    /// may carry stale derived accounting after changing model-visible input.
    /// </summary>
    public ModelActiveContextSnapshot? ActiveContext { get; init; }
}

/// <summary>
/// 一条模型请求兼容性问题。
/// </summary>
public sealed record ModelRequestCompatibilityIssue(
    string Code,
    string Message,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 模型请求预检结果；只描述当前模型客户端能否承接这次请求，不执行模型调用。
/// </summary>
public sealed record ModelRequestPreflightResult(
    ModelClientCapabilities Capabilities,
    bool IsCompatible,
    bool HasVisionInput,
    bool RequiresStructuredOutput,
    bool RequiresToolCalling,
    bool RequiresStreaming,
    IReadOnlyList<ModelRequestCompatibilityIssue> Issues,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Configured capacity and estimated input consumption for this preflight.</summary>
    public ModelContextBudgetSnapshot? ContextBudget { get; init; }
}

/// <summary>
/// Optional model-client contract for hosts that need to inspect configured provider capabilities.
/// </summary>
public interface IModelClientCapabilityProvider
{
    ModelClientCapabilities Capabilities { get; }
}

/// <summary>
/// Cross-provider policy for invoking model clients.
/// </summary>
/// <param name="MaxAttempts">Maximum number of attempts, including the first call.</param>
/// <param name="AttemptTimeout">Optional timeout applied to each model attempt.</param>
/// <param name="InitialRetryDelay">Delay before the first retry.</param>
/// <param name="MaxRetryDelay">Maximum retry delay after backoff.</param>
/// <param name="BackoffMultiplier">Multiplier applied after each failed retryable attempt.</param>
/// <param name="RetryableStatusCodes">Provider HTTP status codes considered retryable.</param>
/// <param name="RecordTimeout">Maximum time spent on best-effort model invocation audit persistence.</param>
public sealed record ModelInvocationPolicy(
    int MaxAttempts = 1,
    TimeSpan? AttemptTimeout = null,
    TimeSpan? InitialRetryDelay = null,
    TimeSpan? MaxRetryDelay = null,
    double BackoffMultiplier = 2,
    IReadOnlySet<int>? RetryableStatusCodes = null,
    TimeSpan? RecordTimeout = null);

/// <summary>
/// Kind of model invocation being observed.
/// </summary>
public enum ModelInvocationKind
{
    Completion = 0,
    Streaming = 1
}

/// <summary>
/// 模型调用审计 metadata 字段名。
/// </summary>
public static class ModelInvocationMetadataKeys
{
    public const string ProviderName = "providerName";
    public const string ModelName = "modelName";
    public const string Kind = "kind";
    public const string Attempt = "attempt";
    public const string MaxAttempts = "maxAttempts";
    public const string Success = "success";
    public const string WillRetry = "willRetry";
    public const string StartedAtUtc = "startedAtUtc";
    public const string CompletedAtUtc = "completedAtUtc";
    public const string DurationMs = "durationMs";
    public const string MessageCount = "messageCount";
    public const string ToolCount = "toolCount";
    public const string ModelVisibleToolCount = "modelVisibleToolCount";
    public const string StreamEventCount = "streamEventCount";
    public const string StatusCode = "statusCode";
    public const string StopReason = "stopReason";
    public const string ErrorType = "errorType";
}

/// <summary>
/// 模型客户端能力 metadata 字段名。
/// </summary>
public static class ModelClientCapabilityMetadataKeys
{
    public const string SupportsStreaming = "supportsStreaming";
    public const string SupportsToolCalling = "supportsToolCalling";
    public const string SupportsVision = "supportsVision";
    public const string SupportsStructuredOutput = "supportsStructuredOutput";
    public const string ToolCallFormat = "toolCallFormat";
    public const string VisionInputFormat = "visionInputFormat";
    public const string StructuredOutputFormat = "structuredOutputFormat";
    public const string MaxInputTokens = "maxInputTokens";
    public const string MaxOutputTokens = "maxOutputTokens";
    public const string Endpoint = "endpoint";
}

/// <summary>
/// Audit/diagnostic record for a single model invocation attempt.
/// </summary>
public sealed record ModelInvocationRecord(
    string RecordId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string ProviderName,
    string ModelName,
    ModelInvocationKind Kind,
    int Attempt,
    int MaxAttempts,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    bool Success,
    bool WillRetry,
    int? StatusCode = null,
    string? ErrorType = null,
    string? ErrorMessage = null,
    string? StopReason = null,
    int MessageCount = 0,
    int ToolCount = 0,
    int StreamEventCount = 0,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public TimeSpan Duration => CompletedAtUtc - StartedAtUtc;

    /// <summary>
    /// Correlates all attempts that belong to one logical executor invocation.
    /// Null is reserved for records created before this additive contract existed.
    /// </summary>
    public string? InvocationId { get; init; }

    /// <summary>
    /// Provider-reported usage attributed to this attempt.
    /// Failed attempts remain unknown unless a future Provider can return trustworthy usage with its failure.
    /// </summary>
    public ModelProviderReportedTokenUsage? ProviderReportedUsage { get; init; }

    /// <summary>Provider-wire identity associated with this physical attempt.</summary>
    public ModelInputSnapshot? InputSnapshot { get; init; }

    /// <summary>Active-context accounting evaluated before this physical attempt.</summary>
    public ModelActiveContextSnapshot? ActiveContext { get; init; }
}

/// <summary>
/// Query shape for model invocation diagnostic records.
/// </summary>
public sealed record ModelInvocationAuditQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? ProviderName = null,
    string? ModelName = null,
    ModelInvocationKind? Kind = null,
    bool? Success = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// Writes model invocation diagnostic records.
/// </summary>
public interface IModelInvocationRecorder
{
    Task RecordAsync(
        ModelInvocationRecord record,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Queryable model invocation diagnostic store.
/// </summary>
public interface IModelInvocationAuditStore : IModelInvocationRecorder
{
    Task<ModelInvocationRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModelInvocationRecord>> QueryAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes model calls with cross-provider policies such as timeout and retry.
/// </summary>
public interface IModelInvocationExecutor
{
    Task<ModelCompletionResponse> CompleteAsync(
        IModelClient modelClient,
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
        IStreamingModelClient modelClient,
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Exception raised when a model provider returns an invalid or failed response.
/// </summary>
public sealed class ModelProviderException : Exception
{
    public ModelProviderException(
        string providerName,
        string message,
        int? statusCode = null,
        string? responseBody = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderName = providerName;
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public string ProviderName { get; }

    public int? StatusCode { get; }

    public string? ResponseBody { get; }
}

/// <summary>
/// 模型客户端接口。
/// 所有云端模型、本地模型、测试 Fake 模型都应该实现这个接口。
/// </summary>
public interface IModelClient
{
    /// <summary>
    /// 执行一次模型调用。
    /// </summary>
    /// <param name="request">模型请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模型响应。</returns>
    Task<ModelCompletionResponse> CompleteAsync(
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default);
}
