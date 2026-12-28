using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Providers.OpenAIResponses;

public sealed partial class OpenAiResponsesModelClient
{
    private ModelCompletionResponse ParseCompletedResponse(JsonElement root, ModelCompletionRequest request, PreparedInput prepared)
    {
        if (RequiredString(root, "status") != "completed" ||
            root.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null ||
            root.TryGetProperty("incomplete_details", out JsonElement incomplete) && incomplete.ValueKind != JsonValueKind.Null)
            throw Invalid("Responses did not complete successfully.");
        string responseId = RequiredString(root, "id");
        ParsedOutput output = ParseOutput(RequiredArray(root, "output"), prepared.AvailableToolNames);
        MultimodalMessage assistant = MultimodalMessageFactory.Text(MessageRole.Assistant,
            output.Text, request.Agent.DisplayName, toolCalls: output.Calls);
        string payload = JsonSerializer.Serialize(new { schema = ContinuationFormat, output = output.Items });
        if (System.Text.Encoding.UTF8.GetByteCount(payload) > MaximumBodyBytes)
            throw Invalid("Provider continuation exceeds the supported bound.");
        assistant = assistant with
        {
            ProviderContinuation = new ModelProviderContinuation(ContinuationFormat, _configurationFingerprint,
                request.Session.SessionId, request.Thread.ThreadId, assistant.MessageId,
                CanonicalFingerprint(assistant), payload, responseId)
        };
        return new ModelCompletionResponse(assistant, output.Calls, output.Calls.Count == 0 ? "stop" : "tool_calls")
        {
            ProviderReportedUsage = ParseUsage(root), InputSnapshot = prepared.Snapshot, ActiveContext = request.ActiveContext
        };
    }

    private static ParsedOutput ParseOutput(JsonElement output, IReadOnlyDictionary<string, string> names)
    {
        List<string> text = new();
        List<ToolCall> calls = new();
        List<JsonElement> items = new();
        HashSet<string> callIds = new(StringComparer.Ordinal);
        HashSet<string> itemIds = new(StringComparer.Ordinal);
        if (output.GetArrayLength() > 4096) throw Invalid("Too many output items.");
        foreach (JsonElement item in output.EnumerateArray())
        {
            string type = RequiredString(item, "type");
            if (item.TryGetProperty("id", out JsonElement id) &&
                (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) || !itemIds.Add(id.GetString()!)))
                throw Invalid("Invalid or duplicate response item identity.");
            if (item.TryGetProperty("status", out JsonElement status))
            {
                bool absentReasoningStatus = type == "reasoning" && status.ValueKind == JsonValueKind.Null;
                if (!absentReasoningStatus && (status.ValueKind != JsonValueKind.String || status.GetString() != "completed"))
                    throw Invalid("Incomplete response output item.");
            }
            else if (type == "message") throw Invalid("Missing assistant output status.");
            switch (type)
            {
                case "reasoning":
                    CheckProperties(item, "type", "id", "status", "summary", "encrypted_content", "content");
                    if (item.TryGetProperty("encrypted_content", out JsonElement encrypted) &&
                        encrypted.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        throw Invalid("Invalid encrypted reasoning content.");
                    if (item.TryGetProperty("content", out JsonElement reasoningContent))
                    {
                        if (reasoningContent.ValueKind != JsonValueKind.Array) throw Invalid("Invalid private reasoning content shape.");
                        foreach (JsonElement part in reasoningContent.EnumerateArray())
                        {
                            CheckProperties(part, "type", "text");
                            if (RequiredString(part, "type") != "reasoning_text") throw Invalid("Unsupported private reasoning content part.");
                            _ = StringValue(part, "text");
                        }
                    }
                    if (item.TryGetProperty("summary", out JsonElement summary))
                    {
                        if (summary.ValueKind != JsonValueKind.Array) throw Invalid("Invalid reasoning summary shape.");
                        foreach (JsonElement part in summary.EnumerateArray())
                        {
                            CheckProperties(part, "type", "text");
                            if (RequiredString(part, "type") != "summary_text") throw Invalid("Unsupported reasoning summary part.");
                            _ = StringValue(part, "text");
                        }
                    }
                    break;
                case "message":
                    CheckProperties(item, "type", "id", "status", "role", "content", "phase");
                    if (RequiredString(item, "role") != "assistant") throw Invalid("Provider output message must be assistant.");
                    if (item.TryGetProperty("phase", out JsonElement phase) && phase.ValueKind != JsonValueKind.Null &&
                        (phase.ValueKind != JsonValueKind.String || phase.GetString() is not ("commentary" or "final_answer")))
                        throw Invalid("Invalid assistant phase.");
                    foreach (JsonElement part in RequiredArray(item, "content").EnumerateArray())
                    {
                        string partType = RequiredString(part, "type");
                        if (partType == "output_text")
                        {
                            CheckProperties(part, "type", "text", "annotations", "logprobs");
                            if (part.TryGetProperty("annotations", out JsonElement annotations) && annotations.ValueKind != JsonValueKind.Array)
                                throw Invalid("Invalid output annotation shape.");
                            text.Add(StringValue(part, "text"));
                        }
                        else if (partType == "refusal")
                        {
                            CheckProperties(part, "type", "refusal");
                            text.Add(StringValue(part, "refusal"));
                        }
                        else throw Invalid("Unsupported assistant output content.");
                    }
                    break;
                case "function_call":
                    CheckProperties(item, "type", "id", "status", "call_id", "name", "arguments");
                    string callId = RequiredString(item, "call_id");
                    string functionName = RequiredString(item, "name");
                    if (!callIds.Add(callId)) throw Invalid("Duplicate function call identity in response.");
                    if (!names.TryGetValue(functionName, out string? toolId)) throw Invalid("Provider returned an unavailable function.");
                    string arguments = StringValue(item, "arguments");
                    _ = ParseObject(arguments);
                    calls.Add(new ToolCall(callId, toolId, arguments));
                    break;
                default:
                    // Hosted tools and function outputs are deliberately not executable/replayable output types here.
                    throw Invalid("Unsupported Responses output item type.");
            }
            items.Add(item.Clone());
        }
        string visibleText = string.Join(Environment.NewLine, text);
        if (string.IsNullOrWhiteSpace(visibleText) && calls.Count == 0)
            throw Invalid("Completed response contains neither visible content nor function calls.");
        return new(visibleText, calls, items);
    }

