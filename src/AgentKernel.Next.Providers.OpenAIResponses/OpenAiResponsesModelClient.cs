using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Providers.OpenAIResponses;

/// <summary>Stateless Responses adapter. Replay data is not a remote session or execution authority.</summary>
public sealed partial class OpenAiResponsesModelClient : IStreamingModelClient,
    IModelClientCapabilityProvider, IModelInputSnapshotProvider, IModelInputTokenEstimator, IDisposable,
    IControlledSingleSubmissionModelClient
{
    private const string ProviderName = "OpenAIResponses";
    private const string ProjectionVersion = "openai-responses-input-v1";
    private const string ContinuationFormat = "openai-responses-output-v1";
    private const int MaximumBodyBytes = 8 * 1024 * 1024;
    private readonly OpenAiResponsesModelOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _configurationFingerprint;

    public OpenAiResponsesModelClient(OpenAiResponsesModelOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ApiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ReasoningEffort);
        if (!options.Endpoint.IsAbsoluteUri || options.Endpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(options.Endpoint.UserInfo) || !string.IsNullOrEmpty(options.Endpoint.Query) ||
            !string.IsNullOrEmpty(options.Endpoint.Fragment))
            throw new ArgumentException("Responses requires an absolute HTTPS endpoint without embedded credentials or query.", nameof(options));
        if (options.MaxInputTokens is <= 0 || options.MaxOutputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Configured token limits must be positive.");
        _options = options;
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient is null;
        string configuration = JsonSerializer.Serialize(new
        {
            endpoint = options.Endpoint.AbsoluteUri, options.Model, options.ReasoningEffort,
            options.SupportsStreaming, options.SupportsToolCalling, options.SupportsVision,
            options.SupportsStructuredOutput, options.MaxInputTokens, options.MaxOutputTokens
        });
        // Bind opaque data to credentials as well as deployment settings without persisting a credential or key hash.
        _configurationFingerprint = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(options.ApiKey), Encoding.UTF8.GetBytes(configuration))).ToLowerInvariant();
    }

    public ModelClientCapabilities Capabilities => new(ProviderName, _options.Model,
        _options.SupportsStreaming, _options.SupportsToolCalling, _options.SupportsVision,
        _options.SupportsStructuredOutput, _options.MaxInputTokens, _options.MaxOutputTokens,
        _options.SupportsToolCalling ? ModelToolCallFormat.ProviderNative : ModelToolCallFormat.None,
        _options.SupportsVision ? ModelVisionInputFormat.ProviderNative : ModelVisionInputFormat.None,
        _options.SupportsStructuredOutput ? ModelStructuredOutputFormat.ProviderNative : ModelStructuredOutputFormat.None);

    // No verified tokenizer/framing mapping is bundled with this adapter.
    public ModelInputTokenEstimate? EstimateInputTokens(ModelCompletionRequest request)
    {
        ValidateAssistantResponseRequirement(request);
        return null;
    }

    public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request) => Prepare(request).Snapshot;

    public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        PreparedInput prepared = Prepare(request);
        using HttpRequestMessage message = CreateHttpRequest(prepared, stream: false);
        using HttpResponseMessage response = await _httpClient.SendAsync(message,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        string body = await ReadBoundedBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using JsonDocument document = ParseJson(body);
        return ParseCompletedResponse(document.RootElement, request, prepared);
    }

    private HttpRequestMessage CreateHttpRequest(PreparedInput prepared, bool stream)
    {
        // Streaming is transport, not model input. Both transports share the same semantic snapshot revision.
        Dictionary<string, object?> payload = new(prepared.Payload) { ["stream"] = stream };
        HttpRequestMessage message = new(HttpMethod.Post, _options.Endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
        message.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return message;
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        // Provider bodies may contain prompts, credentials or private reasoning. Never attach them to exceptions.
        if (!response.IsSuccessStatusCode)
            throw new ModelProviderException(ProviderName, "Responses request failed.", (int)response.StatusCode);
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumBodyBytes)
            throw Invalid("Response size exceeds the supported bound.");
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaximumBodyBytes)
                throw Invalid("Response size exceeds the supported bound.");
            buffer.Write(chunk, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static JsonDocument ParseJson(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaximumBodyBytes)
            throw Invalid("JSON size exceeds the supported bound.");
        try
        {
            JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            try { EnsureUniqueProperties(document.RootElement); return document; }
            catch { document.Dispose(); throw; }
        }
        catch (JsonException) { throw Invalid("Malformed Responses JSON."); }
    }

    private static ModelProviderException Invalid(string reason) => new(ProviderName, reason);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private sealed record PreparedInput(Dictionary<string, object?> Payload, ModelInputSnapshot Snapshot,
        IReadOnlyDictionary<string, string> AvailableToolNames);
}
