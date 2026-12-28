using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Providers.OpenAICompatibleEmbedding;

public sealed class OpenAiCompatibleEmbeddingGenerator : IEmbeddingGenerator
{
    private const string ProviderName = "OpenAICompatibleEmbedding";
    private const int MaxErrorBodyPreviewChars = 2_000;
    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenAiCompatibleEmbeddingGenerator> _logger;
    private readonly OpenAiCompatibleEmbeddingOptions _options;

    public OpenAiCompatibleEmbeddingGenerator(
        OpenAiCompatibleEmbeddingOptions options,
        HttpClient? httpClient = null,
        ILogger<OpenAiCompatibleEmbeddingGenerator>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _httpClient = httpClient ?? new HttpClient();
        _logger = logger ?? NullLogger<OpenAiCompatibleEmbeddingGenerator>.Instance;
    }

    public async Task<IReadOnlyList<float>> GenerateAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Embedding input cannot be empty.", nameof(text));
        }

        Dictionary<string, object?> payload = new()
        {
            ["model"] = _options.Model,
            ["input"] = text
        };

        using HttpRequestMessage request = new(HttpMethod.Post, _options.Endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };
        AddAuthentication(request);
        AddUserAgent(request);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.EffectiveTimeout);

        _logger.LogInformation(
            "Sending embedding request. Provider={Provider}, Model={Model}, Endpoint={Endpoint}, InputLength={InputLength}",
            ProviderName,
            _options.Model,
            _options.Endpoint,
            text.Length);

        using HttpResponseMessage response = await _httpClient.SendAsync(request, timeoutCts.Token);
        string body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"{ProviderName} embedding request failed. Model='{_options.Model}', StatusCode={(int)response.StatusCode}. Response='{Truncate(body)}'.",
                null,
                response.StatusCode);
        }

        try
        {
            IReadOnlyList<float> embedding = ParseEmbedding(body);
            _logger.LogInformation(
                "Embedding response parsed. Provider={Provider}, Model={Model}, Dimensions={Dimensions}",
                ProviderName,
                _options.Model,
                embedding.Count);
            return embedding;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"{ProviderName} embedding response could not be parsed as JSON. Model='{_options.Model}'.",
                exception);
        }
    }

    private void AddAuthentication(HttpRequestMessage request)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    private void AddUserAgent(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_options.UserAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        }
    }

    private IReadOnlyList<float> ParseEmbedding(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("data", out JsonElement dataElement))
        {
            throw new InvalidOperationException($"{ProviderName} embedding response is missing 'data'. Model='{_options.Model}'.");
        }

        if (dataElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"{ProviderName} embedding response 'data' must be an array. Model='{_options.Model}'.");
        }

        if (dataElement.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"{ProviderName} embedding response 'data' is empty. Model='{_options.Model}'.");
        }

        JsonElement first = dataElement[0];
        if (!first.TryGetProperty("embedding", out JsonElement embeddingElement))
        {
            throw new InvalidOperationException($"{ProviderName} embedding response data[0] is missing 'embedding'. Model='{_options.Model}'.");
        }

        if (embeddingElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"{ProviderName} embedding response data[0].embedding must be an array. Model='{_options.Model}'.");
        }

        if (embeddingElement.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"{ProviderName} embedding response data[0].embedding is empty. Model='{_options.Model}'.");
        }

        List<float> embedding = new(embeddingElement.GetArrayLength());
        foreach (JsonElement value in embeddingElement.EnumerateArray())
        {
            if (!value.TryGetSingle(out float number))
            {
                throw new InvalidOperationException($"{ProviderName} embedding response contains a non-numeric embedding value. Model='{_options.Model}'.");
            }

            embedding.Add(number);
        }

        return embedding;
    }

    private static string Truncate(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= MaxErrorBodyPreviewChars)
        {
            return value;
        }

        return value[..MaxErrorBodyPreviewChars] + "...";
    }
}
