namespace AgentKernel.Next.Providers.OpenAICompatible;

public sealed record OpenAiCompatibleModelOptions(
    Uri Endpoint,
    string Model,
    string ApiKey,
    string ApiKeyHeaderName = "Authorization",
    string ApiKeyPrefix = "Bearer",
    double Temperature = 0.2,
    bool SupportsStreaming = true,
    bool SupportsToolCalling = true,
    bool SupportsVision = true,
    bool SupportsStructuredOutput = false,
    int? MaxInputTokens = null,
    int? MaxOutputTokens = null,
    bool EnableAdvisoryUtf8ByteInputTokenHeuristic = false)
{
    /// <summary>
    /// Opts into the provider extension thinking.type=disabled. False omits the field and
    /// preserves the provider's default behavior; the Host must verify endpoint support.
    /// </summary>
    public bool DisableThinking { get; init; }

    public static OpenAiCompatibleModelOptions FromEnvironment(string prefix = "AGENTKERNEL_MODEL")
    {
        string endpoint = Environment.GetEnvironmentVariable($"{prefix}_ENDPOINT")
            ?? "https://api.openai.com/v1/chat/completions";
        string? model = Environment.GetEnvironmentVariable($"{prefix}_NAME");
        string? apiKey = Environment.GetEnvironmentVariable($"{prefix}_API_KEY");
        string headerName = Environment.GetEnvironmentVariable($"{prefix}_API_KEY_HEADER") ?? "Authorization";
        string apiKeyPrefix = Environment.GetEnvironmentVariable($"{prefix}_API_KEY_PREFIX") ?? "Bearer";
        bool supportsStreaming = GetOptionalBoolean($"{prefix}_SUPPORTS_STREAMING", true);
        bool supportsToolCalling = GetOptionalBoolean($"{prefix}_SUPPORTS_TOOL_CALLING", true);
        bool supportsVision = GetOptionalBoolean($"{prefix}_SUPPORTS_VISION", true);
        bool supportsStructuredOutput = GetOptionalBoolean($"{prefix}_SUPPORTS_STRUCTURED_OUTPUT", false);
        int? maxInputTokens = GetOptionalInt32($"{prefix}_MAX_INPUT_TOKENS");
        int? maxOutputTokens = GetOptionalInt32($"{prefix}_MAX_OUTPUT_TOKENS");
        bool enableAdvisoryUtf8ByteInputTokenHeuristic = GetOptionalBoolean(
            $"{prefix}_ENABLE_ADVISORY_UTF8_BYTE_INPUT_TOKEN_HEURISTIC",
            false);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"{prefix}_NAME is required when using the OpenAI-compatible provider.");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"{prefix}_API_KEY is required when using the OpenAI-compatible provider.");
        }

        return new OpenAiCompatibleModelOptions(
            new Uri(endpoint, UriKind.Absolute),
            model,
            apiKey,
            headerName,
            apiKeyPrefix,
            SupportsStreaming: supportsStreaming,
            SupportsToolCalling: supportsToolCalling,
            SupportsVision: supportsVision,
            SupportsStructuredOutput: supportsStructuredOutput,
            MaxInputTokens: maxInputTokens,
            MaxOutputTokens: maxOutputTokens,
            EnableAdvisoryUtf8ByteInputTokenHeuristic: enableAdvisoryUtf8ByteInputTokenHeuristic);
    }

    private static bool GetOptionalBoolean(string name, bool defaultValue)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? defaultValue
            : bool.Parse(value);
    }

    private static int? GetOptionalInt32(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? null
            : int.Parse(value);
    }
}
