using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentDecisionCarrierProviderTests
{
    [Theory]
    [InlineData(false, "null")]
    [InlineData(false, "text")]
    [InlineData(false, "json-object")]
    [InlineData(true, "text")]
    [InlineData(true, "json-object")]
    public async Task StrictCarrier_PreservesCompleteTextAndOriginalWire_WithNoToolCapabilityRequired(
        bool supportsTools, string format)
    {
        const string completeText = "  {\"replyDrafts\":[\"蓝桥9274-今晚吃面\"],\"actions\":[]}\n";
        string body = TextResponse(completeText);
        using CarrierHandler handler = new(body);
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = Client(http, supportsTools: supportsTools,
            structuredOutput: format == "json-object");
        ModelCompletionRequest request = Request() with
        {
            ResponseFormat = format switch
            {
                "null" => null,
                "text" => ModelResponseFormat.Text(),
                _ => ModelResponseFormat.JsonObject()
            }
        };
        Assert.True(client.Capabilities.SupportsSingleCompleteTextResponseV1);
        Assert.Equal(supportsTools, client.Capabilities.SupportsToolCalling);
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(request);
        Assert.Null(client.EstimateInputTokens(request));
        ModelCompletionResponse response = await client.CompleteAsync(request);
        Assert.Equal(completeText, Assert.IsType<TextMessagePart>(Assert.Single(response.AssistantMessage!.Parts)).Text);
        Assert.Equal(MessageRole.Assistant, response.AssistantMessage.Role);
        Assert.Empty(response.ToolCalls);
        Assert.True(response.AssistantMessage.ToolCalls is null or { Count: 0 });
        Assert.Equal("stop", response.StopReason);
        Assert.Equal(snapshot.Revision, response.InputSnapshot!.Revision);
        Assert.Null(snapshot.FullEstimate);

        // The response guarantee is local validation, not an invented provider wire parameter.
        await client.CompleteAsync(request with { AssistantResponseRequirement = ModelAssistantResponseRequirement.Default });
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        using JsonDocument wire = JsonDocument.Parse(handler.Bodies[0]);
        Assert.False(wire.RootElement.TryGetProperty("tools", out _));
        Assert.False(wire.RootElement.TryGetProperty("tool_choice", out _));
        Assert.False(wire.RootElement.TryGetProperty("stream", out _));
        if (format == "json-object")
            Assert.Equal("json_object", wire.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        else
            Assert.False(wire.RootElement.TryGetProperty("response_format", out _));
        AssertSnapshotMatchesWire(snapshot, wire.RootElement);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"tool_calls\":[]")]
    [InlineData(",\"tool_calls\":null")]
    [InlineData(",\"tool_calls\":[],\"function_call\":null,\"refusal\":null")]
    public async Task StrictCarrier_AbsentOrExplicitlyEmptyCalls_DoNotInventAToolCall(string optionalFields)
    {
        using CarrierHandler handler = new(Response("{\"role\":\"assistant\",\"content\":\"\"" + optionalFields + "}"));
        using HttpClient http = new(handler);
        ModelCompletionResponse response = await Client(http).CompleteAsync(Request());
        Assert.NotNull(response.AssistantMessage);
        Assert.Equal("", Assert.IsType<TextMessagePart>(Assert.Single(response.AssistantMessage.Parts)).Text);
        Assert.Empty(response.ToolCalls);
    }

    [Theory]
    [MemberData(nameof(InvalidResponses))]
    public async Task StrictCarrier_RejectsAmbiguousPartialRefusedOrMixedResponses(string defect, string body)
    {
        Assert.False(string.IsNullOrWhiteSpace(defect));
        using CarrierHandler handler = new(body);
        using HttpClient http = new(handler);
        ModelProviderException error = await Assert.ThrowsAsync<ModelProviderException>(
            () => Client(http).CompleteAsync(Request()));
        Assert.DoesNotContain("sensitive-synthetic-response", error.Message);
        Assert.Single(handler.Bodies); // No implicit repair/retry or tool dispatch.
    }

    public static IEnumerable<object[]> InvalidResponses()
    {
        const string text = "\"sensitive-synthetic-response\"";
        const string validMessage = "{\"role\":\"assistant\",\"content\":" + text + "}";
        yield return ["invalid-json", "{\"choices\":["];
        yield return ["non-object-root", "[]"];
        yield return ["missing-choices", "{}"];
        yield return ["empty-choices", "{\"choices\":[]}"];
        yield return ["null-choices", "{\"choices\":null}"];
        yield return ["multiple-choices", "{\"choices\":[{\"message\":" + validMessage + ",\"finish_reason\":\"stop\"},{\"message\":" + validMessage + ",\"finish_reason\":\"stop\"}]}"];
        yield return ["missing-message", "{\"choices\":[{\"finish_reason\":\"stop\"}]}"];
        yield return ["null-message", Response("null")];
        yield return ["missing-role", Response("{\"content\":" + text + "}")];
        foreach (string role in new[] { "\"user\"", "\"Assistant\"", "null", "1" })
            yield return ["wrong-role-" + role, Response("{\"role\":" + role + ",\"content\":" + text + "}")];
        yield return ["missing-content", Response("{\"role\":\"assistant\"}")];
        foreach (string content in new[] { "null", "{}", "5", "[]", "[\"one\",\"two\"]", "[{\"type\":\"text\",\"text\":\"one\"}]", "[{\"type\":\"text\",\"text\":\"one\"},{\"type\":\"refusal\",\"refusal\":\"no\"}]" })
            yield return ["non-string-content-" + content, Response("{\"role\":\"assistant\",\"content\":" + content + "}")];
        foreach (string refusal in new[] { "\"\"", text, "false", "{}" })
            yield return ["refusal-" + refusal, Response(validMessage[..^1] + ",\"refusal\":" + refusal + "}")];
        foreach (string reason in new[] { "\"length\"", "\"content_filter\"", "\"tool_calls\"", "\"unknown\"", "\"Stop\"", "null", "1" })
            yield return ["non-complete-" + reason, Response(validMessage, reason)];
        yield return ["missing-finish-reason", "{\"choices\":[{\"message\":" + validMessage + "}]}"];
        foreach (string calls in new[] { "{}", "\"invalid\"", "false", "[{\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"effect_write\",\"arguments\":\"{}\"}}]" })
            yield return ["tool-calls-" + calls, Response(validMessage[..^1] + ",\"tool_calls\":" + calls + "}")];
        foreach (string legacy in new[] { "{}", "[]", "\"invalid\"", "{\"name\":\"effect_write\",\"arguments\":\"{}\"}" })
            yield return ["legacy-call-" + legacy, Response(validMessage[..^1] + ",\"function_call\":" + legacy + "}")];
        foreach (string callId in new[] { "null", "\"call\"" })
            yield return ["assistant-tool-call-id-" + callId, Response(validMessage[..^1] + ",\"tool_call_id\":" + callId + "}")];
        yield return ["duplicate-role", Response("{\"role\":\"user\",\"role\":\"assistant\",\"content\":" + text + "}")];
        yield return ["duplicate-content", Response(validMessage[..^1] + ",\"content\":\"last\"}")];
        yield return ["duplicate-tool-calls-hides-effect", Response(validMessage[..^1] + ",\"tool_calls\":[{\"id\":\"hidden-effect\"}],\"tool_calls\":[]}")];
        yield return ["duplicate-refusal-hides-denial", Response(validMessage[..^1] + ",\"refusal\":\"no\",\"refusal\":null}")];
        yield return ["duplicate-finish-reason", Response(validMessage).Replace("\"finish_reason\":", "\"finish_reason\":\"length\",\"finish_reason\":", StringComparison.Ordinal)];
        yield return ["duplicate-choices", Response(validMessage).Replace("\"choices\":", "\"choices\":[],\"choices\":", StringComparison.Ordinal)];
        yield return ["duplicate-in-nested-array", Response(validMessage[..^1] + ",\"annotations\":[{\"nested\":{\"id\":1,\"id\":2}}]}")];
    }

    [Theory]
    [InlineData("unknown-requirement")]
    [InlineData("available-tools")]
    [InlineData("tool-id-requirement")]
    [InlineData("json-schema")]
    [InlineData("unknown-format")]
    public async Task ConflictingRequest_IsRejectedBeforeHttpSnapshotOrEstimate(string conflict)
    {
        using CarrierHandler handler = new(TextResponse("received"));
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = Client(http, structuredOutput: true);
        ModelCompletionRequest request = conflict switch
        {
            "unknown-requirement" => Request() with { AssistantResponseRequirement = (ModelAssistantResponseRequirement)999 },
            "available-tools" => Request() with { AvailableTools = [AgentDecisionProtocol.CreateTool([DecisionProtocolFixture.Definition])] },
            "tool-id-requirement" => Request() with { RequireProviderToolCallIds = true },
            "json-schema" => Request() with { ResponseFormat = ModelResponseFormat.ForJsonSchema("proposal", "{\"type\":\"object\"}") },
            "unknown-format" => Request() with { ResponseFormat = new((ModelResponseFormatKind)999) },
            _ => throw new ArgumentOutOfRangeException(nameof(conflict))
        };
        Assert.Throws<InvalidOperationException>(() => client.CreateInputSnapshot(request));
        Assert.Throws<InvalidOperationException>(() => client.EstimateInputTokens(request));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteAsync(request));
        Assert.Empty(handler.Bodies);
    }

    [Theory]
    [InlineData(ModelAssistantResponseRequirement.SingleCompleteTextV1)]
    [InlineData((ModelAssistantResponseRequirement)999)]
    public async Task StrictOrUnknownRequirement_CannotEnterStreaming(ModelAssistantResponseRequirement requirement)
    {
        using CarrierHandler handler = new("data: [DONE]\n\n");
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = Client(http);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (AgentStreamEvent _ in client.CompleteStreamingAsync(Request() with { AssistantResponseRequirement = requirement })) { }
        });
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task JsonObject_StillRequiresExistingStructuredOutputCapability()
    {
        using CarrierHandler handler = new(TextResponse("{}"));
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = Client(http, structuredOutput: false);
        ModelCompletionRequest request = Request() with { ResponseFormat = ModelResponseFormat.JsonObject() };
        Assert.Throws<InvalidOperationException>(() => client.CreateInputSnapshot(request));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteAsync(request));
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task StrictCarrier_EstimateAndSnapshotUseTheSameUnchangedWireProjection()
    {
        using CarrierHandler handler = new(TextResponse("{}"));
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = Client(http, structuredOutput: true, advisoryEstimate: true);
        ModelCompletionRequest request = Request() with { ResponseFormat = ModelResponseFormat.JsonObject() };
        ModelInputTokenEstimate estimate = Assert.IsType<ModelInputTokenEstimate>(client.EstimateInputTokens(request));
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(request);
        ModelCompletionResponse response = await client.CompleteAsync(request);
        Assert.Equal(estimate.TokenCount, snapshot.FullEstimate!.TokenCount);
        Assert.Equal(estimate.TokenCount, response.InputSnapshot!.FullEstimate!.TokenCount);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, estimate.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, estimate.Confidence);
        using JsonDocument wire = JsonDocument.Parse(Assert.Single(handler.Bodies));
        AssertSnapshotMatchesWire(snapshot, wire.RootElement);
    }

    [Theory]
    [InlineData("content-array")]
    [InlineData("multiple-choices")]
    [InlineData("refusal")]
    [InlineData("duplicate-content")]
    [InlineData("legacy-call")]
    public async Task DefaultRequirement_KeepsLegacyParsingOutsideTheOptInContract(string shape)
    {
        string body = shape switch
        {
            "content-array" => Response("{\"role\":\"assistant\",\"content\":[{\"text\":\"first\"},{\"type\":\"unknown\"},{\"text\":\"second\"}]}"),
            "multiple-choices" => "{\"choices\":[{\"message\":{\"content\":\"first\"},\"finish_reason\":\"stop\"},{\"message\":{\"content\":\"second\"}}]}",
            "refusal" => Response("{\"role\":\"assistant\",\"content\":\"first\",\"refusal\":\"denied\"}"),
            "duplicate-content" => Response("{\"role\":\"assistant\",\"content\":\"first\",\"content\":\"second\"}"),
            "legacy-call" => Response("{\"role\":\"assistant\",\"content\":null,\"function_call\":{\"name\":\"effect_write\",\"arguments\":\"{}\"}}"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        using CarrierHandler handler = new(body);
        using HttpClient http = new(handler);
        ModelCompletionResponse response = await Client(http).CompleteAsync(Request() with { AssistantResponseRequirement = ModelAssistantResponseRequirement.Default });
        if (shape == "legacy-call")
        {
            Assert.Equal("effect_write", Assert.Single(response.ToolCalls).ToolId);
            Assert.False(string.IsNullOrWhiteSpace(response.ToolCalls[0].CallId));
        }
        else
        {
            Assert.Equal(shape switch
            {
                "content-array" => "first" + Environment.NewLine + "second",
                "duplicate-content" => "second",
                _ => "first"
            }, response.AssistantMessage!.GetPrimaryText());
        }
    }

    [Fact]
    public async Task StrictCarrier_ProviderErrorMessageDoesNotExposeResponseContent()
    {
        using CarrierHandler handler = new("{\"error\":{\"message\":\"sensitive-synthetic-response\"}}");
        using HttpClient http = new(handler);
        ModelProviderException error = await Assert.ThrowsAsync<ModelProviderException>(() => Client(http).CompleteAsync(Request()));
        Assert.DoesNotContain("sensitive-synthetic-response", error.Message);
        Assert.Single(handler.Bodies);
    }

    [Theory]
    [InlineData(ModelAssistantResponseRequirement.SingleCompleteTextV1, "snapshot")]
    [InlineData(ModelAssistantResponseRequirement.SingleCompleteTextV1, "estimate")]
    [InlineData(ModelAssistantResponseRequirement.SingleCompleteTextV1, "complete")]
    [InlineData(ModelAssistantResponseRequirement.SingleCompleteTextV1, "stream")]
    [InlineData((ModelAssistantResponseRequirement)999, "snapshot")]
    [InlineData((ModelAssistantResponseRequirement)999, "estimate")]
    [InlineData((ModelAssistantResponseRequirement)999, "complete")]
    [InlineData((ModelAssistantResponseRequirement)999, "stream")]
    public async Task Responses_UnsupportedRequirementFailsClosedAtEveryEntryWithoutHttp(
        ModelAssistantResponseRequirement requirement, string entry)
    {
        using CarrierHandler handler = new("{\"error\":\"must-not-be-contacted\"}");
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient client = new(new(new Uri("https://decision-carrier.invalid/v1/responses"),
            "synthetic-model", "synthetic-fixture-key"), http);
        ModelCompletionRequest request = Request() with { AssistantResponseRequirement = requirement };
        Assert.False(client.Capabilities.SupportsSingleCompleteTextResponseV1);
        ModelProviderException error;
        switch (entry)
        {
            case "snapshot":
                error = Assert.Throws<ModelProviderException>(() => client.CreateInputSnapshot(request));
                break;
            case "estimate":
                error = Assert.Throws<ModelProviderException>(() => client.EstimateInputTokens(request));
                break;
            case "complete":
                error = await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(request));
                break;
            case "stream":
                error = await Assert.ThrowsAsync<ModelProviderException>(async () =>
                {
                    await foreach (AgentStreamEvent _ in client.CompleteStreamingAsync(request)) { }
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(entry));
        }
        Assert.Equal("The requested assistant response requirement is not supported by the Responses adapter.", error.Message);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public void Responses_DefaultEstimateRemainsUnknownWithoutRequiringProjection()
    {
        using CarrierHandler handler = new("{}");
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient client = new(new(new Uri("https://decision-carrier.invalid/v1/responses"),
            "synthetic-model", "synthetic-fixture-key", SupportsToolCalling: false), http);
        // This tool definition would fail Prepare for this configuration. Default estimation still
        // reports unknown, rather than acquiring new projection behavior through the new guard.
        ModelCompletionRequest request = Request() with
        {
            AssistantResponseRequirement = ModelAssistantResponseRequirement.Default,
            AvailableTools = [AgentDecisionProtocol.CreateTool([DecisionProtocolFixture.Definition])]
        };
        Assert.Null(client.EstimateInputTokens(request));
        Assert.Empty(handler.Bodies);
    }

    private static OpenAiCompatibleModelClient Client(HttpClient http, bool supportsTools = false,
        bool structuredOutput = false, bool advisoryEstimate = false) => new(
        new(new Uri("https://decision-carrier.invalid/v1/chat/completions"), "synthetic-model", "synthetic-fixture-key",
            SupportsToolCalling: supportsTools, SupportsStructuredOutput: structuredOutput,
            EnableAdvisoryUtf8ByteInputTokenHeuristic: advisoryEstimate), http);

    private static ModelCompletionRequest Request()
    {
        DateTimeOffset now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        AgentProfile agent = AgentProfile.CreateBasic("carrier-agent", "Carrier", "Return a proposal envelope.");
        SessionDescriptor session = new("carrier-session", agent.AgentId, now);
        ConversationThread thread = new("carrier-thread", session.SessionId, agent.AgentId, ConversationThreadStatus.Active, now, now);
        MultimodalMessage[] messages =
        [
            new("system", MessageRole.System, [new TextMessagePart(agent.SystemPrompt)], now),
            new("input", MessageRole.User, [new TextMessagePart("Synthetic input.")], now)
        ];
        return new(session, thread, agent, null, messages, new(messages, [], messages), [], [], 1)
        {
            AssistantResponseRequirement = ModelAssistantResponseRequirement.SingleCompleteTextV1
        };
    }

    private static string TextResponse(string content) => Response("{\"role\":\"assistant\",\"content\":" + JsonSerializer.Serialize(content) + "}");
    private static string Response(string message, string reason = "\"stop\"") =>
        "{\"choices\":[{\"message\":" + message + ",\"finish_reason\":" + reason + "}]}";

    private static void AssertSnapshotMatchesWire(ModelInputSnapshot snapshot, JsonElement wire)
    {
        JsonElement[] messages = wire.GetProperty("messages").EnumerateArray().ToArray();
        ModelInputComponentSnapshot[] components = snapshot.Components.Where(x => x.Kind == ModelInputComponentKind.Message).ToArray();
        Assert.Equal(messages.Length, components.Length);
        for (int index = 0; index < messages.Length; index++)
            Assert.Equal(Hash(messages[index].GetRawText()), components[index].Fingerprint);
        ModelInputComponentSnapshot[] formats = snapshot.Components.Where(x => x.Kind == ModelInputComponentKind.ResponseFormat).ToArray();
        if (wire.TryGetProperty("response_format", out JsonElement format))
            Assert.Equal(Hash(format.GetRawText()), Assert.Single(formats).Fingerprint);
        else
            Assert.Empty(formats);
        Assert.DoesNotContain(snapshot.Components, x => x.Kind == ModelInputComponentKind.Tool);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class CarrierHandler(string body) : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
