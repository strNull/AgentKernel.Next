namespace AgentKernel.Next.Providers.OpenAICompatibleEmbedding;

public sealed record OpenAiCompatibleEmbeddingOptions(
    Uri Endpoint,
    string ApiKey,
    string Model,
    TimeSpan? Timeout = null,
    string? UserAgent = null)
{
    public TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromSeconds(30);

    public static OpenAiCompatibleEmbeddingOptions FromEnvironment(string prefix = "AGENTKERNEL_EMBEDDING")
    {
        string endpoint = Environment.GetEnvironmentVariable($"{prefix}_ENDPOINT")
            ?? "https://api.openai.com/v1/embeddings";
        string? apiKey = Environment.GetEnvironmentVariable($"{prefix}_API_KEY");
        string? model = Environment.GetEnvironmentVariable($"{prefix}_MODEL")
            ?? Environment.GetEnvironmentVariable($"{prefix}_NAME");
        string? timeoutSeconds = Environment.GetEnvironmentVariable($"{prefix}_TIMEOUT_SECONDS");
        string? userAgent = Environment.GetEnvironmentVariable($"{prefix}_USER_AGENT");

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"{prefix}_API_KEY is required when using the OpenAI-compatible embedding provider.");
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"{prefix}_MODEL is required when using the OpenAI-compatible embedding provider.");
        }

        TimeSpan? timeout = string.IsNullOrWhiteSpace(timeoutSeconds)
            ? null
            : TimeSpan.FromSeconds(double.Parse(timeoutSeconds));

        return new OpenAiCompatibleEmbeddingOptions(
            new Uri(endpoint, UriKind.Absolute),
            apiKey,
            model,
            timeout,
            userAgent);
    }

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Endpoint);
        if (!Endpoint.IsAbsoluteUri)
        {
            throw new ArgumentException("Embedding endpoint must be an absolute URI.", nameof(Endpoint));
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new ArgumentException("Embedding API key is required.", nameof(ApiKey));
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            throw new ArgumentException("Embedding model is required.", nameof(Model));
        }

        if (EffectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Embedding timeout must be greater than zero.");
        }
    }
}