    private static ModelProviderReportedTokenUsage? ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object) return null;
        long? input = Count(usage, "input_tokens");
        long? output = Count(usage, "output_tokens");
        long? total = Count(usage, "total_tokens");
        long? cached = DetailCount(usage, "input_tokens_details", "cached_tokens");
        long? reasoning = DetailCount(usage, "output_tokens_details", "reasoning_tokens");
        if (input is null && output is null && total is null && cached is null && reasoning is null) return null;
        return new(input, cached, null, output, reasoning, total);
    }

    private static long? DetailCount(JsonElement root, string detail, string name) =>
        root.TryGetProperty(detail, out JsonElement child) && child.ValueKind == JsonValueKind.Object ? Count(child, name) : null;

    private static long? Count(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long count) && count >= 0 ? count : null;

    private static string StringValue(JsonElement item, string property)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw Invalid("Missing or invalid Responses string field.");
        return value.GetString()!;
    }

    private static string RequiredString(JsonElement item, string property)
    {
        string value = StringValue(item, property);
        if (string.IsNullOrWhiteSpace(value)) throw Invalid("Empty Responses identity or type field.");
        return value;
    }

    private static JsonElement RequiredArray(JsonElement item, string property)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            throw Invalid("Missing or invalid Responses array field.");
        return value;
    }

    private static void CheckProperties(JsonElement item, params string[] allowed)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Invalid("Expected a Responses object.");
        foreach (JsonProperty property in item.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal)) throw Invalid("Unexpected provider replay field.");
    }

    private static void EnsureUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Invalid("Duplicate JSON property.");
                EnsureUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray()) EnsureUniqueProperties(item);
    }

    private sealed record ParsedOutput(string Text, IReadOnlyList<ToolCall> Calls, IReadOnlyList<JsonElement> Items);
}
