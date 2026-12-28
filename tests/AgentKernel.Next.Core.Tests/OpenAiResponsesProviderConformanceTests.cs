using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed class OpenAiResponsesProviderConformanceTests
{
    private static readonly ToolDefinition Tool = new("records.read", "Read", "Read a generic record.", ToolRiskLevel.Low,
        ParametersJsonSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"limit\":{\"type\":\"integer\"}},\"required\":[\"query\"]}");
    private const string TextOutput = """{"type":"message","id":"msg-1","status":"completed","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"Ready.","annotations":[]}]}""";
    private const string FunctionOutput = """{"type":"function_call","id":"item-not-call-id","call_id":"call-1","name":"records_read","arguments":"{\"query\":\"q\"}","status":"completed"}""";
    private const string ReasoningOutput = """{"type":"reasoning","id":"rs-1","summary":[],"encrypted_content":"private-encrypted-reasoning-marker"}""";

    [Fact]
    public async Task Wire_UsesResponsesNativeConfigurationAndPreservesOptionalToolSchema()
    {
        using Harness harness = new(Response(TextOutput));
        ModelCompletionRequest request = Request(tools: new[] { Tool }) with
        { ResponseFormat = ModelResponseFormat.ForJsonSchema("answer", "{\"type\":\"object\",\"properties\":{}}") };
        ModelCompletionResponse result = await harness.Client.CompleteAsync(request);
        using JsonDocument wire = JsonDocument.Parse(Assert.Single(harness.Handler.Bodies));
        JsonElement root = wire.RootElement;
        Assert.Equal("https://provider.invalid/v1/responses", Assert.Single(harness.Handler.Endpoints));
        Assert.Equal("gpt-6.1-sol", root.GetProperty("model").GetString());
        Assert.Equal("medium", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.False(root.GetProperty("stream").GetBoolean());
        foreach (string omitted in new[] { "messages", "temperature", "top_p", "response_format", "previous_response_id", "background", "prompt_cache_key" })
            Assert.False(root.TryGetProperty(omitted, out _));
        JsonElement tool = root.GetProperty("tools")[0];
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("records_read", tool.GetProperty("name").GetString());
        Assert.False(tool.GetProperty("strict").GetBoolean());
        Assert.Equal("query", Assert.Single(tool.GetProperty("parameters").GetProperty("required").EnumerateArray()).GetString());
        Assert.False(tool.TryGetProperty("function", out _));
        Assert.Equal("json_schema", root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal("system", root.GetProperty("input")[0].GetProperty("role").GetString());
        Assert.Equal("user", root.GetProperty("input")[1].GetProperty("role").GetString());
        Assert.Null(harness.Client.EstimateInputTokens(request));
        Assert.Null(result.InputSnapshot!.FullEstimate);
        Assert.Equal(ModelToolCallFormat.ProviderNative, harness.Client.Capabilities.ToolCallFormat);
        Assert.DoesNotContain("fixture-key", harness.Options.ToString());
        Assert.Contains("[redacted]", harness.Options.ToString());
        Assert.DoesNotContain("fixture-key", JsonSerializer.Serialize(harness.Options));
        Assert.DoesNotContain("ApiKey", JsonSerializer.Serialize(harness.Options));
    }

    [Fact]
    public async Task Replay_PreservesOrderedReasoningAndPhase_OutputsComeOnlyFromCanonicalToolFrames()
    {
        using Harness harness = new(Response(ReasoningOutput + "," + TextOutput + "," + FunctionOutput), Response(TextOutput));
        ModelCompletionRequest initial = Request(tools: new[] { Tool });
        ModelCompletionResponse first = await harness.Client.CompleteAsync(initial);
        ToolCall call = Assert.Single(first.ToolCalls);
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("records.read", call.ToolId);
        MultimodalMessage assistant = first.AssistantMessage!;
        Assert.DoesNotContain("private-encrypted", assistant.GetPrimaryText());
        Assert.DoesNotContain("private-encrypted", JsonSerializer.Serialize(first));
        Assert.DoesNotContain("private-encrypted", assistant.ProviderContinuation!.ToString());
        MultimodalMessage tool = MultimodalMessageFactory.ToolResult(new ToolResult(call.CallId, call.ToolId, true, "canonical-result"));
        ModelCompletionRequest next = initial with { Messages = initial.Messages.Concat(new[] { assistant, tool }).ToArray(), Iteration = 2 };
        ModelInputSnapshot before = harness.Client.CreateInputSnapshot(next);
        ModelCompletionResponse second = await harness.Client.CompleteAsync(next);
        Assert.Equal(before.Revision, second.InputSnapshot!.Revision);
        using JsonDocument wire = JsonDocument.Parse(harness.Handler.Bodies[1]);
        JsonElement[] input = wire.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("reasoning", input[2].GetProperty("type").GetString());
        Assert.Equal("private-encrypted-reasoning-marker", input[2].GetProperty("encrypted_content").GetString());
        Assert.Equal("final_answer", input[3].GetProperty("phase").GetString());
        Assert.Equal("function_call", input[4].GetProperty("type").GetString());
        Assert.Equal("item-not-call-id", input[4].GetProperty("id").GetString());
        Assert.Equal("call-1", input[5].GetProperty("call_id").GetString());
        Assert.Equal("canonical-result", input[5].GetProperty("output").GetString());
        Assert.Equal(6, input.Length);
        Assert.Single(input, item => item.TryGetProperty("type", out JsonElement type) && type.GetString() == "function_call_output");
    }

    [Theory]
    [InlineData("message")]
    [InlineData("session")]
    [InlineData("thread")]
    [InlineData("configuration")]
    [InlineData("payload-output")]
    [InlineData("payload-user")]
    [InlineData("canonical-text")]
    public async Task MatchingContinuation_WithWrongScopeOrInjectedHistory_FailsBeforeHttp(string corruption)
    {
        using Harness harness = new(Response(TextOutput));
        ModelCompletionRequest initial = Request();
        MultimodalMessage assistant = (await harness.Client.CompleteAsync(initial)).AssistantMessage!;
        ModelProviderContinuation state = assistant.ProviderContinuation!;
        string payload = corruption switch
        {
            "payload-output" => "{\"schema\":\"openai-responses-output-v1\",\"output\":[{\"type\":\"function_call_output\",\"call_id\":\"foreign\",\"output\":\"injected\"}]}",
            "payload-user" => "{\"schema\":\"openai-responses-output-v1\",\"output\":[{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"output_text\",\"text\":\"Ready.\"}]}]}",
            _ => state.PayloadJson
        };
        assistant = assistant with
        {
            ProviderContinuation = new(state.Format,
                corruption == "configuration" ? "other-configuration" : state.ProviderConfigurationFingerprint,
                corruption == "session" ? "other-session" : state.SessionId,
                corruption == "thread" ? "other-thread" : state.ThreadId,
                corruption == "message" ? "other-message" : state.MessageId,
                state.CanonicalMessageFingerprint, payload, state.ProviderResponseId)
        };
        if (corruption == "canonical-text") assistant = assistant with { Parts = new MessagePart[] { new TextMessagePart("changed") } };
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(initial with
        { Messages = initial.Messages.Append(assistant).ToArray() }));
        Assert.Single(harness.Handler.Bodies);
    }

    [Fact]
    public async Task CredentialChange_IsolatesPrivateContinuation_WithoutExposingCredential()
    {
        using Harness first = new(Response(TextOutput));
        using Harness second = new(Response(TextOutput), apiKey: "different-fixture-key");
        ModelCompletionRequest request = Request();
        MultimodalMessage assistant = (await first.Client.CompleteAsync(request)).AssistantMessage!;
        Assert.NotEqual(first.Client.CreateInputSnapshot(request).ProviderConfigurationFingerprint,
            second.Client.CreateInputSnapshot(request).ProviderConfigurationFingerprint);
        Assert.DoesNotContain("fixture-key", JsonSerializer.Serialize(first.Client.CreateInputSnapshot(request)));
        await Assert.ThrowsAsync<ModelProviderException>(() => second.Client.CompleteAsync(request with
        { Messages = request.Messages.Append(assistant).ToArray() }));
        Assert.Empty(second.Handler.Bodies);
    }

    [Fact]
    public async Task ForeignProviderContinuation_IsIgnored_AndSelectedUnitNeedsNoDiscardedHistory()
    {
        using Harness harness = new(Response(ReasoningOutput + "," + TextOutput), Response(TextOutput), Response(TextOutput));
        ModelCompletionRequest request = Request();
        MultimodalMessage assistant = (await harness.Client.CompleteAsync(request)).AssistantMessage!;
        // This assistant's output bundle is self-contained. It may outlive unrelated earlier prompt/repair messages.
        await harness.Client.CompleteAsync(request with { Messages = new[] { assistant, MultimodalMessageFactory.Text(MessageRole.User, "Next.") } });
        using JsonDocument cropped = JsonDocument.Parse(harness.Handler.Bodies[1]);
        Assert.Equal(3, cropped.RootElement.GetProperty("input").GetArrayLength());
        ModelProviderContinuation state = assistant.ProviderContinuation!;
        assistant = assistant with { ProviderContinuation = new("foreign-provider", "foreign-config", state.SessionId, state.ThreadId,
            state.MessageId, state.CanonicalMessageFingerprint, "foreign-private-payload") };
        await harness.Client.CompleteAsync(request with { Messages = new[] { assistant } });
        Assert.DoesNotContain("foreign-private", harness.Handler.Bodies[2]);
        Assert.DoesNotContain("encrypted_content", harness.Handler.Bodies[2]);
    }

    [Theory]
    [InlineData("missing-call-id")]
    [InlineData("duplicate-call-id")]
    [InlineData("unknown-function")]
    [InlineData("incomplete-arguments")]
    [InlineData("reasoning-only")]
    [InlineData("unknown-output")]
    [InlineData("non-assistant")]
    [InlineData("duplicate-property")]
    public async Task UnsafeOutput_NeverCreatesCanonicalCompletion(string shape)
    {
        string output = shape switch
        {
            "missing-call-id" => FunctionOutput.Replace("\"call_id\":\"call-1\",", ""),
            "duplicate-call-id" => FunctionOutput + "," + FunctionOutput.Replace("item-not-call-id", "another-item"),
            "unknown-function" => FunctionOutput.Replace("records_read", "not_registered"),
            "incomplete-arguments" => FunctionOutput.Replace("{\\\"query\\\":\\\"q\\\"}", "{"),
            "reasoning-only" => ReasoningOutput,
            "unknown-output" => "{\"type\":\"web_search_call\",\"id\":\"ws\",\"status\":\"completed\"}",
            "non-assistant" => TextOutput.Replace("\"assistant\"", "\"user\""),
            "duplicate-property" => TextOutput.Replace("\"role\":\"assistant\"", "\"role\":\"user\",\"role\":\"assistant\""),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        using Harness harness = new(Response(output));
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request(tools: new[] { Tool })));
        Assert.Single(harness.Handler.Bodies);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("incomplete")]
    [InlineData("in_progress")]
    [InlineData("cancelled")]
    public async Task NonCompletedStatus_IsNotSuccess(string status)
    {
        using Harness harness = new(Response(TextOutput).Replace("\"status\":\"completed\",\"output\"", $"\"status\":\"{status}\",\"output\""));
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request()));
    }

    [Fact]
    public async Task NameCollisions_AndMissingToolBatch_AreRejectedBeforeHttp()
    {
        using Harness harness = new(Response(TextOutput));
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request(tools: new[] { Tool, Tool with { ToolId = "records_read" } })));
        MultimodalMessage assistant = MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: new[] { new ToolCall("c", Tool.ToolId, "{}") });
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request(messages: new[] { assistant })));
        MultimodalMessage orphan = MultimodalMessageFactory.ToolResult(new("c", Tool.ToolId, true, "x"));
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request(messages: new[] { orphan })));
        Assert.Empty(harness.Handler.Bodies);
    }

    [Fact]
    public async Task Usage_IsObserved_NotRecomputed_AndMissingIsNotZero()
    {
        using Harness harness = new(Response(TextOutput, "{\"input_tokens\":5,\"output_tokens\":7,\"total_tokens\":999,\"input_tokens_details\":{\"cached_tokens\":2},\"output_tokens_details\":{\"reasoning_tokens\":3}}"),
            Response(TextOutput, "{\"output_tokens\":4,\"input_tokens\":-1}"));
        ModelProviderReportedTokenUsage usage = (await harness.Client.CompleteAsync(Request())).ProviderReportedUsage!;
        Assert.Equal(999L, usage.TotalTokens);
        Assert.Equal(5L, usage.InputTokens);
        Assert.Equal(2L, usage.CachedInputTokens);
        Assert.Equal(3L, usage.ReasoningTokens);
        ModelProviderReportedTokenUsage partial = (await harness.Client.CompleteAsync(Request())).ProviderReportedUsage!;
        Assert.Null(partial.InputTokens);
        Assert.Null(partial.TotalTokens);
        Assert.Equal(4L, partial.OutputTokens);
    }

    [Fact]
    public async Task Snapshot_MatchesWireComponents_AndStreamTransportDoesNotChangeRevision()
    {
        string completion = Response(TextOutput);
        using Harness harness = new(completion, Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(completion) }));
        ModelCompletionRequest request = Request(tools: new[] { Tool }) with { ResponseFormat = ModelResponseFormat.JsonObject() };
        ModelInputSnapshot before = harness.Client.CreateInputSnapshot(request);
        ModelCompletionResponse normal = await harness.Client.CompleteAsync(request);
        List<AgentStreamEvent> events = await Collect(harness.Client.CompleteStreamingAsync(request));
        ModelCompletionResponse streamed = Assert.Single(events).CompletionResponse!;
        Assert.Equal(before.Revision, normal.InputSnapshot!.Revision);
        Assert.Equal(before.Revision, streamed.InputSnapshot!.Revision);
        using JsonDocument wire = JsonDocument.Parse(harness.Handler.Bodies[0]);
        List<string> expected = wire.RootElement.GetProperty("tools").EnumerateArray().Select(Fingerprint).ToList();
        expected.Add(Fingerprint(wire.RootElement.GetProperty("text").GetProperty("format")));
        expected.AddRange(wire.RootElement.GetProperty("input").EnumerateArray().Select(Fingerprint));
        Assert.Equal(expected, before.Components.Select(component => component.Fingerprint));
        JsonObject first = JsonNode.Parse(harness.Handler.Bodies[0])!.AsObject();
        JsonObject second = JsonNode.Parse(harness.Handler.Bodies[1])!.AsObject();
        first.Remove("stream"); second.Remove("stream");
        Assert.True(JsonNode.DeepEquals(first, second));
        Assert.NotEqual(before.Revision, harness.Client.CreateInputSnapshot(request with { Messages = request.Messages.Append(MultimodalMessageFactory.Text(MessageRole.User, "Additional.")).ToArray() }).Revision);
    }

    [Fact]
    public async Task NullPhase_IsPreserved_AndNeverInventedOnOtherMessages()
    {
        using Harness harness = new(Response(TextOutput.Replace("\"phase\":\"final_answer\"", "\"phase\":null")), Response(TextOutput));
        ModelCompletionRequest request = Request();
        MultimodalMessage assistant = (await harness.Client.CompleteAsync(request)).AssistantMessage!;
        await harness.Client.CompleteAsync(request with { Messages = request.Messages.Append(assistant).ToArray() });
        using JsonDocument wire = JsonDocument.Parse(harness.Handler.Bodies[1]);
        JsonElement input = wire.RootElement.GetProperty("input");
        Assert.Equal(JsonValueKind.Null, input[2].GetProperty("phase").ValueKind);
        Assert.False(input[1].TryGetProperty("phase", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NullableReasoningStatusAndPrivateContent_AreRetainedWithoutVisibleDisclosure(bool streaming)
    {
        string reasoning = """{"type":"reasoning","id":"rs-1","summary":[],"status":null,"encrypted_content":null,"content":[{"type":"reasoning_text","text":"private-reasoning-text-marker"}]}""";
        string response = Response(reasoning + "," + TextOutput.Replace("\"phase\":\"final_answer\"", "\"phase\":null"));
        using Harness harness = new(streaming ? Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(response) }) : response, Response(TextOutput));
        ModelCompletionRequest request = Request();
        ModelCompletionResponse first = streaming
            ? Assert.Single(await Collect(harness.Client.CompleteStreamingAsync(request))).CompletionResponse!
            : await harness.Client.CompleteAsync(request);
        Assert.Equal("Ready.", first.AssistantMessage!.GetPrimaryText());
        Assert.DoesNotContain("private-reasoning", JsonSerializer.Serialize(first));
        await harness.Client.CompleteAsync(request with { Messages = request.Messages.Append(first.AssistantMessage).ToArray() });
        using JsonDocument wire = JsonDocument.Parse(harness.Handler.Bodies[1]);
        JsonElement replayed = wire.RootElement.GetProperty("input")[2];
        Assert.Equal(JsonValueKind.Null, replayed.GetProperty("status").ValueKind);
        Assert.Equal("private-reasoning-text-marker", replayed.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task UnknownAssistantPhase_IsRejected()
    {
        using Harness harness = new(Response(TextOutput.Replace("final_answer", "unrecognized-phase")));
        await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request()));
    }

    [Fact]
    public async Task Streaming_EmitsVisibleTokensThenPrivateTypedTerminal_WithUsageAndFullCalls()
    {
        string complete = Response(ReasoningOutput + "," + TextOutput + "," + FunctionOutput, "{\"input_tokens\":10,\"output_tokens\":20,\"total_tokens\":30}");
        string stream = Sse("response.output_text.delta", new { type = "response.output_text.delta", item_id = "msg-1", output_index = 1, content_index = 0, delta = "Ready." }) +
            Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(complete) });
        using Harness harness = new(stream);
        List<AgentStreamEvent> events = await Collect(harness.Client.CompleteStreamingAsync(Request(tools: new[] { Tool })));
        Assert.Equal(2, events.Count);
        Assert.Equal(AgentStreamEventKind.ModelToken, events[0].Kind);
        Assert.Equal("Ready.", events[0].Text);
        Assert.Equal(AgentStreamEventKind.ModelResponseCompleted, events[1].Kind);
        Assert.Null(events[1].Text);
        ModelCompletionResponse terminal = events[1].CompletionResponse!;
        Assert.Equal("call-1", Assert.Single(terminal.ToolCalls).CallId);
        Assert.Equal(30L, terminal.ProviderReportedUsage!.TotalTokens);
        Assert.DoesNotContain("encrypted", JsonSerializer.Serialize(events));
        Assert.Single(harness.Handler.Bodies);
    }

    [Fact]
    public async Task Streaming_FunctionArgumentsAreVerifiedAgainstTerminal_AndNeverPublishedAsExecutableDeltas()
    {
        JsonObject added = JsonNode.Parse(FunctionOutput)!.AsObject();
        added["arguments"] = "";
        added["status"] = "in_progress";
        string stream = Sse("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item = added }) +
            Sse("response.function_call_arguments.delta", new { type = "response.function_call_arguments.delta", output_index = 0, item_id = "item-not-call-id", delta = "{\"query\":" }) +
            Sse("response.function_call_arguments.delta", new { type = "response.function_call_arguments.delta", output_index = 0, item_id = "item-not-call-id", delta = "\"q\"}" }) +
            Sse("response.function_call_arguments.done", new { type = "response.function_call_arguments.done", output_index = 0, item_id = "item-not-call-id", arguments = "{\"query\":\"q\"}" }) +
            Sse("response.output_item.done", new { type = "response.output_item.done", output_index = 0, item = JsonSerializer.Deserialize<JsonElement>(FunctionOutput) }) +
            Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(Response(FunctionOutput)) });
        using Harness harness = new(stream);
        AgentStreamEvent terminal = Assert.Single(await Collect(harness.Client.CompleteStreamingAsync(Request(tools: new[] { Tool }))));
        Assert.Equal(AgentStreamEventKind.ModelResponseCompleted, terminal.Kind);
        Assert.Equal("{\"query\":\"q\"}", Assert.Single(terminal.CompletionResponse!.ToolCalls).ArgumentsJson);
        Assert.Null(terminal.Text);
    }

    [Fact]
    public async Task Streaming_MultilineDataAndComments_AreFramedWithoutRetry()
    {
        string stream = ": keepalive\r\nevent: response.completed\r\ndata: {\"type\":\"response.completed\",\r\ndata: \"response\":" + Response(TextOutput) + "}\r\n\r\n";
        using Harness harness = new(stream);
        AgentStreamEvent terminal = Assert.Single(await Collect(harness.Client.CompleteStreamingAsync(Request())));
        Assert.Equal("Ready.", terminal.CompletionResponse!.AssistantMessage!.GetPrimaryText());
        Assert.Single(harness.Handler.Bodies);
    }

    [Fact]
    public void Snapshot_CoversImagesToolSchemaAndResponseSchema_WithoutPretendingToCountTokens()
    {
        using Harness harness = new(Response(TextOutput));
        ModelCompletionRequest request = Request(tools: new[] { Tool }) with { ResponseFormat = ModelResponseFormat.ForJsonSchema("a", "{\"type\":\"object\"}") };
        ModelInputSnapshot baseline = harness.Client.CreateInputSnapshot(request);
        Assert.NotEqual(baseline.Revision, harness.Client.CreateInputSnapshot(request with { AvailableTools = new[] { Tool with { ParametersJsonSchema = "{\"type\":\"object\",\"additionalProperties\":false}" } } }).Revision);
        Assert.NotEqual(baseline.Revision, harness.Client.CreateInputSnapshot(request with { ResponseFormat = ModelResponseFormat.ForJsonSchema("a", "{\"type\":\"object\",\"additionalProperties\":false}") }).Revision);
        MultimodalMessage image = new("image-message", MessageRole.User, new MessagePart[] { new ImageMessagePart("image/png", new byte[] { 1, 2, 3 }) }, DateTimeOffset.UtcNow);
        ModelCompletionRequest vision = request with { Messages = request.Messages.Append(image).ToArray() };
        ModelInputSnapshot imageSnapshot = harness.Client.CreateInputSnapshot(vision);
        Assert.NotEqual(baseline.Revision, imageSnapshot.Revision);
        Assert.Null(imageSnapshot.FullEstimate);
        Assert.All(imageSnapshot.Components, component => Assert.Null(component.Estimate));
        Assert.Empty(harness.Handler.Bodies);
    }

    [Fact]
    public async Task DisabledCapabilities_RejectBeforeHttp_WithoutFallbackRouting()
    {
        using Harness harness = new(Response(TextOutput));
        using OpenAiResponsesModelClient provider = new(harness.Options with { SupportsToolCalling = false, SupportsStreaming = false, SupportsVision = false, SupportsStructuredOutput = false }, harness.Http);
        await Assert.ThrowsAsync<ModelProviderException>(() => provider.CompleteAsync(Request(tools: new[] { Tool })));
        await Assert.ThrowsAsync<ModelProviderException>(() => provider.CompleteAsync(Request() with { ResponseFormat = ModelResponseFormat.JsonObject() }));
        await Assert.ThrowsAsync<ModelProviderException>(() => Collect(provider.CompleteStreamingAsync(Request())));
        MultimodalMessage image = new("image-message", MessageRole.User, new MessagePart[] { new ImageMessagePart("image/png", new byte[] { 1 }) }, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<ModelProviderException>(() => provider.CompleteAsync(Request(messages: new[] { image })));
        Assert.Empty(harness.Handler.Bodies);
    }

    [Fact]
    public async Task OversizedBody_IsRejectedWithoutReadingOrLoggingItsContent()
    {
        using Harness harness = new(new string('x', 8 * 1024 * 1024 + 1));
        ModelProviderException error = await Assert.ThrowsAsync<ModelProviderException>(() => harness.Client.CompleteAsync(Request()));
        Assert.Null(error.ResponseBody);
        Assert.True(error.Message.Length < 128);
        Assert.Single(harness.Handler.Bodies);
    }

    [Fact]
    public async Task TotalStreamBound_IncludesIgnoredFrames_WithoutRetainingTheWholeTransport()
    {
        string frame = Sse("response.reasoning_text.delta", new { type = "response.reasoning_text.delta", delta = new string('x', 4096) });
        using RepeatingHandler handler = new(frame, 9000);
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient provider = new(Options(), http);
        ModelProviderException error = await Assert.ThrowsAsync<ModelProviderException>(() => Collect(provider.CompleteStreamingAsync(Request())));
        Assert.Contains("Total stream size", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("failed")]
    [InlineData("incomplete")]
    [InlineData("error")]
    [InlineData("text-mismatch")]
    [InlineData("missing-delta-identity")]
    [InlineData("partial-tool")]
    [InlineData("truncated-frame")]
    public async Task Streaming_RejectsUnsuccessfulOrUnverifiableTerminal_WithoutRetry(string defect)
    {
        string terminal = Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(Response(TextOutput)) });
        string delta = Sse("response.output_text.delta", new { type = "response.output_text.delta", item_id = "msg-1", output_index = 0, content_index = 0, delta = "Ready." });
        string stream = defect switch
        {
            "eof" => delta,
            "failed" or "incomplete" => Sse("response." + defect, new { type = "response." + defect }),
            "error" => Sse("error", new { type = "error", message = "sensitive-provider-body" }),
            "text-mismatch" => delta.Replace("Ready.", "Different.") + terminal,
            "missing-delta-identity" => Sse("response.output_text.delta", new { type = "response.output_text.delta", delta = "Ready." }) + terminal,
            "partial-tool" => Sse("response.output_item.added", new { type = "response.output_item.added", output_index = 0, item = JsonSerializer.Deserialize<JsonElement>(FunctionOutput.Replace("{\\\"query\\\":\\\"q\\\"}", "")) }) + terminal,
            "truncated-frame" => terminal.TrimEnd('\n'),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        using Harness harness = new(stream);
        ModelProviderException failure = await Assert.ThrowsAsync<ModelProviderException>(() => Collect(harness.Client.CompleteStreamingAsync(Request(tools: new[] { Tool }))));
        Assert.Null(failure.ResponseBody);
        Assert.DoesNotContain("sensitive-provider-body", failure.ToString());
        Assert.Single(harness.Handler.Bodies);
    }

    [Fact]
    public async Task HttpFailure_DoesNotLeakBodyOrRetry_AndInjectedClientRemainsOwnedByCaller()
    {
        CapturingHandler handler = new(new[] { "sensitive-http-body", Response(TextOutput) }) { Status = HttpStatusCode.BadRequest };
        using HttpClient http = new(handler);
        OpenAiResponsesModelClient provider = new(Options(), http);
        ModelProviderException failure = await Assert.ThrowsAsync<ModelProviderException>(() => provider.CompleteAsync(Request()));
        Assert.Equal(400, failure.StatusCode);
        Assert.Null(failure.ResponseBody);
        Assert.DoesNotContain("sensitive-http-body", failure.ToString());
        provider.Dispose();
        Assert.False(handler.Disposed);
        handler.Status = HttpStatusCode.OK;
        using HttpResponseMessage stillUsable = await http.GetAsync("https://provider.invalid/owned-by-caller");
        Assert.True(stillUsable.IsSuccessStatusCode);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task Cancellation_PropagatesWithoutRetryOrCanonicalTerminal()
    {
        string terminal = Sse("response.completed", new { type = "response.completed", response = JsonSerializer.Deserialize<JsonElement>(Response(TextOutput)) });
        string delta = Sse("response.output_text.delta", new { type = "response.output_text.delta", item_id = "msg-1", output_index = 0, content_index = 0, delta = "Ready." });
        using Harness harness = new(delta + terminal);
        using CancellationTokenSource source = new();
        await using IAsyncEnumerator<AgentStreamEvent> enumerator = harness.Client.CompleteStreamingAsync(Request(), source.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(AgentStreamEventKind.ModelToken, enumerator.Current.Kind);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        Assert.Single(harness.Handler.Bodies);
    }

    private static string Fingerprint(JsonElement item) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item)))).ToLowerInvariant();
    private static string Response(string output, string usage = "null") => "{\"id\":\"resp-1\",\"status\":\"completed\",\"output\":[" + output + "],\"usage\":" + usage + "}";
    private static string Sse(string type, object value) => "event: " + type + "\ndata: " + JsonSerializer.Serialize(value) + "\n\n";
    private static OpenAiResponsesModelOptions Options(string apiKey = "fixture-key") => new(new Uri("https://provider.invalid/v1/responses"), "gpt-6.1-sol", apiKey);
    private static async Task<List<AgentStreamEvent>> Collect(IAsyncEnumerable<AgentStreamEvent> source)
    {
        List<AgentStreamEvent> result = new();
        await foreach (AgentStreamEvent item in source) result.Add(item);
        return result;
    }

    private static ModelCompletionRequest Request(IReadOnlyList<MultimodalMessage>? messages = null, IReadOnlyList<ToolDefinition>? tools = null)
    {
        AgentProfile agent = new("responses-agent", "Responses agent", "Generic system prompt.", new AgentExecutionPolicy());
        SessionDescriptor session = new("responses-session", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new("responses-thread", session.SessionId, agent.AgentId, ConversationThreadStatus.Active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        IReadOnlyList<MultimodalMessage> input = messages ?? new[] { MultimodalMessageFactory.Text(MessageRole.System, agent.SystemPrompt), MultimodalMessageFactory.Text(MessageRole.User, "Read the generic record.") };
        return new(session, thread, agent, null, input, new MemoryContextEnvelope(input, Array.Empty<RetrievedMemoryItem>(), input),
            Array.Empty<SkillDefinition>(), tools ?? Array.Empty<ToolDefinition>(), 1);
    }

    private sealed class Harness : IDisposable
    {
        public Harness(string response, string? secondResponse = null, string? thirdResponse = null, string apiKey = "fixture-key")
        {
            Options = OpenAiResponsesProviderConformanceTests.Options(apiKey);
            Handler = new(new[] { response, secondResponse, thirdResponse }.OfType<string>());
            Http = new(Handler);
            Client = new(Options, Http);
        }
        public OpenAiResponsesModelOptions Options { get; }
        public CapturingHandler Handler { get; }
        public HttpClient Http { get; }
        public OpenAiResponsesModelClient Client { get; }
        public void Dispose() { Client.Dispose(); Http.Dispose(); }
    }

    private sealed class CapturingHandler(IEnumerable<string> responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Bodies { get; } = new();
        public List<string> Endpoints { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Disposed { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            Endpoints.Add(request.RequestUri!.AbsoluteUri);
            string body = _responses.Dequeue();
            return new(Status) { Content = new StringContent(body, Encoding.UTF8, body.StartsWith("event:", StringComparison.Ordinal) ? "text/event-stream" : "application/json") };
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private sealed class RepeatingHandler(string frame, int count) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new RepeatingStream(Encoding.UTF8.GetBytes(frame), count)) });
        }
    }

    // Generated lazily: the bound test transports over 32 MiB while retaining only one small frame.
    private sealed class RepeatingStream(byte[] frame, int remaining) : Stream
    {
        private int _remaining = remaining;
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_remaining == 0) return 0;
            int count = Math.Min(buffer.Length, frame.Length - _position);
            frame.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            if (_position == frame.Length) { _position = 0; _remaining--; }
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
