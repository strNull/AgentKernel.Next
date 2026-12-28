using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class OpenAiCompatibleThinkingOptionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultAndExplicitFalse_PreserveWireAndLegacySnapshotIdentity(bool stream)
    {
        using Handler handler = new();
        using HttpClient http = new(handler);
        OpenAiCompatibleModelOptions defaults = Options();
        Assert.False(defaults.DisableThinking);
        OpenAiCompatibleModelClient implicitClient = new(defaults, http);
        OpenAiCompatibleModelClient explicitClient = new(defaults with { DisableThinking = false }, http);
        ModelCompletionRequest request = Request(tools: false, jsonObject: false);

        await SendAsync(implicitClient, request, stream);
        await SendAsync(explicitClient, request, stream);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        using JsonDocument wire = JsonDocument.Parse(handler.Bodies[0]);
        Assert.False(wire.RootElement.TryGetProperty("thinking", out _));
        Assert.Equal(stream, wire.RootElement.TryGetProperty("stream", out _));
        Assert.Equal(stream ? 4 : 3, wire.RootElement.EnumerateObject().Count());
        ModelInputSnapshot implicitSnapshot = implicitClient.CreateInputSnapshot(request);
        ModelInputSnapshot explicitSnapshot = explicitClient.CreateInputSnapshot(request);
        Assert.Equal(Hash(defaults.Endpoint.AbsoluteUri), implicitSnapshot.ProviderConfigurationFingerprint);
        Assert.Equal(implicitSnapshot.ProviderConfigurationFingerprint, explicitSnapshot.ProviderConfigurationFingerprint);
        Assert.Equal(implicitSnapshot.Revision, explicitSnapshot.Revision);
        AssertSnapshotMatchesWire(implicitSnapshot, wire.RootElement, defaults.Endpoint);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OptIn_UsesSameControlAndSnapshotAcrossCompleteAndStream(bool tools, bool jsonObject)
    {
        using Handler handler = new();
        using HttpClient http = new(handler);
        OpenAiCompatibleModelOptions options = Options() with { DisableThinking = true };
        OpenAiCompatibleModelClient client = new(options, http);
        ModelCompletionRequest request = Request(tools, jsonObject);
        ModelInputSnapshot prepared = client.CreateInputSnapshot(request);

        ModelCompletionResponse response = await client.CompleteAsync(request);
        await SendAsync(client, request, stream: true);

        Assert.Equal(2, handler.Bodies.Count);
        JsonObject completeWire = JsonNode.Parse(handler.Bodies[0])!.AsObject();
        JsonObject streamWire = JsonNode.Parse(handler.Bodies[1])!.AsObject();
        Assert.True(streamWire["stream"]!.GetValue<bool>());
        streamWire.Remove("stream");
        Assert.Equal(completeWire.ToJsonString(), streamWire.ToJsonString());
        Assert.Equal("disabled", completeWire["thinking"]!["type"]!.GetValue<string>());
        Assert.Single(completeWire["thinking"]!.AsObject());
        Assert.Equal(tools, completeWire.ContainsKey("tools"));
        Assert.Equal(jsonObject, completeWire.ContainsKey("response_format"));
        if (jsonObject) Assert.Equal("json_object", completeWire["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal(prepared.Revision, response.InputSnapshot!.Revision);
        Assert.Equal(prepared.ProviderConfigurationFingerprint, response.InputSnapshot.ProviderConfigurationFingerprint);
        foreach (string body in handler.Bodies)
        {
            using JsonDocument wire = JsonDocument.Parse(body);
            AssertSnapshotMatchesWire(prepared, wire.RootElement, options.Endpoint);
        }
        Assert.Null(prepared.FullEstimate);
        Assert.DoesNotContain("synthetic-key", handler.Bodies[0]);
    }

    [Fact]
    public void OptIn_ChangesConfigurationIdentityWithoutCountingControlAsInputText()
    {
        using HttpClient http = new(new Handler());
        OpenAiCompatibleModelOptions options = Options() with { EnableAdvisoryUtf8ByteInputTokenHeuristic = true };
        OpenAiCompatibleModelClient defaults = new(options, http);
        OpenAiCompatibleModelClient disabled = new(options with { DisableThinking = true }, http);
        ModelCompletionRequest request = Request(tools: true, jsonObject: true);

        ModelInputSnapshot original = defaults.CreateInputSnapshot(request);
        ModelInputSnapshot changed = disabled.CreateInputSnapshot(request);
        Assert.NotEqual(original.ProviderConfigurationFingerprint, changed.ProviderConfigurationFingerprint);
        Assert.NotEqual(original.Revision, changed.Revision);
        Assert.Equal(original.Revision, defaults.CreateInputSnapshot(request).Revision);
        Assert.Equal(changed.Revision, disabled.CreateInputSnapshot(request).Revision);
        Assert.Equal(original.Components.Select(x => x.Fingerprint), changed.Components.Select(x => x.Fingerprint));
        Assert.Equal(original.FullEstimate!.TokenCount, changed.FullEstimate!.TokenCount);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, changed.FullEstimate.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, changed.FullEstimate.Confidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlledSingleSubmission_UsesSameOptInWireAndSnapshot(bool disableThinking)
    {
        using Handler normal = new();
        using HttpClient http = new(normal);
        OpenAiCompatibleModelOptions options = Options() with { DisableThinking = disableThinking };
        OpenAiCompatibleModelClient client = new(options, http);
        IControlledSingleSubmissionModelClient controlled = client;
        ModelCompletionRequest request = Request(tools: false, jsonObject: true) with
        {
            AssistantResponseRequirement = ModelAssistantResponseRequirement.SingleCompleteTextV1
        };
        ModelInputSnapshot prepared = controlled.CreateSingleSubmissionInputSnapshot(request);
        Handler controlledHandler = new();
        ModelCompletionResponse controlledResponse = await controlled.CompleteSingleSubmissionAsync(request,
            new SingleSubmissionModelTransport(() => controlledHandler), CancellationToken.None);
        Assert.Empty(normal.Bodies);
        ModelCompletionResponse ordinary = await client.CompleteAsync(request);

        Assert.Equal(Assert.Single(normal.Bodies), Assert.Single(controlledHandler.Bodies));
        Assert.Equal(prepared.Revision, ordinary.InputSnapshot!.Revision);
        Assert.Equal(prepared.Revision, controlledResponse.InputSnapshot!.Revision);
        using JsonDocument wire = JsonDocument.Parse(controlledHandler.Bodies[0]);
        Assert.Equal(disableThinking, wire.RootElement.TryGetProperty("thinking", out _));
        AssertSnapshotMatchesWire(prepared, wire.RootElement, options.Endpoint);
    }

    private static OpenAiCompatibleModelOptions Options() => new(
        new Uri("https://thinking-option.invalid/v1/chat/completions"), "synthetic-model", "synthetic-key",
        SupportsStructuredOutput: true);

    private static ModelCompletionRequest Request(bool tools, bool jsonObject)
    {
        DateTimeOffset now = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        AgentProfile agent = AgentProfile.CreateBasic("thinking-agent", "Thinking", "Return a JSON object.");
        SessionDescriptor session = new("thinking-session", agent.AgentId, now);
        ConversationThread thread = new("thinking-thread", session.SessionId, agent.AgentId, ConversationThreadStatus.Active, now, now);
        MultimodalMessage[] messages =
        [
            new("system", MessageRole.System, [new TextMessagePart(agent.SystemPrompt)], now),
            new("input", MessageRole.User, [new TextMessagePart("Synthetic input.")], now)
        ];
        ToolDefinition[] definitions = tools
            ? [new("synthetic.inspect", "Inspect", "Synthetic read-only inspection.", ToolRiskLevel.Low,
                ParametersJsonSchema: "{\"type\":\"object\",\"properties\":{}}", SideEffectKind: ToolSideEffectKind.None)]
            : [];
        return new(session, thread, agent, null, messages, new(messages, [], messages), [], definitions, 0,
            jsonObject ? ModelResponseFormat.JsonObject() : null);
    }

    private static async Task SendAsync(OpenAiCompatibleModelClient client, ModelCompletionRequest request, bool stream)
    {
        if (stream)
        {
            await foreach (AgentStreamEvent _ in client.CompleteStreamingAsync(request)) { }
        }
        else
        {
            await client.CompleteAsync(request);
        }
    }

    private static void AssertSnapshotMatchesWire(ModelInputSnapshot snapshot, JsonElement wire, Uri endpoint)
    {
        AssertComponents("messages", ModelInputComponentKind.Message);
        AssertComponents("tools", ModelInputComponentKind.Tool);
        ModelInputComponentSnapshot[] formats = snapshot.Components.Where(x => x.Kind == ModelInputComponentKind.ResponseFormat).ToArray();
        if (wire.TryGetProperty("response_format", out JsonElement format))
            Assert.Equal(Hash(format.GetRawText()), Assert.Single(formats).Fingerprint);
        else
            Assert.Empty(formats);
        string configuration = wire.TryGetProperty("thinking", out JsonElement thinking)
            ? JsonSerializer.Serialize(new { version = "openai-chat-thinking-control-v1", endpoint = endpoint.AbsoluteUri, thinking })
            : endpoint.AbsoluteUri;
        Assert.Equal(Hash(configuration), snapshot.ProviderConfigurationFingerprint);

        void AssertComponents(string property, ModelInputComponentKind kind)
        {
            ModelInputComponentSnapshot[] components = snapshot.Components.Where(x => x.Kind == kind).ToArray();
            if (!wire.TryGetProperty(property, out JsonElement array))
            {
                Assert.Empty(components);
                return;
            }
            Assert.Equal(array.EnumerateArray().Select(x => Hash(x.GetRawText())), components.Select(x => x.Fingerprint));
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class Handler : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            using JsonDocument wire = JsonDocument.Parse(body);
            bool streaming = wire.RootElement.TryGetProperty("stream", out JsonElement stream) && stream.GetBoolean();
            string response = streaming
                ? "data: {\"choices\":[{\"delta\":{\"content\":\"{}\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
                : "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{}\"},\"finish_reason\":\"stop\"}]}";
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, streaming ? "text/event-stream" : "application/json")
            };
        }
    }
}
