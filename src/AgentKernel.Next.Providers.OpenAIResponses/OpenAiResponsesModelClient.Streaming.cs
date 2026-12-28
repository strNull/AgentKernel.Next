using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Providers.OpenAIResponses;

public sealed partial class OpenAiResponsesModelClient
{
    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_options.SupportsStreaming) throw Invalid("Streaming is disabled for this provider configuration.");
        PreparedInput prepared = Prepare(request);
        using HttpRequestMessage message = CreateHttpRequest(prepared, stream: true);
        using HttpResponseMessage response = await _httpClient.SendAsync(message,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        StreamingState state = new();
        await foreach (SseFrame frame in ReadSseAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using JsonDocument document = ParseJson(frame.Data);
            JsonElement item = document.RootElement;
            string type = RequiredString(item, "type");
            if (frame.Event is not null && frame.Event != type) throw Invalid("SSE event identity mismatch.");
            state.ObserveResponseIdentity(item);
            switch (type)
            {
                case "response.completed":
                    if (!item.TryGetProperty("response", out JsonElement complete)) throw Invalid("Missing completed response.");
                    ModelCompletionResponse completion = ParseCompletedResponse(complete, request, prepared);
                    state.ValidateCompleted(complete);
                    yield return new AgentStreamEvent(Guid.NewGuid().ToString("N"), AgentStreamEventKind.ModelResponseCompleted,
                        DateTimeOffset.UtcNow, request.Session.SessionId, request.Thread.ThreadId, request.Agent.AgentId)
                    { CompletionResponse = completion };
                    yield break;
                case "response.output_text.delta":
                case "response.refusal.delta":
                    string delta = StringValue(item, "delta");
                    state.ObserveText(item, delta);
                    yield return new AgentStreamEvent(Guid.NewGuid().ToString("N"), AgentStreamEventKind.ModelToken,
                        DateTimeOffset.UtcNow, request.Session.SessionId, request.Thread.ThreadId, request.Agent.AgentId,
                        Text: delta, Metadata: new Dictionary<string, string>
                        {
                            [AgentStreamMetadataKeys.Provider] = ProviderName,
                            [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.Content
                        });
                    break;
                case "response.output_item.added":
                case "response.output_item.done":
                    state.ObserveItem(item, type == "response.output_item.done");
                    break;
                case "response.function_call_arguments.delta":
                case "response.function_call_arguments.done":
                    state.ObserveArguments(item, type == "response.function_call_arguments.done");
                    break;
                case "response.failed":
                case "response.incomplete":
                case "response.cancelled":
                case "error":
                    throw Invalid("Responses streaming terminated unsuccessfully.");
                default:
                    // Reasoning/annotation/created/progress events are never presented as model text or tool authority.
                    break;
            }
        }
        throw Invalid("Responses stream ended without a completed response.");
    }

    private static async IAsyncEnumerable<SseFrame> ReadSseAsync(Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        char[] buffer = new char[4096];
        StringBuilder line = new();
        StringBuilder data = new();
        string? eventName = null;
        // Total transport is bounded too: ignored events, identifiers and done frames must not bypass retained-state limits.
        // This is a UTF-16 character bound (at most 64 MiB), separate from the 8 MiB JSON/frame byte bound.
        const long maximumStreamCharacters = (long)MaximumBodyBytes * 4;
        long receivedCharacters = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            receivedCharacters += count;
            if (receivedCharacters > maximumStreamCharacters) throw Invalid("Total stream size exceeds the supported bound.");
            for (int index = 0; index < count; index++)
            {
                char character = buffer[index];
                if (character != '\n')
                {
                    if (line.Length >= MaximumBodyBytes) throw Invalid("SSE line exceeds the supported bound.");
                    line.Append(character);
                    continue;
                }
                string value = line.ToString().TrimEnd('\r');
                line.Clear();
                if (value.Length == 0)
                {
                    if (data.Length != 0)
                    {
                        yield return new(eventName, data.ToString());
                        data.Clear();
                    }
                    eventName = null;
                }
                else if (value.StartsWith("data:", StringComparison.Ordinal))
                {
                    string payload = value[5..];
                    if (payload.StartsWith(' ')) payload = payload[1..];
                    if (data.Length + payload.Length + 1 > MaximumBodyBytes) throw Invalid("SSE frame exceeds the supported bound.");
                    if (data.Length != 0) data.Append('\n');
                    data.Append(payload);
                }
                else if (value.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = value[6..].TrimStart(' ');
                }
            }
        }
        // A frame without its delimiter is truncated. It cannot establish successful completion.
        if (line.Length != 0 || data.Length != 0) throw Invalid("Truncated SSE frame.");
    }

    private sealed record SseFrame(string? Event, string Data);

    private sealed class StreamingState
    {
        private string? _responseId;
        private int _receivedCharacters;
        private readonly Dictionary<int, StreamFunction> _functions = new();
        private readonly Dictionary<(int Output, int Content, string Id), StringBuilder> _text = new();

        public void ObserveResponseIdentity(JsonElement item)
        {
            string? id = null;
            if (item.TryGetProperty("response_id", out _)) id = RequiredString(item, "response_id");
            if (item.TryGetProperty("response", out JsonElement response)) id = RequiredString(response, "id");
            if (id is null) return;
            if (_responseId is not null && _responseId != id) throw Invalid("Stream changed response identity.");
            _responseId = id;
        }

        public void ObserveText(JsonElement item, string delta)
        {
            Account(delta.Length);
            var key = (Index(item, "output_index"), Index(item, "content_index"), RequiredString(item, "item_id"));
            if (!_text.TryGetValue(key, out StringBuilder? text)) _text.Add(key, text = new());
            text.Append(delta);
        }

        public void ObserveItem(JsonElement item, bool done)
        {
            if (!item.TryGetProperty("item", out JsonElement output)) throw Invalid("Missing stream output item.");
            string type = RequiredString(output, "type");
            if (type is not ("function_call" or "message" or "reasoning")) throw Invalid("Unsupported streaming output item.");
            if (type != "function_call") return;
            int index = Index(item, "output_index");
            string id = RequiredString(output, "id");
            string callId = RequiredString(output, "call_id");
            string name = RequiredString(output, "name");
            string arguments = StringValue(output, "arguments");
            if (!_functions.TryGetValue(index, out StreamFunction? function))
            {
                function = new(id, callId, name);
                _functions.Add(index, function);
                if (!done && arguments.Length != 0) { Account(arguments.Length); function.Arguments.Append(arguments); }
            }
            else if (function.Id != id || function.CallId != callId || function.Name != name || !done)
                throw Invalid("Conflicting stream function identity.");
            if (done)
            {
                if (function.DoneArguments is not null && function.DoneArguments != arguments ||
                    function.Arguments.Length != 0 && function.Arguments.ToString() != arguments)
                    throw Invalid("Conflicting completed function arguments.");
                function.DoneArguments = arguments;
            }
        }

        public void ObserveArguments(JsonElement item, bool done)
        {
            if (!_functions.TryGetValue(Index(item, "output_index"), out StreamFunction? function) ||
                function.Id != RequiredString(item, "item_id")) throw Invalid("Orphan function argument delta.");
            string arguments = StringValue(item, done ? "arguments" : "delta");
            Account(arguments.Length);
            if (done)
            {
                if (function.DoneArguments is not null && function.DoneArguments != arguments ||
                    function.Arguments.Length != 0 && function.Arguments.ToString() != arguments)
                    throw Invalid("Incomplete or inconsistent streamed arguments.");
                function.DoneArguments = arguments;
            }
            else
            {
                if (function.DoneArguments is not null) throw Invalid("Arguments changed after completion.");
                function.Arguments.Append(arguments);
            }
        }

        public void ValidateCompleted(JsonElement response)
        {
            if (_responseId is not null && RequiredString(response, "id") != _responseId) throw Invalid("Terminal response identity mismatch.");
            JsonElement output = RequiredArray(response, "output");
            foreach ((int index, StreamFunction function) in _functions)
            {
                if (index >= output.GetArrayLength()) throw Invalid("Partial function missing from terminal response.");
                JsonElement item = output[index];
                if (RequiredString(item, "type") != "function_call" || RequiredString(item, "id") != function.Id ||
                    RequiredString(item, "call_id") != function.CallId || RequiredString(item, "name") != function.Name)
                    throw Invalid("Terminal function identity mismatch.");
                string arguments = StringValue(item, "arguments");
                if (function.DoneArguments is not null && function.DoneArguments != arguments ||
                    function.Arguments.Length != 0 && function.Arguments.ToString() != arguments)
                    throw Invalid("Terminal function arguments mismatch.");
            }
            foreach (var entry in _text)
            {
                if (entry.Key.Output >= output.GetArrayLength()) throw Invalid("Terminal text item missing.");
                JsonElement item = output[entry.Key.Output];
                JsonElement content = RequiredArray(item, "content");
                if (RequiredString(item, "id") != entry.Key.Id || entry.Key.Content >= content.GetArrayLength())
                    throw Invalid("Terminal text identity mismatch.");
                JsonElement part = content[entry.Key.Content];
                string property = RequiredString(part, "type") == "refusal" ? "refusal" : "text";
                if (StringValue(part, property) != entry.Value.ToString()) throw Invalid("Terminal text differs from streamed text.");
            }
        }

        private void Account(int length)
        {
            _receivedCharacters = checked(_receivedCharacters + length);
            if (_receivedCharacters > MaximumBodyBytes) throw Invalid("Stream output exceeds the supported bound.");
        }

        private static int Index(JsonElement item, string name)
        {
            if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int index) || index < 0 || index >= 4096)
                throw Invalid("Invalid stream item index.");
            return index;
        }

        private sealed class StreamFunction(string id, string callId, string name)
        {
            public string Id { get; } = id;
            public string CallId { get; } = callId;
            public string Name { get; } = name;
            public StringBuilder Arguments { get; } = new();
            public string? DoneArguments { get; set; }
        }
    }
}
