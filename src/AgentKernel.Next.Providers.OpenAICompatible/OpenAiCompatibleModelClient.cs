using System.Collections;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Providers.OpenAICompatible;

public sealed class OpenAiCompatibleModelClient :
    IStreamingModelClient,
    IModelClientCapabilityProvider,
    IModelInputTokenEstimator,
    IModelInputSnapshotProvider,
    IControlledSingleSubmissionModelClient
{
    private const string InputProjectionVersion = "openai-chat-completions-input-v1";
    private const string InputEstimatorName = "openai-compatible.utf8-byte-heuristic-v1";
    private const int ApproximateBytesPerToken = 4;
    private const string RuntimeObservationLinkageText =
        "Runtime-only observation produced by the preceding tool result.";

    private readonly OpenAiCompatibleModelOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenAiCompatibleModelClient> _logger;

    public OpenAiCompatibleModelClient(
        OpenAiCompatibleModelOptions options,
        HttpClient? httpClient = null,
        ILogger<OpenAiCompatibleModelClient>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _httpClient = httpClient ?? new HttpClient();
        _logger = logger ?? NullLogger<OpenAiCompatibleModelClient>.Instance;
    }

    public ModelClientCapabilities Capabilities => new(
        "OpenAICompatible",
        _options.Model,
        _options.SupportsStreaming,
        _options.SupportsToolCalling,
        _options.SupportsVision,
        _options.SupportsStructuredOutput,
        _options.MaxInputTokens,
        _options.MaxOutputTokens,
        _options.SupportsToolCalling ? ModelToolCallFormat.OpenAiChatTools : ModelToolCallFormat.None,
        _options.SupportsVision ? ModelVisionInputFormat.OpenAiImageUrl : ModelVisionInputFormat.None,
        _options.SupportsStructuredOutput ? ModelStructuredOutputFormat.OpenAiResponseFormat : ModelStructuredOutputFormat.None,
        new Dictionary<string, string>
        {
            [ModelClientCapabilityMetadataKeys.Endpoint] = _options.Endpoint.ToString()
        })
    {
        SupportsSingleCompleteTextResponseV1 = true
    };

    public async Task<ModelCompletionResponse> CompleteAsync(
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> toolNameMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?> payload = BuildPayload(request, toolNameMap, stream: false);
        ModelInputSnapshot inputSnapshot = CreateInputSnapshot(request, payload);
        int messageCount = ((List<Dictionary<string, object?>>)payload["messages"]!).Count;

        _logger.LogInformation(
            "Sending model completion request. Provider=OpenAICompatible, Model={Model}, Endpoint={Endpoint}, SessionId={SessionId}, ThreadId={ThreadId}, Iteration={Iteration}, MessageCount={MessageCount}, ToolCount={ToolCount}",
            _options.Model,
            _options.Endpoint,
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.Iteration,
            messageCount,
            request.AvailableTools.Count);

        using HttpRequestMessage httpRequest = new(HttpMethod.Post, _options.Endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };

        AddAuthentication(httpRequest);

        using HttpResponseMessage response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "Model completion request failed. Model={Model}, StatusCode={StatusCode}, BodyLength={BodyLength}",
                _options.Model,
                (int)response.StatusCode,
                body.Length);

            throw new ModelProviderException(
                "OpenAICompatible",
                $"Model request failed with HTTP {(int)response.StatusCode}.",
                (int)response.StatusCode,
                body);
        }

        if (TryExtractProviderError(body, out string? providerError))
        {
            throw new ModelProviderException(
                "OpenAICompatible",
                request.RequireProviderToolCallIds ||
                request.AssistantResponseRequirement == ModelAssistantResponseRequirement.SingleCompleteTextV1
                    ? "Decision provider reported an error." : $"Model request failed: {providerError}",
                responseBody: body);
        }

        ModelCompletionResponse completion;
        try
        {
            completion = ParseResponse(body, toolNameMap, request.RequireProviderToolCallIds,
                request.AssistantResponseRequirement);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ModelProviderException(
                "OpenAICompatible",
                "Model response could not be parsed as an OpenAI-compatible chat completion.",
                responseBody: body,
                innerException: exception);
        }
        _logger.LogInformation(
            "Model completion response parsed. Model={Model}, SessionId={SessionId}, ThreadId={ThreadId}, ToolCallCount={ToolCallCount}, StopReason={StopReason}, HasAssistantMessage={HasAssistantMessage}",
            _options.Model,
            request.Session.SessionId,
            request.Thread.ThreadId,
            completion.ToolCalls.Count,
            completion.StopReason,
            completion.AssistantMessage is not null);

        return completion with
        {
            InputSnapshot = inputSnapshot,
            ActiveContext = request.ActiveContext
        };
    }

    public ModelInputTokenEstimate? EstimateInputTokens(ModelCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CreateInputSnapshot(request).FullEstimate;
    }

    public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Dictionary<string, string> toolNameMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?> payload = BuildPayload(request, toolNameMap, stream: false);
        return CreateInputSnapshot(request, payload);
    }

    ModelInputSnapshot IControlledSingleSubmissionModelClient.CreateSingleSubmissionInputSnapshot(ModelCompletionRequest request)
    {
        ValidateSingleSubmission(request);
        return CreateInputSnapshot(request);
    }

    async Task<ModelCompletionResponse> IControlledSingleSubmissionModelClient.CompleteSingleSubmissionAsync(
        ModelCompletionRequest request, SingleSubmissionModelTransport transport, CancellationToken cancellationToken)
    {
        ValidateSingleSubmission(request);
        Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        var payload = BuildPayload(request, names, stream: false);
        var snapshot = CreateInputSnapshot(request, payload);
        using var message = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        AddAuthentication(message);
        using var response = await transport.SendAsync(message, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ModelProviderException("OpenAICompatible", "Single-submission request failed.", (int)response.StatusCode);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (TryExtractProviderError(body, out _))
            throw new ModelProviderException("OpenAICompatible", "Single-submission provider error.");
        try
        {
            return ParseResponse(body, names, false, ModelAssistantResponseRequirement.SingleCompleteTextV1)
                with { InputSnapshot = snapshot, ActiveContext = request.ActiveContext };
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new ModelProviderException("OpenAICompatible", "Single-submission response was invalid.");
        }
    }

    private static void ValidateSingleSubmission(ModelCompletionRequest request)
    {
        if (request.AvailableTools.Count != 0 ||
            request.AssistantResponseRequirement != ModelAssistantResponseRequirement.SingleCompleteTextV1 ||
            request.Messages.Any(x => x.ToolCalls is { Count: > 0 } || x.ToolCallId is not null || x.ProviderContinuation is not null))
            throw new InvalidOperationException("Invalid single-submission request.");
    }

    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
        ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> toolNameMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?> payload = BuildPayload(request, toolNameMap, stream: true);

        using HttpRequestMessage httpRequest = new(HttpMethod.Post, _options.Endpoint)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };

        AddAuthentication(httpRequest);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        string? finishReason = null;
        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new ModelProviderException(
                "OpenAICompatible",
                $"Model streaming request failed with HTTP {(int)response.StatusCode}.",
                (int)response.StatusCode,
                errorBody);
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using StreamReader reader = new(stream, Encoding.UTF8);
        // Some compatible servers terminate with a finish reason, others with [DONE].
        // EOF by itself is indistinguishable from a broken connection.
        var pending = new Dictionary<int, StreamingCall>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                if (string.IsNullOrWhiteSpace(finishReason))
                    throw new ModelProviderException("OpenAICompatible", "Model stream ended without a completion marker.");

                break;
            }

            if (string.IsNullOrWhiteSpace(line) ||
                !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string data = line["data:".Length..].Trim();
            if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (TryExtractProviderError(data, out string? providerError))
            {
                throw new ModelProviderException(
                    "OpenAICompatible",
                    $"Model streaming request failed: {providerError}",
                    responseBody: data);
            }

            IReadOnlyList<AgentStreamEvent> events;
            try
            {
                events = ParseStreamingChunk(data, request, toolNameMap, ref finishReason);
                foreach (var delta in events.Where(e => e.Kind == AgentStreamEventKind.ModelMessageDelta))
                {
                    var fields = delta.Metadata!;
                    if (!int.TryParse(fields.GetValueOrDefault(AgentStreamMetadataKeys.ToolCallIndex), out int index) || index < 0)
                        throw new JsonException("A tool delta requires a non-negative index.");
                    if (!pending.TryGetValue(index, out var call))
                        pending.Add(index, call = new StreamingCall());
                    call.Append(fields);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new ModelProviderException(
                    "OpenAICompatible",
                    "Model streaming chunk could not be parsed as an OpenAI-compatible chat completion delta.",
                    responseBody: data,
                    innerException: exception);
            }

            foreach (AgentStreamEvent @event in events)
            {
                yield return @event;
            }

        }

        cancellationToken.ThrowIfCancellationRequested();
        if (pending.Count > 0 || finishReason == "tool_calls")
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (finishReason != "tool_calls" || pending.Count == 0 ||
                pending.Any(pair => pair.Key >= pending.Count || !pair.Value.IsComplete(ids)))
                throw new ModelProviderException("OpenAICompatible", "Incomplete or ambiguous streamed tool batch.");
        }
        else if (finishReason is not (null or "stop" or "length" or "content_filter"))
        {
            throw new ModelProviderException("OpenAICompatible", "Unrecognized stream termination.");
        }

        yield return CreateStreamingCompletedEvent(request, finishReason, "Model stream completed at end of response.");
    }

    private sealed class StreamingCall
    {
        private readonly StringBuilder arguments = new();
        private string? id;
        private string? name;

        public void Append(IReadOnlyDictionary<string, string> fields)
        {
            if (fields.TryGetValue(OrchestrationEventMetadataKeys.CallId, out string? nextId))
            {
                if (id is not null && id != nextId) throw new JsonException("Tool call id changed.");
                id = nextId;
            }
            if (fields.TryGetValue(AgentStreamMetadataKeys.FunctionName, out string? function))
            {
                if (name is not null && name != function) throw new JsonException("Tool name changed.");
                name = function;
            }
            arguments.Append(fields.GetValueOrDefault(AgentStreamMetadataKeys.ArgumentsDelta));
        }

        public bool IsComplete(HashSet<string> ids)
        {
            if (id is null || !ids.Add(id) || name is null) return false;
            try
            {
                using var value = JsonDocument.Parse(arguments.ToString());
                return value.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException) { return false; }
        }
    }

    private static AgentStreamEvent CreateStreamingCompletedEvent(
        ModelCompletionRequest request,
        string? finishReason,
        string text)
    {
        return CreateStreamEvent(
            AgentStreamEventKind.Diagnostic,
            request,
            text,
            new Dictionary<string, string>
            {
                [AgentStreamMetadataKeys.Provider] = "OpenAICompatible",
                [AgentStreamMetadataKeys.StreamDone] = "true",
                [AgentStreamMetadataKeys.FinishReason] = finishReason ?? string.Empty
            });
    }

    private Dictionary<string, object?> BuildPayload(
        ModelCompletionRequest request,
        Dictionary<string, string> toolNameMap,
        bool stream)
    {
        ValidateAssistantResponseRequirement(request, stream);
        ValidateRequestCapabilities(request);
        List<Dictionary<string, object?>> tools = _options.SupportsToolCalling
            ? BuildTools(request.AvailableTools, toolNameMap)
            : [];
        List<Dictionary<string, object?>> messages = BuildMessages(request, toolNameMap);
        Dictionary<string, object?> payload = new()
        {
            ["model"] = _options.Model,
            ["temperature"] = _options.Temperature,
            ["messages"] = messages
        };

        if (_options.DisableThinking)
        {
            payload["thinking"] = new { type = "disabled" };
        }

        if (tools.Count > 0)
        {
            payload["tools"] = tools;
            payload["tool_choice"] = "auto";
        }

        if (stream)
        {
            payload["stream"] = true;
        }

        if (_options.MaxOutputTokens is > 0)
        {
            payload["max_tokens"] = _options.MaxOutputTokens.Value;
        }

        if (request.ResponseFormat is not null &&
            request.ResponseFormat.Kind != ModelResponseFormatKind.Text)
        {
            if (!_options.SupportsStructuredOutput)
            {
                throw new InvalidOperationException("The configured OpenAI-compatible model does not support provider-native structured output.");
            }

            payload["response_format"] = BuildResponseFormat(request.ResponseFormat);
        }

        return payload;
    }

    private ModelInputSnapshot CreateInputSnapshot(
        ModelCompletionRequest request,
        IReadOnlyDictionary<string, object?> payload)
    {
        List<ModelInputComponentSnapshot> components = new();

        if (payload.TryGetValue("tools", out object? toolsValue) &&
            toolsValue is IEnumerable tools)
        {
            int toolIndex = 0;
            foreach (object? tool in tools)
            {
                components.Add(CreateInputComponent(
                    $"tool:{toolIndex++}",
                    ModelInputComponentKind.Tool,
                    tool,
                    _options.EnableAdvisoryUtf8ByteInputTokenHeuristic));
            }
        }

        if (payload.TryGetValue("response_format", out object? responseFormat))
        {
            components.Add(CreateInputComponent(
                "response-format",
                ModelInputComponentKind.ResponseFormat,
                responseFormat,
                _options.EnableAdvisoryUtf8ByteInputTokenHeuristic));
        }

        if (payload.TryGetValue("messages", out object? messagesValue) &&
            messagesValue is IEnumerable messages)
        {
            int messageIndex = 0;
            foreach (object? message in messages)
            {
                components.Add(CreateInputComponent(
                    $"message:{messageIndex++}",
                    ModelInputComponentKind.Message,
                    message,
                    _options.EnableAdvisoryUtf8ByteInputTokenHeuristic));
            }
        }

        ModelInputTokenEstimate? fullEstimate =
            _options.EnableAdvisoryUtf8ByteInputTokenHeuristic &&
            components.All(component => component.Estimate is not null)
            ? EstimateSerializedValue(CreateTokenBearingProjection(payload), "full-provider-wire-input")
            : null;
        // This opt-in transport control changes request identity, not token-bearing input.
        // Keep the existing endpoint identity byte-for-byte when the extension is absent.
        string providerConfigurationFingerprint = payload.TryGetValue("thinking", out object? thinking)
            ? CreateSha256(JsonSerializer.Serialize(new
            {
                version = "openai-chat-thinking-control-v1", endpoint = _options.Endpoint.AbsoluteUri, thinking
            }))
            : CreateSha256(_options.Endpoint.AbsoluteUri);
        string revision = CreateRevision(providerConfigurationFingerprint, components);
        return new ModelInputSnapshot(
            "OpenAICompatible",
            _options.Model,
            InputProjectionVersion,
            revision,
            components,
            fullEstimate,
            request.Messages.LastOrDefault()?.MessageId,
            CreateSnapshotMetadata(fullEstimate))
        {
            ProviderConfigurationFingerprint = providerConfigurationFingerprint
        };
    }

    private static IReadOnlyDictionary<string, object?> CreateTokenBearingProjection(
        IReadOnlyDictionary<string, object?> payload)
    {
        Dictionary<string, object?> projection = new();
        if (payload.TryGetValue("tools", out object? tools))
        {
            projection["tools"] = tools;
        }

        if (payload.TryGetValue("response_format", out object? responseFormat))
        {
            projection["response_format"] = responseFormat;
        }

        projection["messages"] = payload["messages"];
        return projection;
    }

    private static ModelInputComponentSnapshot CreateInputComponent(
        string componentId,
        ModelInputComponentKind kind,
        object? value,
        bool enableAdvisoryEstimate)
    {
        string serialized = JsonSerializer.Serialize(value);
        ModelInputTokenEstimate? estimate =
            !enableAdvisoryEstimate || ContainsImagePayload(value)
                ? null
                : EstimateSerializedText(serialized, componentId);
        return new ModelInputComponentSnapshot(
            componentId,
            kind,
            CreateSha256(serialized),
            estimate)
        {
            EstimateRole = estimate is null
                ? ModelInputComponentEstimateRole.Unspecified
                : ModelInputComponentEstimateRole.Standalone
        };
    }

    private IReadOnlyDictionary<string, string> CreateSnapshotMetadata(
        ModelInputTokenEstimate? fullEstimate)
    {
        if (!_options.EnableAdvisoryUtf8ByteInputTokenHeuristic)
        {
            return new Dictionary<string, string>
            {
                ["projectionVersion"] = InputProjectionVersion,
                ["scope"] = "provider-wire-input",
                ["coverage"] = "identity-only",
                ["estimation"] = "disabled-by-default"
            };
        }

        return CreateEstimatorMetadata(
            "provider-wire-input",
            fullEstimate is null ? "partial-identity-only" : "text-tools-and-schema");
    }

    private static ModelInputTokenEstimate EstimateSerializedValue(
        object? value,
        string scope)
    {
        return EstimateSerializedText(JsonSerializer.Serialize(value), scope);
    }

    private static ModelInputTokenEstimate EstimateSerializedText(
        string serialized,
        string scope)
    {
        int byteCount = Encoding.UTF8.GetByteCount(serialized);
        int tokenCount = checked((byteCount + ApproximateBytesPerToken - 1) / ApproximateBytesPerToken);
        return new ModelInputTokenEstimate(
            tokenCount,
            InputEstimatorName,
            CreateEstimatorMetadata(scope, "text-tools-and-schema"))
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
    }

    private static IReadOnlyDictionary<string, string> CreateEstimatorMetadata(
        string scope,
        string coverage)
    {
        return new Dictionary<string, string>
        {
            ["method"] = "utf8-byte-heuristic",
            ["version"] = "1",
            ["bytesPerToken"] = ApproximateBytesPerToken.ToString(),
            ["projectionVersion"] = InputProjectionVersion,
            ["scope"] = scope,
            ["coverage"] = coverage,
            ["confidence"] = "low",
            ["uncertainty"] = "coarse-heuristic",
            ["enforcement"] = "advisory"
        };
    }

    private string CreateRevision(
        string providerConfigurationFingerprint,
        IReadOnlyList<ModelInputComponentSnapshot> components)
    {
        StringBuilder identity = new();
        AppendIdentityPart(identity, "OpenAICompatible");
        AppendIdentityPart(identity, providerConfigurationFingerprint);
        AppendIdentityPart(identity, _options.Model);
        AppendIdentityPart(identity, InputProjectionVersion);
        foreach (ModelInputComponentSnapshot component in components)
        {
            AppendIdentityPart(identity, component.Kind.ToString());
            AppendIdentityPart(identity, component.Fingerprint);
        }

        return CreateSha256(identity.ToString());
    }

    private static void AppendIdentityPart(StringBuilder builder, string value)
    {
        builder.Append(value.Length).Append(':').Append(value).Append('|');
    }

    private static string CreateSha256(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
    }

    private static bool ContainsImagePayload(object? value)
    {
        if (value is null || value is string || value is JsonElement)
        {
            return false;
        }

        if (value is IReadOnlyDictionary<string, object?> readOnlyDictionary)
        {
            if (readOnlyDictionary.TryGetValue("type", out object? type) &&
                string.Equals(type as string, "image_url", StringComparison.Ordinal))
            {
                return true;
            }

            return readOnlyDictionary.Values.Any(ContainsImagePayload);
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                if (ContainsImagePayload(entry.Value))
                {
                    return true;
                }
            }

            return false;
        }

        if (value is IEnumerable sequence)
        {
            foreach (object? item in sequence)
            {
                if (ContainsImagePayload(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void ValidateAssistantResponseRequirement(ModelCompletionRequest request, bool stream)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AssistantResponseRequirement == ModelAssistantResponseRequirement.Default)
            return;

        if (request.AssistantResponseRequirement != ModelAssistantResponseRequirement.SingleCompleteTextV1)
            throw new InvalidOperationException("The assistant response requirement is not supported.");

        if (stream || request.AvailableTools.Count != 0 || request.RequireProviderToolCallIds ||
            request.ResponseFormat is { Kind: not (ModelResponseFormatKind.Text or ModelResponseFormatKind.JsonObject) })
            throw new InvalidOperationException(
                "SingleCompleteTextV1 requires a non-streaming request without tools or tool identity requirements and with Text or JsonObject response format.");
    }

    private void ValidateRequestCapabilities(ModelCompletionRequest request)
    {
        if (_options.SupportsVision)
        {
            return;
        }

        bool containsImage = request.Messages
            .SelectMany(message => message.Parts)
            .Any(part => part is ImageMessagePart);
        if (containsImage)
        {
            throw new InvalidOperationException(
                "The configured OpenAI-compatible model does not support vision input.");
        }
    }

    private static object BuildResponseFormat(ModelResponseFormat responseFormat)
    {
        return responseFormat.Kind switch
        {
            ModelResponseFormatKind.JsonObject => new Dictionary<string, object?>
            {
                ["type"] = "json_object"
            },
            ModelResponseFormatKind.JsonSchema => BuildJsonSchemaResponseFormat(responseFormat),
            _ => new Dictionary<string, object?>
            {
                ["type"] = "text"
            }
        };
    }

    private static object BuildJsonSchemaResponseFormat(ModelResponseFormat responseFormat)
    {
        if (string.IsNullOrWhiteSpace(responseFormat.Name))
        {
            throw new InvalidOperationException("JSON schema response format requires a schema name.");
        }

        if (string.IsNullOrWhiteSpace(responseFormat.JsonSchema))
        {
            throw new InvalidOperationException("JSON schema response format requires a JSON schema payload.");
        }

        using JsonDocument schemaDocument = JsonDocument.Parse(responseFormat.JsonSchema);
        return new Dictionary<string, object?>
        {
            ["type"] = "json_schema",
            ["json_schema"] = new Dictionary<string, object?>
            {
                ["name"] = responseFormat.Name,
                ["schema"] = schemaDocument.RootElement.Clone(),
                ["strict"] = responseFormat.Strict
            }
        };
    }

    private void AddAuthentication(HttpRequestMessage request)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKeyHeaderName))
        {
            return;
        }

        if (_options.ApiKeyHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(_options.ApiKeyPrefix))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(_options.ApiKeyPrefix, _options.ApiKey);
            return;
        }

        string value = string.IsNullOrWhiteSpace(_options.ApiKeyPrefix)
            ? _options.ApiKey
            : $"{_options.ApiKeyPrefix} {_options.ApiKey}";

        request.Headers.TryAddWithoutValidation(_options.ApiKeyHeaderName, value);
    }

    private static List<Dictionary<string, object?>> BuildMessages(
        ModelCompletionRequest request,
        Dictionary<string, string> toolNameMap)
    {
        List<Dictionary<string, object?>> messages = new(request.Messages.Count);
        List<Dictionary<string, object?>> pendingRuntimeObservations = new();
        foreach (MultimodalMessage message in request.Messages)
        {
            if (message.Role != MessageRole.Tool && pendingRuntimeObservations.Count > 0)
            {
                messages.AddRange(pendingRuntimeObservations);
                pendingRuntimeObservations.Clear();
            }

            messages.Add(ConvertMessage(message, toolNameMap));

            Dictionary<string, object?>? runtimeObservation = ConvertRuntimeObservation(message);
            if (runtimeObservation is not null)
            {
                // Keep every result for one Assistant tool-call batch contiguous on the
                // provider wire. Runtime-only multimodal projections follow the complete
                // Tool result run and never split a multi-call protocol group.
                pendingRuntimeObservations.Add(runtimeObservation);
            }
        }

        messages.AddRange(pendingRuntimeObservations);

        return messages;
    }

    private static Dictionary<string, object?>? ConvertRuntimeObservation(MultimodalMessage message)
    {
        if (message.Role != MessageRole.Tool)
        {
            return null;
        }

        MessagePart[] observationParts = message.Parts
            .Where(part => part is ImageMessagePart or BinaryMessagePart)
            .ToArray();
        if (observationParts.Length == 0)
        {
            return null;
        }

        MessagePart[] contentParts = new MessagePart[observationParts.Length + 1];
        contentParts[0] = new TextMessagePart(RuntimeObservationLinkageText);
        observationParts.CopyTo(contentParts, 1);
        MultimodalMessage runtimeObservation = new(
            $"{message.MessageId}-runtime-observation",
            MessageRole.User,
            contentParts,
            message.CreatedAtUtc);

        return new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = BuildContent(runtimeObservation)
        };
    }

    private static Dictionary<string, object?> ConvertMessage(
        MultimodalMessage message,
        Dictionary<string, string> toolNameMap)
    {
        if (message.Role == MessageRole.Tool)
        {
            if (string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                throw new InvalidOperationException("Tool messages require a tool call id for OpenAI-compatible chat completions.");
            }

            return new Dictionary<string, object?>
            {
                ["role"] = "tool",
                ["tool_call_id"] = message.ToolCallId,
                ["content"] = message.GetPrimaryText()
            };
        }

        string role = message.Role switch
        {
            MessageRole.User => "user",
            MessageRole.Assistant => "assistant",
            MessageRole.System => "system",
            _ => "user"
        };

        Dictionary<string, object?> converted = new()
        {
            ["role"] = role,
            ["content"] = BuildContent(message)
        };

        if (message.Role == MessageRole.Assistant && message.ToolCalls?.Count > 0)
        {
            converted["tool_calls"] = BuildAssistantToolCalls(message.ToolCalls, toolNameMap);
        }

        return converted;
    }

    private static List<Dictionary<string, object?>> BuildAssistantToolCalls(
        IReadOnlyList<ToolCall> toolCalls,
        Dictionary<string, string> toolNameMap)
    {
        List<Dictionary<string, object?>> result = new();
        foreach (ToolCall toolCall in toolCalls)
        {
            string functionName = ToFunctionName(toolCall.ToolId);
            toolNameMap.TryAdd(functionName, toolCall.ToolId);

            result.Add(new Dictionary<string, object?>
            {
                ["id"] = toolCall.CallId,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = functionName,
                    ["arguments"] = toolCall.ArgumentsJson
                }
            });
        }

        return result;
    }

    private static object BuildContent(MultimodalMessage message)
    {
        if (message.Parts.Count == 1 && message.Parts[0] is TextMessagePart textOnly)
        {
            return textOnly.Text;
        }

        List<Dictionary<string, object?>> content = new();
        foreach (MessagePart part in message.Parts)
        {
            switch (part)
            {
                case TextMessagePart text:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = text.Text
                    });
                    break;

                case ImageMessagePart image:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new Dictionary<string, object?>
                        {
                            ["url"] = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data)}"
                        }
                    });
                    break;

                case BinaryMessagePart binary:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = $"Binary attachment: name={binary.Name}; mime={binary.MimeType}; bytes={binary.Data.Length}; description={binary.Description}".Trim()
                    });
                    break;

                case FileReferenceMessagePart file:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = $"File reference: {file.Path} {file.Description}".Trim()
                    });
                    break;

                case ArtifactMessagePart artifact:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = BuildArtifactReferenceText(artifact)
                    });
                    break;

                case StructuredDataMessagePart structured:
                    content.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = $"Structured data ({structured.MimeType}): {structured.Content}"
                    });
                    break;
            }
        }

        return content;
    }

    private static string BuildArtifactReferenceText(ArtifactMessagePart part)
    {
        ArtifactRef artifact = part.Artifact;
        string prefix = string.IsNullOrWhiteSpace(part.Description)
            ? "Artifact reference"
            : $"Artifact reference ({part.Description})";

        return $"{prefix}: id={artifact.ArtifactId}; uri={artifact.Uri}; kind={artifact.Kind}; mime={artifact.MimeType}; name={artifact.DisplayName}".Trim();
    }

    private static List<Dictionary<string, object?>> BuildTools(
        IReadOnlyList<ToolDefinition> tools,
        Dictionary<string, string> toolNameMap)
    {
        List<Dictionary<string, object?>> result = new();
        foreach (ToolDefinition tool in tools)
        {
            string functionName = ToFunctionName(tool.ToolId);
            toolNameMap[functionName] = tool.ToolId;
            object parameters = BuildToolParameters(tool);

            result.Add(new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = functionName,
                    ["description"] = $"{tool.Description} ToolId={tool.ToolId}. Risk={tool.RiskLevel}.",
                    ["parameters"] = parameters
                }
            });
        }

        return result;
    }

    private static object BuildToolParameters(ToolDefinition tool)
    {
        if (string.IsNullOrWhiteSpace(tool.ParametersJsonSchema))
        {
            return new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["additionalProperties"] = true,
                ["properties"] = new Dictionary<string, object?>()
            };
        }

        using JsonDocument document = JsonDocument.Parse(tool.ParametersJsonSchema);
        return document.RootElement.Clone();
    }

    private static IReadOnlyList<AgentStreamEvent> ParseStreamingChunk(
        string data,
        ModelCompletionRequest request,
        IReadOnlyDictionary<string, string> toolNameMap,
        ref string? finishReason)
    {
        using JsonDocument document = JsonDocument.Parse(data);
        JsonElement root = document.RootElement;
        ValidateStrictResponseProperties(root);
        if (!root.TryGetProperty("choices", out JsonElement choicesElement) ||
            choicesElement.ValueKind != JsonValueKind.Array ||
            choicesElement.GetArrayLength() == 0)
        {
            return Array.Empty<AgentStreamEvent>();
        }

        if (finishReason is not null || choicesElement.GetArrayLength() != 1)
            throw new JsonException("Expected exactly one active stream choice.");

        List<AgentStreamEvent> events = new();
        foreach (JsonElement choice in choicesElement.EnumerateArray())
        {
            if (choice.TryGetProperty("index", out var choiceIndex) && choiceIndex.GetInt32() != 0)
                throw new JsonException("Unexpected stream choice index.");
            if (choice.TryGetProperty("finish_reason", out JsonElement finishElement) &&
                finishElement.ValueKind == JsonValueKind.String)
            {
                finishReason = finishElement.GetString();
            }

            if (!choice.TryGetProperty("delta", out JsonElement delta) ||
                delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (delta.TryGetProperty("content", out JsonElement contentElement) &&
                contentElement.ValueKind == JsonValueKind.String)
            {
                string? token = contentElement.GetString();
                if (!string.IsNullOrEmpty(token))
                {
                    events.Add(CreateStreamEvent(
                        AgentStreamEventKind.ModelToken,
                        request,
                        token,
                        new Dictionary<string, string>
                        {
                            [AgentStreamMetadataKeys.Provider] = "OpenAICompatible",
                            [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.Content
                        }));
                }
            }

            if (delta.TryGetProperty("function_call", out var legacy) && legacy.ValueKind != JsonValueKind.Null)
                throw new JsonException("Legacy function calls cannot be streamed safely.");
            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                throw new JsonException("Invalid streamed tool collection.");
            if (delta.TryGetProperty("tool_calls", out JsonElement toolCallsElement) &&
                toolCallsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement toolCallElement in toolCallsElement.EnumerateArray())
                {
                    if (toolCallElement.TryGetProperty("type", out var kind) && kind.GetString() != "function")
                        throw new JsonException("Unexpected tool type.");
                    if (toolCallElement.TryGetProperty("function", out var fn) &&
                        fn.TryGetProperty("arguments", out var args) && args.ValueKind != JsonValueKind.String)
                        throw new JsonException("Invalid argument delta.");
                    events.Add(CreateStreamEvent(
                        AgentStreamEventKind.ModelMessageDelta,
                        request,
                        BuildToolCallDeltaText(toolCallElement),
                        BuildToolCallDeltaMetadata(toolCallElement, toolNameMap)));
                }
            }
        }

        return events;
    }

    private static string BuildToolCallDeltaText(JsonElement toolCallElement)
    {
        if (toolCallElement.TryGetProperty("function", out JsonElement functionElement) &&
            functionElement.TryGetProperty("arguments", out JsonElement argumentsElement) &&
            argumentsElement.ValueKind == JsonValueKind.String)
        {
            return argumentsElement.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static IReadOnlyDictionary<string, string> BuildToolCallDeltaMetadata(
        JsonElement toolCallElement,
        IReadOnlyDictionary<string, string> toolNameMap)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentStreamMetadataKeys.Provider] = "OpenAICompatible",
            [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.ToolCall
        };

        if (toolCallElement.TryGetProperty("index", out JsonElement indexElement) &&
            indexElement.TryGetInt32(out int index))
        {
            metadata[AgentStreamMetadataKeys.ToolCallIndex] = index.ToString();
        }

        if (toolCallElement.TryGetProperty("id", out JsonElement idElement) &&
            idElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(idElement.GetString()))
        {
            metadata[OrchestrationEventMetadataKeys.CallId] = idElement.GetString()!;
        }

        if (toolCallElement.TryGetProperty("function", out JsonElement functionElement))
        {
            if (functionElement.TryGetProperty("name", out JsonElement nameElement) &&
                nameElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nameElement.GetString()))
            {
                string rawName = nameElement.GetString()!;
                metadata[AgentStreamMetadataKeys.FunctionName] = rawName;
                metadata[OrchestrationEventMetadataKeys.ToolId] = toolNameMap.TryGetValue(rawName, out string? toolId)
                    ? toolId
                    : rawName;
            }

            if (functionElement.TryGetProperty("arguments", out JsonElement argumentsElement) &&
                argumentsElement.ValueKind == JsonValueKind.String)
            {
                metadata[AgentStreamMetadataKeys.ArgumentsDelta] = argumentsElement.GetString() ?? string.Empty;
            }
        }

        return metadata;
    }

    private static AgentStreamEvent CreateStreamEvent(
        AgentStreamEventKind kind,
        ModelCompletionRequest request,
        string? text,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentStreamEvent(
            Guid.NewGuid().ToString("N"),
            kind,
            DateTimeOffset.UtcNow,
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.Agent.AgentId,
            text,
            Metadata: metadata);
    }

    private static ModelCompletionResponse ParseResponse(
        string body,
        IReadOnlyDictionary<string, string> toolNameMap,
        bool requireProviderToolCallIds = false,
        ModelAssistantResponseRequirement assistantResponseRequirement = ModelAssistantResponseRequirement.Default)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        bool singleCompleteText = assistantResponseRequirement == ModelAssistantResponseRequirement.SingleCompleteTextV1;
        if (requireProviderToolCallIds || singleCompleteText) ValidateStrictResponseProperties(root);
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out JsonElement choicesElement) ||
            choicesElement.ValueKind != JsonValueKind.Array ||
            choicesElement.GetArrayLength() == 0)
        {
            throw new JsonException("The response does not contain a non-empty choices array.");
        }

        if (singleCompleteText && choicesElement.GetArrayLength() != 1)
            throw new JsonException("decision.provider.multiple_choices");

        JsonElement choice = choicesElement[0];
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("message", out JsonElement message) ||
            message.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The first response choice does not contain an assistant message object.");
        }

        if (singleCompleteText)
            return ParseSingleCompleteTextResponse(root, choice, message);

        // Decision carriers have their own strict interpreter, which needs the raw
        // termination reason. For ordinary calls reject the entire malformed batch
        // before any valid prefix could be passed to the execution pipeline.
        if (!requireProviderToolCallIds && message.TryGetProperty("tool_calls", out var ordinaryCalls)
            && ordinaryCalls.ValueKind != JsonValueKind.Null)
        {
            if (ordinaryCalls.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected a tool call array.");
            if (ordinaryCalls.GetArrayLength() > 0)
            {
                ValidateStrictResponseProperties(root);
                if (choicesElement.GetArrayLength() != 1 || TryGetString(choice, "finish_reason") != "tool_calls" ||
                    TryGetString(message, "role") != "assistant" ||
                    (message.TryGetProperty("function_call", out var legacy) && legacy.ValueKind != JsonValueKind.Null))
                    throw new JsonException("Ambiguous assistant tool response.");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var call in ordinaryCalls.EnumerateArray())
                {
                    // Legacy clients may omit the id of a single ordinary call.
                    // A batch or a strict decision still requires provider identities.
                    if (call.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Invalid tool call.");
                    if ((ordinaryCalls.GetArrayLength() != 1 || call.TryGetProperty("id", out _)) &&
                        (TryGetString(call, "id") is not { } id || string.IsNullOrWhiteSpace(id) || !ids.Add(id)))
                        throw new JsonException("Invalid tool call identity.");
                    if (TryGetString(call, "type") != "function" ||
                        !call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object ||
                        string.IsNullOrWhiteSpace(TryGetString(function, "name")) ||
                        !function.TryGetProperty("arguments", out var raw) || raw.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
                        throw new JsonException("An ordinary tool call is incomplete.");
                    using var arguments = JsonDocument.Parse(ExtractToolArguments(function));
                    if (arguments.RootElement.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Tool arguments must be a JSON object.");
                }
            }
        }
        if (!requireProviderToolCallIds && TryGetString(choice, "finish_reason") == "tool_calls" &&
            (!message.TryGetProperty("tool_calls", out var batch) || batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() == 0))
            throw new JsonException("Missing tool batch.");

        List<ToolCall> toolCalls = new();
        if (requireProviderToolCallIds && (TryGetString(message, "role") != "assistant" ||
            (message.TryGetProperty("function_call", out JsonElement legacyCall) && legacyCall.ValueKind != JsonValueKind.Null)))
            throw new JsonException("decision.provider.unsupported_message_shape");
        if (requireProviderToolCallIds && message.TryGetProperty("tool_calls", out JsonElement strictCalls) &&
            strictCalls.ValueKind != JsonValueKind.Array && strictCalls.ValueKind != JsonValueKind.Null)
            throw new JsonException("decision.provider.invalid_tool_calls");
        if (message.TryGetProperty("tool_calls", out JsonElement callsElement) &&
            callsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement callElement in callsElement.EnumerateArray())
            {
                if (callElement.ValueKind != JsonValueKind.Object)
                {
                    if (requireProviderToolCallIds) throw new JsonException("decision.provider.invalid_tool_call");
                    continue;
                }

                string? providerCallId = TryGetString(callElement, "id");
                if (requireProviderToolCallIds && (string.IsNullOrWhiteSpace(providerCallId) ||
                    toolCalls.Any(existing => existing.CallId == providerCallId) || TryGetString(callElement, "type") != "function"))
                    throw new JsonException("decision.provider.invalid_call_identity");
                string callId = providerCallId ?? Guid.NewGuid().ToString("N");

                if (!callElement.TryGetProperty("function", out JsonElement functionElement) ||
                    functionElement.ValueKind != JsonValueKind.Object)
                {
                    if (requireProviderToolCallIds) throw new JsonException("decision.provider.invalid_tool_function");
                    continue;
                }

                string? rawName = TryGetString(functionElement, "name");
                if (requireProviderToolCallIds && (!functionElement.TryGetProperty("arguments", out JsonElement strictArguments) ||
                    strictArguments.ValueKind != JsonValueKind.String))
                    throw new JsonException("decision.provider.invalid_tool_arguments");
                string arguments = ExtractToolArguments(functionElement);

                if (string.IsNullOrWhiteSpace(rawName))
                {
                    if (requireProviderToolCallIds) throw new JsonException("decision.provider.invalid_tool_name");
                    continue;
                }

                string toolId = toolNameMap.TryGetValue(rawName, out string? mappedToolId)
                    ? mappedToolId
                    : rawName;

                toolCalls.Add(new ToolCall(callId, toolId, arguments));
            }
        }
        else if (message.TryGetProperty("function_call", out JsonElement functionCallElement) &&
                 functionCallElement.ValueKind == JsonValueKind.Object)
        {
            if (requireProviderToolCallIds) throw new JsonException("decision.provider.legacy_call_identity_unavailable");
            string? rawName = TryGetString(functionCallElement, "name");
            string arguments = ExtractToolArguments(functionCallElement);

            if (!string.IsNullOrWhiteSpace(rawName))
            {
                string toolId = toolNameMap.TryGetValue(rawName, out string? mappedToolId)
                    ? mappedToolId
                    : rawName;

                toolCalls.Add(new ToolCall(Guid.NewGuid().ToString("N"), toolId, arguments));
            }
        }

        string? content = ExtractContentText(message);
        MultimodalMessage? assistantMessage = string.IsNullOrWhiteSpace(content) && toolCalls.Count == 0
            ? null
            : MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                content ?? string.Empty,
                toolCalls: toolCalls.Count == 0 ? null : toolCalls);

        string? stopReason = TryGetString(choice, "finish_reason");
        if (requireProviderToolCallIds && stopReason is not (null or "stop" or "tool_calls" or "length" or "content_filter"))
            stopReason = "unknown";

        return new ModelCompletionResponse(assistantMessage, toolCalls, stopReason)
        {
            ProviderReportedUsage = ParseProviderReportedUsage(root)
        };
    }

    private static ModelCompletionResponse ParseSingleCompleteTextResponse(
        JsonElement root, JsonElement choice, JsonElement message)
    {
        // Preserve the complete carrier string. ExtractContentText intentionally supports lossy
        // legacy shapes and must not provide evidence for this opt-in response contract.
        if (TryGetString(message, "role") != "assistant" ||
            !message.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.String ||
            TryGetString(choice, "finish_reason") != "stop" ||
            (message.TryGetProperty("refusal", out JsonElement refusal) && refusal.ValueKind != JsonValueKind.Null) ||
            message.TryGetProperty("tool_call_id", out _) ||
            (message.TryGetProperty("function_call", out JsonElement legacyCall) && legacyCall.ValueKind != JsonValueKind.Null) ||
            (message.TryGetProperty("tool_calls", out JsonElement calls) && calls.ValueKind != JsonValueKind.Null &&
                (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() != 0)))
            throw new JsonException("decision.provider.single_complete_text_required");

        return new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, content.GetString()!), [], "stop")
        {
            ProviderReportedUsage = ParseProviderReportedUsage(root)
        };
    }

    private static void ValidateStrictResponseProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("decision.provider.duplicate_property");
                ValidateStrictResponseProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in value.EnumerateArray()) ValidateStrictResponseProperties(item);
    }

    private static ModelProviderReportedTokenUsage? ParseProviderReportedUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) ||
            usage.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long? inputTokens = ReadOptionalTokenCount(usage, "prompt_tokens", "input_tokens");
        long? cachedInputTokens = ReadOptionalTokenCount(
                usage,
                "prompt_tokens_details.cached_tokens",
                "input_tokens_details.cached_tokens");
        long? cacheWriteInputTokens = ReadOptionalTokenCount(
                usage,
                "prompt_tokens_details.cache_write_tokens",
                "input_tokens_details.cache_write_tokens");
        long? outputTokens = ReadOptionalTokenCount(usage, "completion_tokens", "output_tokens");
        long? reasoningTokens = ReadOptionalTokenCount(
                usage,
                "completion_tokens_details.reasoning_tokens",
                "output_tokens_details.reasoning_tokens");
        long? totalTokens = ReadOptionalTokenCount(usage, "total_tokens");

        if (inputTokens is null &&
            cachedInputTokens is null &&
            cacheWriteInputTokens is null &&
            outputTokens is null &&
            reasoningTokens is null &&
            totalTokens is null)
        {
            return null;
        }

        return new ModelProviderReportedTokenUsage(
            inputTokens,
            cachedInputTokens,
            cacheWriteInputTokens,
            outputTokens,
            reasoningTokens,
            totalTokens);
    }

    private static long? ReadOptionalTokenCount(
        JsonElement root,
        params string[] paths)
    {
        long? tokenCount = null;
        foreach (string path in paths)
        {
            if (!TryGetPropertyPath(root, path, out JsonElement value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt64(out long parsed) ||
                parsed < 0)
            {
                return null;
            }

            if (tokenCount is not null && tokenCount.Value != parsed)
            {
                return null;
            }

            tokenCount = parsed;
        }

        return tokenCount;
    }

    private static bool TryGetPropertyPath(
        JsonElement root,
        string path,
        out JsonElement value)
    {
        value = root;
        foreach (string segment in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty(segment, out value))
            {
                value = default;
                return false;
            }
        }

        return true;
    }

    private static string? ExtractContentText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out JsonElement contentElement))
        {
            return null;
        }

        return contentElement.ValueKind switch
        {
            JsonValueKind.String => contentElement.GetString(),
            JsonValueKind.Array => string.Join(
                Environment.NewLine,
                contentElement
                    .EnumerateArray()
                    .Select(ExtractContentPartText)
                    .Where(text => !string.IsNullOrWhiteSpace(text))),
            _ => null
        };
    }

    private static string? ExtractContentPartText(JsonElement part)
    {
        if (part.ValueKind == JsonValueKind.String)
        {
            return part.GetString();
        }

        if (part.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (part.TryGetProperty("text", out JsonElement textElement))
        {
            return textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString()
                : null;
        }

        if (part.TryGetProperty("type", out JsonElement typeElement) &&
            typeElement.ValueKind == JsonValueKind.String &&
            typeElement.GetString() == "text" &&
            part.TryGetProperty("content", out JsonElement contentElement) &&
            contentElement.ValueKind == JsonValueKind.String)
        {
            return contentElement.GetString();
        }

        return null;
    }

    private static string ExtractToolArguments(JsonElement functionElement)
    {
        if (!functionElement.TryGetProperty("arguments", out JsonElement argumentsElement) ||
            argumentsElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return "{}";
        }

        return argumentsElement.ValueKind == JsonValueKind.String
            ? argumentsElement.GetString() ?? "{}"
            : argumentsElement.GetRawText();
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private static bool TryExtractProviderError(string body, out string? error)
    {
        error = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("error", out JsonElement errorElement) ||
                errorElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return false;
            }

            error = errorElement.ValueKind switch
            {
                JsonValueKind.String => errorElement.GetString(),
                JsonValueKind.Object => TryGetString(errorElement, "message") ?? errorElement.GetRawText(),
                _ => errorElement.GetRawText()
            };
            error = string.IsNullOrWhiteSpace(error)
                ? "The OpenAI-compatible endpoint returned an error response."
                : error;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ToFunctionName(string toolId)
    {
        StringBuilder builder = new();
        foreach (char character in toolId)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '_' or '-'
                ? character
                : '_');
        }

        return builder.ToString();
    }
}
