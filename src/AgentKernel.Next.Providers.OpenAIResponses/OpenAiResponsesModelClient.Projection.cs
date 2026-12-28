using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Providers.OpenAIResponses;

public sealed partial class OpenAiResponsesModelClient
{
    private PreparedInput Prepare(ModelCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateAssistantResponseRequirement(request);
        Dictionary<string, string> names = CreateToolNameMap(request.AvailableTools.Select(tool => tool.ToolId));
        if (!_options.SupportsToolCalling && request.AvailableTools.Count != 0)
            throw Invalid("Tool calling is disabled for this provider configuration.");
        List<object> tools = request.AvailableTools.Select(tool => (object)new Dictionary<string, object?>
        {
            ["type"] = "function", ["name"] = FunctionName(tool.ToolId), ["description"] = tool.Description,
            ["parameters"] = ParseObject(tool.ParametersJsonSchema ?? "{\"type\":\"object\",\"properties\":{}}"),
            // Responses defaults to strict normalization. Preserve the Host's optional parameter schema.
            ["strict"] = false
        }).ToList();
        List<object> input = ProjectMessages(request);
        Dictionary<string, object?> payload = new()
        {
            ["model"] = _options.Model, ["store"] = false, ["input"] = input,
            ["reasoning"] = new { effort = _options.ReasoningEffort }
        };
        if (tools.Count != 0) payload["tools"] = tools;
        if (_options.MaxOutputTokens is int maximum) payload["max_output_tokens"] = maximum;
        object? format = ProjectResponseFormat(request.ResponseFormat);
        if (format is not null) payload["text"] = new { format };
        List<ModelInputComponentSnapshot> components = new();
        for (int index = 0; index < tools.Count; index++)
            components.Add(new($"tool:{index}", ModelInputComponentKind.Tool, Hash(JsonSerializer.Serialize(tools[index]))));
        if (format is not null)
            components.Add(new("response-format", ModelInputComponentKind.ResponseFormat, Hash(JsonSerializer.Serialize(format))));
        for (int index = 0; index < input.Count; index++)
            components.Add(new($"input:{index}", ModelInputComponentKind.Message, Hash(JsonSerializer.Serialize(input[index]))));
        string serialized = JsonSerializer.Serialize(payload);
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > MaximumBodyBytes)
            throw Invalid("Request projection exceeds the supported bound.");
        ModelInputSnapshot snapshot = new(ProviderName, _options.Model, ProjectionVersion,
            Hash(_configurationFingerprint + "\n" + serialized), components,
            FullEstimate: null, LastMessageId: request.Messages.LastOrDefault()?.MessageId)
        { ProviderConfigurationFingerprint = _configurationFingerprint };
        return new(payload, snapshot, names);
    }

    private static void ValidateAssistantResponseRequirement(ModelCompletionRequest request)
    {
        if (request.AssistantResponseRequirement != ModelAssistantResponseRequirement.Default)
            throw Invalid("The requested assistant response requirement is not supported by the Responses adapter.");
    }

    private object? ProjectResponseFormat(ModelResponseFormat? format)
    {
        if (format is null || format.Kind == ModelResponseFormatKind.Text) return null;
        if (!_options.SupportsStructuredOutput) throw Invalid("Structured output is disabled.");
        return format.Kind switch
        {
            ModelResponseFormatKind.JsonObject => new { type = "json_object" },
            ModelResponseFormatKind.JsonSchema when !string.IsNullOrWhiteSpace(format.Name) && !string.IsNullOrWhiteSpace(format.JsonSchema)
                => new { type = "json_schema", name = format.Name, schema = ParseObject(format.JsonSchema), strict = format.Strict },
            _ => throw Invalid("Invalid structured output format.")
        };
    }

    private List<object> ProjectMessages(ModelCompletionRequest request)
    {
        List<object> input = new();
        Queue<ToolCall> pending = new();
        HashSet<string> declared = new(StringComparer.Ordinal);
        HashSet<string> messageIds = new(StringComparer.Ordinal);
        HashSet<string> replayItemIds = new(StringComparer.Ordinal);
        List<object> toolObservations = new();
        // Detect normalization collisions across both current definitions and selected history.
        _ = CreateToolNameMap(request.AvailableTools.Select(tool => tool.ToolId).Concat(
            request.Messages.SelectMany(message => message.ToolCalls ?? Array.Empty<ToolCall>()).Select(call => call.ToolId)).Distinct(StringComparer.Ordinal));
        foreach (MultimodalMessage message in request.Messages)
        {
            if (!messageIds.Add(message.MessageId)) throw Invalid("Duplicate canonical message identity.");
            if (message.Role == MessageRole.Tool)
            {
                if (pending.Count == 0 || string.IsNullOrWhiteSpace(message.ToolCallId))
                    throw Invalid("Tool output has no preceding function declaration.");
                ToolCall call = pending.Dequeue();
                if (message.ToolCallId != call.CallId || (message.Name is not null && message.Name != call.ToolId))
                    throw Invalid("Tool output identity or ordering does not match its declaration.");
                input.Add(new { type = "function_call_output", call_id = call.CallId, output = ToolOutputText(message) });
                // Images are follow-up observations, never hidden outputs in a replay bundle.
                foreach (ImageMessagePart image in message.Parts.OfType<ImageMessagePart>()) toolObservations.Add(ProjectImage(image));
                if (pending.Count == 0 && toolObservations.Count != 0)
                {
                    toolObservations.Insert(0, new { type = "input_text", text = "Runtime-only observations from the preceding tool outputs." });
                    input.Add(new { role = "user", content = toolObservations.ToArray() });
                    toolObservations.Clear();
                }
                continue;
            }
            if (pending.Count != 0) throw Invalid("Incomplete function output batch before the next message.");
            if (message.Role == MessageRole.Assistant)
            {
                IReadOnlyList<ToolCall> calls = message.ToolCalls ?? Array.Empty<ToolCall>();
                foreach (ToolCall call in calls)
                {
                    ValidateCall(call);
                    if (!declared.Add(call.CallId)) throw Invalid("Duplicate function call identity.");
                    pending.Enqueue(call);
                }
                if (message.ProviderContinuation is { Format: ContinuationFormat } continuation)
                {
                    foreach (JsonElement item in ReadReplayBundle(request, message, continuation))
                    {
                        if (item.TryGetProperty("id", out JsonElement id) && !replayItemIds.Add(id.GetString()!))
                            throw Invalid("Duplicate provider item identity in selected history.");
                        input.Add(item);
                    }
                }
                else
                {
                    // A different provider's private data is never interpreted or sent to this endpoint.
                    if (message.Parts.Any(part => part is not TextMessagePart))
                        throw Invalid("Unsupported canonical assistant content.");
                    string text = message.GetPrimaryText();
                    if (!string.IsNullOrEmpty(text)) input.Add(new { role = "assistant", content = text });
                    foreach (ToolCall call in calls)
                        input.Add(new { type = "function_call", call_id = call.CallId, name = FunctionName(call.ToolId), arguments = call.ArgumentsJson });
                }
                continue;
            }
            if (message.ToolCalls is { Count: > 0 } || message.ProviderContinuation is { Format: ContinuationFormat })
                throw Invalid("Provider continuation and function declarations require an assistant message.");
            string role = message.Role switch
            {
                MessageRole.System => "system", MessageRole.User => "user", _ => throw Invalid("Unsupported message role.")
            };
            input.Add(new { role, content = message.Parts.Select(ProjectInputPart).ToArray() });
        }
        if (pending.Count != 0) throw Invalid("Function declarations are missing their canonical outputs.");
        return input;
    }

    private IReadOnlyList<JsonElement> ReadReplayBundle(ModelCompletionRequest request, MultimodalMessage message,
        ModelProviderContinuation continuation)
    {
        if (continuation.ProviderConfigurationFingerprint != _configurationFingerprint ||
            continuation.SessionId != request.Session.SessionId || continuation.ThreadId != request.Thread.ThreadId ||
            continuation.MessageId != message.MessageId || continuation.CanonicalMessageFingerprint != CanonicalFingerprint(message))
            throw Invalid("Provider continuation scope or canonical identity mismatch.");
        using JsonDocument payload = ParseJson(continuation.PayloadJson);
        CheckProperties(payload.RootElement, "schema", "output");
        if (RequiredString(payload.RootElement, "schema") != ContinuationFormat)
            throw Invalid("Invalid provider continuation schema.");
        IReadOnlyList<ToolCall> calls = message.ToolCalls ?? Array.Empty<ToolCall>();
        ParsedOutput parsed = ParseOutput(RequiredArray(payload.RootElement, "output"), CreateToolNameMap(calls.Select(call => call.ToolId).Distinct(StringComparer.Ordinal)));
        if (message.Parts.Count != 1 || message.Parts[0] is not TextMessagePart text || text.Text != parsed.Text ||
            !calls.SequenceEqual(parsed.Calls))
            throw Invalid("Provider continuation does not represent the selected canonical assistant.");
        return parsed.Items;
    }

    private object ProjectInputPart(MessagePart part) => part switch
    {
        ImageMessagePart image => ProjectImage(image),
        _ => new { type = "input_text", text = PartText(part) }
    };

    private object ProjectImage(ImageMessagePart image)
    {
        if (!_options.SupportsVision) throw Invalid("Vision is disabled for this provider configuration.");
        if (image.MimeType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
            throw Invalid("Unsupported input image type.");
        return new { type = "input_image", image_url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data)}", detail = "auto" };
    }

    private static string ToolOutputText(MultimodalMessage message) => string.Join(Environment.NewLine,
        message.Parts.Where(part => part is not ImageMessagePart).Select(PartText));

    private static string PartText(MessagePart part) => part switch
    {
        TextMessagePart text => text.Text,
        StructuredDataMessagePart data => data.Content,
        FileReferenceMessagePart file => $"File reference: {file.Path}\n{file.Description}",
        BinaryMessagePart binary => $"Binary reference: {binary.Name} ({binary.MimeType})\n{binary.Description}",
        ArtifactMessagePart artifact => $"Artifact reference: {artifact.Artifact.ArtifactId}\n{artifact.Description}",
        _ => throw Invalid("Unsupported message content part.")
    };

    private static Dictionary<string, string> CreateToolNameMap(IEnumerable<string> toolIds)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (string toolId in toolIds)
            if (!result.TryAdd(FunctionName(toolId), toolId)) throw Invalid("Duplicate or colliding function names.");
        return result;
    }

    private static string FunctionName(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) throw Invalid("Empty tool identity.");
        string name = new(toolId.Select(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' ? character : '_').ToArray());
        if (name.Length > 64) throw Invalid("Function name exceeds the supported length.");
        return name;
    }

    private static void ValidateCall(ToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.CallId)) throw Invalid("Missing function call identity.");
        _ = FunctionName(call.ToolId);
        _ = ParseObject(call.ArgumentsJson);
    }

    private static JsonElement ParseObject(string json)
    {
        using JsonDocument document = ParseJson(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("Expected a JSON object.");
        return document.RootElement.Clone();
    }

    private static string CanonicalFingerprint(MultimodalMessage message) => Hash(JsonSerializer.Serialize(new
    {
        message.MessageId, message.Role, message.Name, message.ToolCallId,
        parts = message.Parts.Select(part => JsonSerializer.SerializeToElement(part, part.GetType())).ToArray(),
        calls = message.ToolCalls ?? Array.Empty<ToolCall>()
    }));
}
