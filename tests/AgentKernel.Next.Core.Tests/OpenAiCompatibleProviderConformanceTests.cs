using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class OpenAiCompatibleProviderConformanceTests
{
    [Fact]
    public void Capabilities_ExposeConfiguredModelFeatures()
    {
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key",
                SupportsStreaming: false,
                SupportsToolCalling: true,
                SupportsVision: false,
                SupportsStructuredOutput: true,
                MaxInputTokens: 128000,
                MaxOutputTokens: 8192));

        ModelClientCapabilities capabilities = client.Capabilities;

        Assert.Equal("OpenAICompatible", capabilities.ProviderName);
        Assert.Equal("test-model", capabilities.ModelName);
        Assert.False(capabilities.SupportsStreaming);
        Assert.True(capabilities.SupportsToolCalling);
        Assert.False(capabilities.SupportsVision);
        Assert.True(capabilities.SupportsStructuredOutput);
        Assert.Equal(128000, capabilities.MaxInputTokens);
        Assert.Equal(8192, capabilities.MaxOutputTokens);
        Assert.Equal(ModelToolCallFormat.OpenAiChatTools, capabilities.ToolCallFormat);
        Assert.Equal(ModelVisionInputFormat.None, capabilities.VisionInputFormat);
        Assert.Equal(ModelStructuredOutputFormat.OpenAiResponseFormat, capabilities.StructuredOutputFormat);
        Assert.Equal("https://example.test/v1/chat/completions", capabilities.Metadata?[ModelClientCapabilityMetadataKeys.Endpoint]);
    }

    [Fact]
    public void EstimateInputTokens_WithoutExplicitAdvisoryOptInReturnsUnknown()
    {
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "unverified-model",
                "test-key"));
        ModelCompletionRequest request = CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]);

        ModelInputSnapshot snapshot = client.CreateInputSnapshot(request);

        Assert.Null(client.EstimateInputTokens(request));
        Assert.Null(snapshot.FullEstimate);
        Assert.All(snapshot.Components, component => Assert.Null(component.Estimate));
        Assert.Equal("identity-only", snapshot.Metadata?["coverage"]);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.ProviderConfigurationFingerprint));
    }

    [Fact]
    public void CreateInputSnapshot_UsesStableProviderWireIdentityAndAccountsForToolsAndSchema()
    {
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key",
                SupportsStructuredOutput: true,
                EnableAdvisoryUtf8ByteInputTokenHeuristic: true));
        ModelCompletionRequest request = CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")],
            [new ToolDefinition(
                "desktop.shell",
                "Shell",
                "Run a command.",
                ToolRiskLevel.High,
                ParametersJsonSchema: """{"type":"object","properties":{"command":{"type":"string"}}}""")],
            ModelResponseFormat.ForJsonSchema(
                "answer",
                """{"type":"object","properties":{"answer":{"type":"string"}}}"""));

        ModelInputSnapshot first = client.CreateInputSnapshot(request);
        ModelInputSnapshot second = client.CreateInputSnapshot(request);
        ModelInputSnapshot changed = client.CreateInputSnapshot(
            request with
            {
                Messages = request.Messages
                    .Append(MultimodalMessageFactory.Text(MessageRole.User, "changed"))
                    .ToArray()
            });

        Assert.Equal(first.Revision, second.Revision);
        Assert.NotEqual(first.Revision, changed.Revision);
        Assert.Equal("OpenAICompatible", first.ProviderName);
        Assert.Equal("test-model", first.ModelName);
        Assert.Equal("openai-chat-completions-input-v1", first.ProjectionVersion);
        Assert.NotNull(first.FullEstimate);
        Assert.True(first.FullEstimate.TokenCount > 0);
        Assert.Equal("utf8-byte-heuristic", first.FullEstimate.Metadata?["method"]);
        Assert.Equal("coarse-heuristic", first.FullEstimate.Metadata?["uncertainty"]);
        Assert.Equal("advisory", first.FullEstimate.Metadata?["enforcement"]);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, first.FullEstimate.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, first.FullEstimate.Confidence);
        Assert.All(
            first.Components,
            component => Assert.Equal(ModelInputComponentEstimateRole.Standalone, component.EstimateRole));
        Assert.All(
            first.Components.Where(component => component.Estimate is not null),
            component => Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, component.Estimate!.Enforcement));
        Assert.Contains(first.Components, component => component.Kind == ModelInputComponentKind.Tool);
        Assert.Contains(first.Components, component => component.Kind == ModelInputComponentKind.ResponseFormat);
        Assert.Equal(2, first.Components.Count(component => component.Kind == ModelInputComponentKind.Message));
        Assert.All(first.Components, component => Assert.Matches("^[0-9a-f]{64}$", component.Fingerprint));
    }

    [Fact]
    public void CreateInputSnapshot_PreservesIdentityButLeavesImageTokenCountUnknown()
    {
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key",
                SupportsVision: true,
                EnableAdvisoryUtf8ByteInputTokenHeuristic: true));
        MultimodalMessage imageMessage = new(
            "image-message",
            MessageRole.User,
            new MessagePart[]
            {
                new TextMessagePart("inspect"),
                new ImageMessagePart("image/png", [1, 2, 3], "screen")
            },
            DateTimeOffset.UtcNow);

        ModelInputSnapshot snapshot = client.CreateInputSnapshot(CreateRequest([imageMessage]));

        Assert.Matches("^[0-9a-f]{64}$", snapshot.Revision);
        Assert.Null(snapshot.FullEstimate);
        Assert.Contains(
            snapshot.Components,
            component => component.Kind == ModelInputComponentKind.Message &&
                         component.Estimate is null);
        Assert.Equal("partial-identity-only", snapshot.Metadata?["coverage"]);
    }

    [Fact]
    public void CreateInputSnapshot_DistinguishesProviderEndpointConfiguration()
    {
        OpenAiCompatibleModelClient firstClient = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://first.example.test/v1/chat/completions"),
                "same-model-alias",
                "test-key"));
        OpenAiCompatibleModelClient secondClient = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://second.example.test/v1/chat/completions"),
                "same-model-alias",
                "test-key"));
        ModelCompletionRequest request = CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]);

        ModelInputSnapshot first = firstClient.CreateInputSnapshot(request);
        ModelInputSnapshot second = secondClient.CreateInputSnapshot(request);

        Assert.NotEqual(first.ProviderConfigurationFingerprint, second.ProviderConfigurationFingerprint);
        Assert.NotEqual(first.Revision, second.Revision);
    }

    [Fact]
    public void CreateInputSnapshot_RevisionCoversAllProviderVisibleInputClasses()
    {
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "unverified-model",
                "test-key",
                SupportsStructuredOutput: true));
        ToolDefinition baseTool = new(
            "desktop.shell",
            "Shell",
            "Run a command.",
            ToolRiskLevel.High,
            ParametersJsonSchema: """{"type":"object","properties":{"command":{"type":"string"}}}""");
        ModelResponseFormat baseFormat = ModelResponseFormat.ForJsonSchema(
            "answer",
            """{"type":"object","properties":{"answer":{"type":"string"}}}""");
        ModelCompletionRequest baselineRequest = CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")],
            [baseTool],
            baseFormat);
        ModelInputSnapshot baseline = client.CreateInputSnapshot(baselineRequest);

        MultimodalMessage[] changedSystemMessages = baselineRequest.Messages.ToArray();
        changedSystemMessages[0] = MultimodalMessageFactory.Text(
            MessageRole.System,
            "Changed system, persona, skill, memory, or evidence projection.");
        ModelInputSnapshot changedSystem = client.CreateInputSnapshot(
            baselineRequest with { Messages = changedSystemMessages });
        ModelInputSnapshot changedHistory = client.CreateInputSnapshot(
            baselineRequest with
            {
                Messages = baselineRequest.Messages
                    .Append(MultimodalMessageFactory.Text(MessageRole.Assistant, "history addition"))
                    .ToArray()
            });
        ModelInputSnapshot changedToolResult = client.CreateInputSnapshot(
            baselineRequest with
            {
                Messages = baselineRequest.Messages
                    .Append(MultimodalMessageFactory.ToolResult(
                        new ToolResult("call-1", "desktop.shell", true, "tool output")))
                    .ToArray()
            });
        ModelInputSnapshot changedToolSchema = client.CreateInputSnapshot(
            CreateRequest(
                [MultimodalMessageFactory.Text(MessageRole.User, "hello")],
                [baseTool with
                {
                    ParametersJsonSchema =
                        """{"type":"object","properties":{"script":{"type":"string"}}}"""
                }],
                baseFormat));
        ModelInputSnapshot changedResponseSchema = client.CreateInputSnapshot(
            CreateRequest(
                [MultimodalMessageFactory.Text(MessageRole.User, "hello")],
                [baseTool],
                ModelResponseFormat.ForJsonSchema(
                    "answer",
                    """{"type":"object","properties":{"result":{"type":"number"}}}""")));

        Assert.All(
            new[]
            {
                changedSystem,
                changedHistory,
                changedToolResult,
                changedToolSchema,
                changedResponseSchema
            },
            changed => Assert.NotEqual(baseline.Revision, changed.Revision));
        Assert.All(
            new[]
            {
                baseline,
                changedSystem,
                changedHistory,
                changedToolResult,
                changedToolSchema,
                changedResponseSchema
            },
            snapshot => Assert.Null(snapshot.FullEstimate));
    }

    [Fact]
    public async Task CompleteAsync_SendsRequiredChatCompletionEnvelope()
    {
        CapturingHandler handler = new(SuccessResponse("ready"));
        OpenAiCompatibleModelClient client = CreateClient(handler);

        await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") },
            new[] { new ToolDefinition("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.High) }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement root = document.RootElement;

        Assert.Equal("test-model", root.GetProperty("model").GetString());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("user", root.GetProperty("messages")[1].GetProperty("role").GetString());
        Assert.Equal("function", root.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("desktop_shell", root.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public async Task CompleteAsync_SerializesMultimodalContentIntoOpenAiContentParts()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler);
        MultimodalMessage userMessage = new(
            "message-multimodal",
            MessageRole.User,
            new MessagePart[]
            {
                new TextMessagePart("inspect this"),
                new ImageMessagePart("image/png", new byte[] { 1, 2, 3 }, "screen.png"),
                new FileReferenceMessagePart("C:/tmp/build.log", "build log")
            },
            DateTimeOffset.UtcNow);

        await client.CompleteAsync(CreateRequest(new[] { userMessage }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement content = document.RootElement.GetProperty("messages")[1].GetProperty("content");

        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        Assert.StartsWith("data:image/png;base64,", content[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Contains("C:/tmp/build.log", content[2].GetProperty("text").GetString());
    }

    [Fact]
    public async Task CompleteAsync_ProjectsToolRuntimeImageAsFollowingUserMultimodalMessage()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler);
        byte[] imageData = { 1, 2, 3 };
        TextMessagePart toolText = new("captured");
        ImageMessagePart image = new("image/png", imageData, "observation");
        MultimodalMessage toolMessage = new(
            "message-tool-observation",
            MessageRole.Tool,
            new MessagePart[] { toolText, image },
            DateTimeOffset.UtcNow,
            "test.observe",
            "call-observe");

        await client.CompleteAsync(CreateRequest(new[] { toolMessage }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement messages = document.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        JsonElement serializedTool = messages[1];
        JsonElement runtimeObservation = messages[2];

        Assert.Equal("tool", serializedTool.GetProperty("role").GetString());
        Assert.Equal("call-observe", serializedTool.GetProperty("tool_call_id").GetString());
        Assert.Equal(JsonValueKind.String, serializedTool.GetProperty("content").ValueKind);
        Assert.Equal("captured", serializedTool.GetProperty("content").GetString());

        Assert.Equal("user", runtimeObservation.GetProperty("role").GetString());
        Assert.False(runtimeObservation.TryGetProperty("tool_call_id", out _));
        JsonElement content = runtimeObservation.GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Contains("Runtime-only observation", content[0].GetProperty("text").GetString());
        Assert.Equal("image_url", content[1].GetProperty("type").GetString());
        Assert.Equal(
            "data:image/png;base64,AQID",
            content[1].GetProperty("image_url").GetProperty("url").GetString());

        Assert.Equal(2, toolMessage.Parts.Count);
        Assert.Same(toolText, toolMessage.Parts[0]);
        Assert.Same(image, toolMessage.Parts[1]);
        Assert.Equal(new byte[] { 1, 2, 3 }, imageData);
    }

    [Fact]
    public async Task CompleteAsync_PreservesRuntimeObservationPartOrder()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler);
        MultimodalMessage toolMessage = new(
            "message-ordered-observation",
            MessageRole.Tool,
            new MessagePart[]
            {
                new TextMessagePart("observed"),
                new ImageMessagePart("image/png", new byte[] { 1 }, "first"),
                new BinaryMessagePart("application/octet-stream", new byte[] { 2, 3 }, "second", "binary two"),
                new ImageMessagePart("image/jpeg", new byte[] { 4 }, "third")
            },
            DateTimeOffset.UtcNow,
            "test.observe",
            "call-ordered");

        await client.CompleteAsync(CreateRequest(new[] { toolMessage }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement content = document.RootElement.GetProperty("messages")[2].GetProperty("content");

        Assert.Equal(4, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal(
            "data:image/png;base64,AQ==",
            content[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("text", content[2].GetProperty("type").GetString());
        Assert.Contains("name=second", content[2].GetProperty("text").GetString());
        Assert.Contains("bytes=2", content[2].GetProperty("text").GetString());
        Assert.Equal(
            "data:image/jpeg;base64,BA==",
            content[3].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task CompleteAsync_KeepsMultiToolResultsContiguousBeforeRuntimeObservation()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler);
        ToolCall callA = new("call-a", "test.observe", "{}");
        ToolCall callB = new("call-b", "test.observe", "{}");
        MultimodalMessage assistant = MultimodalMessageFactory.Text(
            MessageRole.Assistant,
            string.Empty,
            toolCalls: new[] { callA, callB });
        MultimodalMessage toolA = new(
            "message-tool-a",
            MessageRole.Tool,
            new MessagePart[]
            {
                new TextMessagePart("a"),
                new ImageMessagePart("image/png", new byte[] { 1 }, "observation")
            },
            DateTimeOffset.UnixEpoch,
            callA.ToolId,
            callA.CallId);
        MultimodalMessage toolB = MultimodalMessageFactory.ToolResult(
            new ToolResult(callB.CallId, callB.ToolId, true, "b"));
        ModelCompletionRequest request = CreateRequest(new[] { assistant, toolA, toolB });

        ProviderMessageProtocol.Validate(request.Messages);
        await client.CompleteAsync(request);

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement messages = document.RootElement.GetProperty("messages");
        Assert.Equal(5, messages.GetArrayLength());
        Assert.Equal(
            new[] { "system", "assistant", "tool", "tool", "user" },
            messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("call-a", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("call-b", messages[3].GetProperty("tool_call_id").GetString());
        Assert.Contains(
            "Runtime-only observation",
            messages[4].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Convergence_InputSnapshotFingerprintsExactlyMatchFinalProtocolSafeWireComponents()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsStructuredOutput: true);
        ToolCall callA = new("call-snapshot-a", "test.observe", "{}");
        ToolCall callB = new("call-snapshot-b", "test.observe", "{}");
        MultimodalMessage assistant = MultimodalMessageFactory.Text(
            MessageRole.Assistant,
            "",
            toolCalls: new[] { callA, callB });
        MultimodalMessage toolA = new(
            "message-snapshot-tool-a",
            MessageRole.Tool,
            new MessagePart[]
            {
                new TextMessagePart("a"),
                new ImageMessagePart("image/png", new byte[] { 1 }, "observation")
            },
            DateTimeOffset.UnixEpoch,
            callA.ToolId,
            callA.CallId);
        MultimodalMessage toolB = MultimodalMessageFactory.ToolResult(
            new ToolResult(callB.CallId, callB.ToolId, true, "b"));
        ToolDefinition definition = new(
            "test.observe",
            "Observe",
            "Observe the runtime.",
            ToolRiskLevel.Low,
            ParametersJsonSchema: """{"type":"object","properties":{"target":{"type":"string"}}}""");
        ModelResponseFormat responseFormat = ModelResponseFormat.ForJsonSchema(
            "convergence_answer",
            """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"]}""");
        ModelCompletionRequest request = CreateRequest(
            new[] { assistant, toolA, toolB },
            new[] { definition },
            responseFormat);

        ProviderMessageProtocol.Validate(request.Messages);
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(request);
        await client.CompleteAsync(request);

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement root = document.RootElement;
        JsonElement messages = root.GetProperty("messages");
        Assert.Equal(
            new[] { "system", "assistant", "tool", "tool", "user" },
            messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(
            new[] { "call-snapshot-a", "call-snapshot-b" },
            messages[1].GetProperty("tool_calls").EnumerateArray()
                .Select(toolCall => toolCall.GetProperty("id").GetString()));
        Assert.Equal("call-snapshot-a", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("call-snapshot-b", messages[3].GetProperty("tool_call_id").GetString());
        JsonElement wireTool = root.GetProperty("tools")[0];
        Assert.Equal("function", wireTool.GetProperty("type").GetString());
        Assert.Equal(
            "string",
            wireTool.GetProperty("function").GetProperty("parameters")
                .GetProperty("properties").GetProperty("target").GetProperty("type").GetString());
        JsonElement wireResponseFormat = root.GetProperty("response_format");
        Assert.Equal("json_schema", wireResponseFormat.GetProperty("type").GetString());
        Assert.Equal(
            "convergence_answer",
            wireResponseFormat.GetProperty("json_schema").GetProperty("name").GetString());
        Assert.Equal(
            "answer",
            wireResponseFormat.GetProperty("json_schema").GetProperty("schema")
                .GetProperty("required")[0].GetString());

        List<(ModelInputComponentKind Kind, JsonElement Element)> wireComponents = new();
        wireComponents.AddRange(root.GetProperty("tools").EnumerateArray()
            .Select(element => (ModelInputComponentKind.Tool, element)));
        wireComponents.Add((ModelInputComponentKind.ResponseFormat, root.GetProperty("response_format")));
        wireComponents.AddRange(messages.EnumerateArray()
            .Select(element => (ModelInputComponentKind.Message, element)));

        Assert.Equal(wireComponents.Count, snapshot.Components.Count);
        for (int index = 0; index < wireComponents.Count; index++)
        {
            Assert.Equal(wireComponents[index].Kind, snapshot.Components[index].Kind);
            Assert.Equal(Fingerprint(wireComponents[index].Element), snapshot.Components[index].Fingerprint);
        }
    }

    [Fact]
    public async Task MixedAuthorityDerivedAndExecutedCompletions_InputSnapshotExactlyMatchesFinalWire()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler);
        ToolCall rejectedCall = new("call-authority-wire", "test.observe", "{}");
        ToolCall executedCall = new("call-executed-wire", "test.observe", "{}");
        MultimodalMessage assistant = new(
            "assistant-authority-wire",
            MessageRole.Assistant,
            new MessagePart[] { new TextMessagePart(string.Empty) },
            DateTimeOffset.UnixEpoch,
            ToolCalls: new[] { rejectedCall, executedCall });
        AuthoritativeToolCallProtocolCompletion completion = new(
            assistant.MessageId,
            rejectedCall.CallId,
            rejectedCall.ToolId,
            "approval-authority-wire",
            AuthoritativeToolCallDisposition.RejectedBeforeExecution,
            ToolCallProtocolCompletionSource.ApprovalDecision,
            ApprovalResolutionCodes.Rejected,
            DateTimeOffset.UnixEpoch.AddSeconds(1));
        MultimodalMessage executed = MultimodalMessageFactory.ToolResult(
            new ToolResult(executedCall.CallId, executedCall.ToolId, true, "executed"));
        ModelCompletionRequest request = CreateRequest(
            new[] { assistant, completion.ToProviderMessage(), executed });

        ProviderMessageProtocol.Validate(request.Messages);
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(request);
        await client.CompleteAsync(request);

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement messages = document.RootElement.GetProperty("messages");
        Assert.Equal(new[] { "system", "assistant", "tool", "tool" }, messages.EnumerateArray()
            .Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(rejectedCall.CallId, messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal(executedCall.CallId, messages[3].GetProperty("tool_call_id").GetString());
        Assert.Contains("rejected", messages[2].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Contains("No tool was run.", messages[2].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("executed", messages[3].GetProperty("content").GetString());

        JsonElement[] wireMessages = messages.EnumerateArray().ToArray();
        Assert.Equal(wireMessages.Length, snapshot.Components.Count);
        for (int index = 0; index < wireMessages.Length; index++)
        {
            Assert.Equal(ModelInputComponentKind.Message, snapshot.Components[index].Kind);
            Assert.Equal(Fingerprint(wireMessages[index]), snapshot.Components[index].Fingerprint);
        }
    }

    [Fact]
    public async Task CompleteAsync_SerializesJsonObjectResponseFormat()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsStructuredOutput: true);

        await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "return json") },
            responseFormat: ModelResponseFormat.JsonObject("Return only JSON.")));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement root = document.RootElement;

        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Contains(
            "Return only JSON.",
            root.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task CompleteAsync_SerializesJsonSchemaResponseFormat()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsStructuredOutput: true);

        await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "return schema") },
            responseFormat: ModelResponseFormat.ForJsonSchema(
                "status_response",
                """
                {
                  "type": "object",
                  "properties": {
                    "status": { "type": "string" }
                  },
                  "required": ["status"],
                  "additionalProperties": false
                }
                """)));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement responseFormat = document.RootElement.GetProperty("response_format");
        JsonElement jsonSchema = responseFormat.GetProperty("json_schema");

        Assert.Equal("json_schema", responseFormat.GetProperty("type").GetString());
        Assert.Equal("status_response", jsonSchema.GetProperty("name").GetString());
        Assert.True(jsonSchema.GetProperty("strict").GetBoolean());
        Assert.Equal("object", jsonSchema.GetProperty("schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task CompleteAsync_RejectsStructuredOutputWhenCapabilityIsDisabled()
    {
        CapturingHandler handler = new(SuccessResponse("""{"status":"ok"}"""));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsStructuredOutput: false);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CompleteAsync(CreateRequest(
                new[] { MultimodalMessageFactory.Text(MessageRole.User, "return json") },
                responseFormat: ModelResponseFormat.JsonObject())));

        Assert.Contains("structured output", exception.Message);
    }

    [Fact]
    public async Task CompleteAsync_ParsesLegacyFunctionCallAsToolCall()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": null,
                    "function_call": {
                      "name": "desktop_shell",
                      "arguments": "{\"command\":\"dir\"}"
                    }
                  },
                  "finish_reason": "function_call"
                }
              ]
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "list") },
            new[] { new ToolDefinition("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.High) }));

        ToolCall toolCall = Assert.Single(response.ToolCalls);
        Assert.Equal("desktop.shell", toolCall.ToolId);
        Assert.Equal("{\"command\":\"dir\"}", toolCall.ArgumentsJson);
        Assert.Equal("function_call", response.StopReason);
    }

    [Fact]
    public async Task CompleteAsync_ParsesArrayContentText()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": [
                      { "type": "text", "text": "first" },
                      { "type": "text", "content": "second" }
                    ]
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") }));

        Assert.Equal($"first{Environment.NewLine}second", response.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task CompleteAsync_ParsesLmStudioExtendedResponse()
    {
        CapturingHandler handler = new(
            """
            {
              "id": "chatcmpl-x7rut0bwtvrdzglfqmkoyr",
              "object": "chat.completion",
              "created": 1784832091,
              "model": "dolphin-2.1-mistral-7b",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": "本地模型已接通",
                    "reasoning_content": "",
                    "tool_calls": []
                  },
                  "logprobs": null,
                  "finish_reason": "length"
                }
              ],
              "usage": {
                "prompt_tokens": 10,
                "completion_tokens": 20,
                "total_tokens": 30,
                "completion_tokens_details": {
                  "reasoning_tokens": 0
                }
              },
              "stats": {},
              "system_fingerprint": "dolphin-2.1-mistral-7b"
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal("本地模型已接通", response.AssistantMessage?.GetPrimaryText());
        Assert.Empty(response.ToolCalls);
        Assert.Equal("length", response.StopReason);
    }

    [Fact]
    public async Task CompleteAsync_ParsesProviderReportedActualUsage()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 10,
                "prompt_tokens_details": {
                  "cached_tokens": 4,
                  "cache_write_tokens": 2
                },
                "completion_tokens": 20,
                "completion_tokens_details": {
                  "reasoning_tokens": 6
                },
                "total_tokens": 30
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal(
            new ModelProviderReportedTokenUsage(
                InputTokens: 10,
                CachedInputTokens: 4,
                CacheWriteInputTokens: 2,
                OutputTokens: 20,
                ReasoningTokens: 6,
                TotalTokens: 30),
            response.ProviderReportedUsage);
    }

    [Fact]
    public async Task CompleteAsync_ParsesResponsesStyleUsageAliases()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "input_tokens": 14,
                "input_tokens_details": {
                  "cached_tokens": 5,
                  "cache_write_tokens": 3
                },
                "output_tokens": 9,
                "output_tokens_details": {
                  "reasoning_tokens": 4
                },
                "total_tokens": 23
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal(
            new ModelProviderReportedTokenUsage(
                InputTokens: 14,
                CachedInputTokens: 5,
                CacheWriteInputTokens: 3,
                OutputTokens: 9,
                ReasoningTokens: 4,
                TotalTokens: 23),
            response.ProviderReportedUsage);
    }

    [Fact]
    public async Task CompleteAsync_IsolatesConflictingUsageAliases()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 10,
                "input_tokens": 11,
                "completion_tokens": 5,
                "total_tokens": 15
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Null(response.ProviderReportedUsage?.InputTokens);
        Assert.Equal(5L, response.ProviderReportedUsage?.OutputTokens);
        Assert.Equal(15L, response.ProviderReportedUsage?.TotalTokens);
    }

    [Fact]
    public async Task CompleteAsync_PreservesProviderReportedTotalWithoutRecomputing()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 10,
                "completion_tokens": 20,
                "total_tokens": 99
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal(99L, response.ProviderReportedUsage?.TotalTokens);
    }

    [Fact]
    public async Task CompleteAsync_IgnoresMalformedUsageWithoutDiscardingSuccessfulContent()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "still usable" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": -1,
                "completion_tokens": 9223372036854775808,
                "total_tokens": "unknown"
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal("still usable", response.AssistantMessage?.GetPrimaryText());
        Assert.Null(response.ProviderReportedUsage);
    }

    [Fact]
    public async Task CompleteAsync_IsolatesMalformedUsageDetailFromValidCounts()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 10,
                "completion_tokens": 20,
                "completion_tokens_details": {
                  "reasoning_tokens": -1
                },
                "total_tokens": 30
              }
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Equal(10L, response.ProviderReportedUsage?.InputTokens);
        Assert.Equal(20L, response.ProviderReportedUsage?.OutputTokens);
        Assert.Null(response.ProviderReportedUsage?.ReasoningTokens);
        Assert.Equal(30L, response.ProviderReportedUsage?.TotalTokens);
    }

    [Fact]
    public async Task CompleteAsync_AllowsNullContentEmptyToolCallsAndNullFinishReason()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": null,
                    "tool_calls": []
                  },
                  "logprobs": null,
                  "finish_reason": null
                }
              ]
            }
            """);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        Assert.Null(response.AssistantMessage);
        Assert.Empty(response.ToolCalls);
        Assert.Null(response.StopReason);
        Assert.Null(response.ProviderReportedUsage);
    }

    [Fact]
    public async Task CompleteAsync_DoesNotSendToolsWhenToolCallingCapabilityIsDisabled()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsToolCalling: false);

        await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")],
            [new ToolDefinition("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.High)]));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        Assert.False(document.RootElement.TryGetProperty("tools", out _));
        Assert.False(document.RootElement.TryGetProperty("tool_choice", out _));
    }

    [Fact]
    public async Task CompleteAsync_SendsConfiguredMaxOutputTokens()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, maxOutputTokens: 768);

        await client.CompleteAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        Assert.Equal(768, document.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task CompleteAsync_RejectsImageContentWhenVisionCapabilityIsDisabled()
    {
        CapturingHandler handler = new(SuccessResponse("ok"));
        OpenAiCompatibleModelClient client = CreateClient(handler, supportsVision: false);
        MultimodalMessage message = new(
            "image-message",
            MessageRole.User,
            [
                new TextMessagePart("describe"),
                new ImageMessagePart("image/png", [1, 2, 3], "screen.png")
            ],
            DateTimeOffset.UtcNow);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CompleteAsync(CreateRequest([message])));

        Assert.Contains("vision", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, handler.RequestBody);
    }

    [Fact]
    public async Task CompleteAsync_ReportsOpenAiErrorObjectEvenWhenHttpStatusIsSuccess()
    {
        CapturingHandler handler = new(
            """{"error":"Unexpected endpoint or method. (POST /v1)"}""");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => client.CompleteAsync(CreateRequest(
                [MultimodalMessageFactory.Text(MessageRole.User, "hello")])));

        Assert.Contains("Unexpected endpoint or method", exception.Message);
        Assert.Contains("POST /v1", exception.ResponseBody);
    }

    [Fact]
    public async Task CompleteAsync_ThrowsProviderExceptionOnHttpError()
    {
        CapturingHandler handler = new(
            """{"error":{"message":"bad key"}}""",
            HttpStatusCode.Unauthorized);
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => client.CompleteAsync(CreateRequest(
                new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") })));

        Assert.Equal("OpenAICompatible", exception.ProviderName);
        Assert.Equal(401, exception.StatusCode);
        Assert.Contains("bad key", exception.ResponseBody);
    }

    [Fact]
    public async Task CompleteAsync_ThrowsProviderExceptionOnMalformedBody()
    {
        CapturingHandler handler = new("""{"choices":[]}""");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => client.CompleteAsync(CreateRequest(
                new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") })));

        Assert.Equal("OpenAICompatible", exception.ProviderName);
        Assert.Null(exception.StatusCode);
        Assert.Contains("choices", exception.ResponseBody);
    }

    [Fact]
    public async Task CompleteStreamingAsync_SendsStreamFlagAndYieldsTokenEvents()
    {
        CapturingHandler handler = new(
            """
            data: {"choices":[{"delta":{"content":"hel"},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":"lo"},"finish_reason":"stop"}]}

            data: [DONE]
            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") })));

        using JsonDocument requestDocument = JsonDocument.Parse(handler.RequestBody);

        Assert.True(requestDocument.RootElement.GetProperty("stream").GetBoolean());
        Assert.Collection(
            events,
            first =>
            {
                Assert.Equal(AgentStreamEventKind.ModelToken, first.Kind);
                Assert.Equal("hel", first.Text);
                Assert.Equal(AgentStreamDeltaTypes.Content, first.Metadata?[AgentStreamMetadataKeys.DeltaType]);
            },
            second =>
            {
                Assert.Equal(AgentStreamEventKind.ModelToken, second.Kind);
                Assert.Equal("lo", second.Text);
                Assert.Equal(AgentStreamDeltaTypes.Content, second.Metadata?[AgentStreamMetadataKeys.DeltaType]);
            },
            done =>
            {
                Assert.Equal(AgentStreamEventKind.Diagnostic, done.Kind);
                Assert.Equal("true", done.Metadata?[AgentStreamMetadataKeys.StreamDone]);
                Assert.Equal("stop", done.Metadata?[AgentStreamMetadataKeys.FinishReason]);
            });
    }

    [Fact]
    public async Task CompleteStreamingAsync_YieldsToolCallDeltaEvents()
    {
        CapturingHandler handler = new(
            """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"desktop_shell","arguments":"{\"command\""}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":\"dir\"}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]
            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "list") },
            new[] { new ToolDefinition("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.High) })));

        Assert.Collection(
            events,
            first =>
            {
                Assert.Equal(AgentStreamEventKind.ModelMessageDelta, first.Kind);
                Assert.Equal("{\"command\"", first.Text);
                Assert.Equal(AgentStreamDeltaTypes.ToolCall, first.Metadata?[AgentStreamMetadataKeys.DeltaType]);
                Assert.Equal("0", first.Metadata?[AgentStreamMetadataKeys.ToolCallIndex]);
                Assert.Equal("call-1", first.Metadata?[OrchestrationEventMetadataKeys.CallId]);
                Assert.Equal("desktop_shell", first.Metadata?[AgentStreamMetadataKeys.FunctionName]);
                Assert.Equal("desktop.shell", first.Metadata?[OrchestrationEventMetadataKeys.ToolId]);
                Assert.Equal("{\"command\"", first.Metadata?[AgentStreamMetadataKeys.ArgumentsDelta]);
            },
            second =>
            {
                Assert.Equal(AgentStreamEventKind.ModelMessageDelta, second.Kind);
                Assert.Equal(":\"dir\"}", second.Text);
                Assert.Equal(AgentStreamDeltaTypes.ToolCall, second.Metadata?[AgentStreamMetadataKeys.DeltaType]);
                Assert.Equal("0", second.Metadata?[AgentStreamMetadataKeys.ToolCallIndex]);
                Assert.Equal(":\"dir\"}", second.Metadata?[AgentStreamMetadataKeys.ArgumentsDelta]);
            },
            done =>
            {
                Assert.Equal(AgentStreamEventKind.Diagnostic, done.Kind);
                Assert.Equal("tool_calls", done.Metadata?[AgentStreamMetadataKeys.FinishReason]);
            });
    }

    [Fact]
    public async Task CompleteStreamingAsync_PreservesIndexesForMultipleToolCalls()
    {
        CapturingHandler handler = new(
            """
            data: {"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call-beta","type":"function","function":{"name":"multi_beta","arguments":"{\"value\""}},{"index":0,"id":"call-alpha","type":"function","function":{"name":"multi_alpha","arguments":"{\"value\""}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":\"first\"}"}},{"index":1,"function":{"arguments":":\"second\"}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]
            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);
        ToolDefinition[] tools =
        {
            new("multi.alpha", "Alpha", "Run alpha.", ToolRiskLevel.Low),
            new("multi.beta", "Beta", "Run beta.", ToolRiskLevel.Low)
        };

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "run both") },
            tools)));
        AgentStreamEvent[] toolCallDeltas = events
            .Where(@event => @event.Metadata?.TryGetValue(
                AgentStreamMetadataKeys.DeltaType,
                out string? deltaType) == true &&
                deltaType == AgentStreamDeltaTypes.ToolCall)
            .ToArray();

        Assert.Equal(new[] { "1", "0", "0", "1" }, toolCallDeltas
            .Select(@event => @event.Metadata?[AgentStreamMetadataKeys.ToolCallIndex])
            .ToArray());
        Assert.Equal("call-beta", toolCallDeltas[0].Metadata?[OrchestrationEventMetadataKeys.CallId]);
        Assert.Equal("multi.beta", toolCallDeltas[0].Metadata?[OrchestrationEventMetadataKeys.ToolId]);
        Assert.Equal("multi_beta", toolCallDeltas[0].Metadata?[AgentStreamMetadataKeys.FunctionName]);
        Assert.Equal("call-alpha", toolCallDeltas[1].Metadata?[OrchestrationEventMetadataKeys.CallId]);
        Assert.Equal("multi.alpha", toolCallDeltas[1].Metadata?[OrchestrationEventMetadataKeys.ToolId]);
        Assert.Equal("multi_alpha", toolCallDeltas[1].Metadata?[AgentStreamMetadataKeys.FunctionName]);
        Assert.Equal(
            "{\"value\":\"first\"}",
            string.Concat(toolCallDeltas
                .Where(@event =>
                    @event.Metadata?[AgentStreamMetadataKeys.ToolCallIndex] == "0")
                .Select(@event => @event.Metadata?[AgentStreamMetadataKeys.ArgumentsDelta])));
        Assert.Equal(
            "{\"value\":\"second\"}",
            string.Concat(toolCallDeltas
                .Where(@event =>
                    @event.Metadata?[AgentStreamMetadataKeys.ToolCallIndex] == "1")
                .Select(@event => @event.Metadata?[AgentStreamMetadataKeys.ArgumentsDelta])));
        Assert.Equal(
            "tool_calls",
            events[^1].Metadata?[AgentStreamMetadataKeys.FinishReason]);
    }

    [Fact]
    public async Task CompleteStreamingAsync_ParsesLmStudioRoleContentEmptyDeltaAndDone()
    {
        CapturingHandler handler = new(
            """
            data: {"id":"chatcmpl-local","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"role":"assistant","content":"本地"},"finish_reason":null}]}

            data: {"id":"chatcmpl-local","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":"模型"},"finish_reason":null}]}

            data: {"id":"chatcmpl-local","object":"chat.completion.chunk","choices":[{"index":0,"delta":{},"finish_reason":"length"}]}

            data: [DONE]

            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")])));

        Assert.Equal(new string?[] { "本地", "模型" }, events
            .Where(@event => @event.Kind == AgentStreamEventKind.ModelToken)
            .Select(@event => @event.Text)
            .ToArray());
        AgentStreamEvent done = events[^1];
        Assert.Equal(AgentStreamEventKind.Diagnostic, done.Kind);
        Assert.Equal("true", done.Metadata?[AgentStreamMetadataKeys.StreamDone]);
        Assert.Equal("length", done.Metadata?[AgentStreamMetadataKeys.FinishReason]);
    }

    [Fact]
    public async Task CompleteStreamingAsync_CompletesWhenDoneArrivesWithoutFinalContent()
    {
        CapturingHandler handler = new(
            """
            data: {"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":null}]}

            data: [DONE]

            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")])));

        Assert.Equal("hello", Assert.Single(events, @event => @event.Kind == AgentStreamEventKind.ModelToken).Text);
        AgentStreamEvent done = Assert.Single(events, @event =>
            @event.Metadata?.TryGetValue(AgentStreamMetadataKeys.StreamDone, out string? value) == true &&
            value == "true");
        Assert.Equal(AgentStreamEventKind.Diagnostic, done.Kind);
    }

    [Fact]
    public async Task CompleteStreamingAsync_CompletesAtEndOfResponseWithoutDoneSentinel()
    {
        CapturingHandler handler = new(
            """
            data: {"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        List<AgentStreamEvent> events = await CollectAsync(client.CompleteStreamingAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")])));

        Assert.Equal("hello", Assert.Single(events, @event => @event.Kind == AgentStreamEventKind.ModelToken).Text);
        AgentStreamEvent done = Assert.Single(events, @event =>
            @event.Metadata?.TryGetValue(AgentStreamMetadataKeys.StreamDone, out string? value) == true &&
            value == "true");
        Assert.Contains("end of response", done.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("length", "b", "{}")]
    [InlineData("content_filter", "b", "{}")]
    [InlineData("tool_calls", "a", "{}")]
    [InlineData("tool_calls", null, "{}")]
    [InlineData("tool_calls", "b", null)]
    [InlineData("tool_calls", "b", "{")]
    [InlineData("tool_calls", "b", "[]")]
    public async Task CompleteAsync_RejectsAnIncompleteBatchBeforeAnyCall(string reason, string? secondId, string? arguments)
    {
        object Call(string? id, string? value) => new { id, type = "function", function = new { name = "read", arguments = value } };
        var message = new { role = "assistant", tool_calls = new[] { Call("a", "{}"), Call(secondId, arguments) } };
        var body = JsonSerializer.Serialize(new { choices = new[] { new { message, finish_reason = reason } } });
        var client = CreateClient(new CapturingHandler(body));
        await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(
            CreateRequest([MultimodalMessageFactory.Text(MessageRole.User, "run")])));
    }

    [Fact]
    public async Task Runtime_RefusesNonStreamingLengthLimit()
    {
        var handler = new CapturingHandler("""
            {"choices":[{"message":{"role":"assistant","content":"unfinished"},"finish_reason":"length"}]}
            """);
        await Assert.ThrowsAsync<ModelProviderException>(() => new DefaultModelInvocationExecutor().CompleteAsync(
            CreateClient(handler), CreateRequest([MultimodalMessageFactory.Text(MessageRole.User, "hello")])));
    }

    [Fact]
    public async Task CompleteStreamingAsync_EofAfterPreviewCannotCommit()
    {
        var handler = new CapturingHandler("""
            data: {"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":null}]}

            """, mediaType: "text/event-stream");
        var seen = new List<AgentStreamEvent>();
        await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var item in CreateClient(handler).CompleteStreamingAsync(CreateRequest(
                [MultimodalMessageFactory.Text(MessageRole.User, "hello")]))) seen.Add(item);
        });
        Assert.Equal("hello", Assert.Single(seen).Text);
        Assert.DoesNotContain(seen, e => e.Metadata?.GetValueOrDefault(AgentStreamMetadataKeys.StreamDone) == "true");
    }

    [Theory]
    [InlineData("a", 0, "{}", null)]
    [InlineData("a", 0, "{", "tool_calls")]
    [InlineData("a", 0, "", "tool_calls")]
    [InlineData("a", 0, "[]", "tool_calls")]
    [InlineData("a", 0, "{}", "length")]
    [InlineData("a", 0, "{}", "stop")]
    [InlineData("a", 1, "{}", "tool_calls")]
    [InlineData("b", 2, "{}", "tool_calls")]
    [InlineData(null, 0, "{}", "tool_calls")]
    public async Task CompleteStreamingAsync_IncompleteBatchRefusesAllCalls(string? id, int index, string args, string? reason)
    {
        object Call(string? identity, int position, string value) =>
            new { index = position, id = identity, function = new { name = "test", arguments = value } };
        object[] calls = index == 0 ? [Call(id, index, args)] : [Call("a", 0, "{}"), Call(id, index, args)];
        var message = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = reason } } });
        var handler = new CapturingHandler($"data: {message}\n\ndata: [DONE]\n", mediaType: "text/event-stream");
        await Assert.ThrowsAsync<ModelProviderException>(() => CollectAsync(CreateClient(handler).CompleteStreamingAsync(
            CreateRequest([MultimodalMessageFactory.Text(MessageRole.User, "run")]))));
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    public async Task Runtime_RefusesTruncatedOutputDespiteTransportEnd(string reason)
    {
        var handler = new CapturingHandler("data: {\"choices\":[{\"delta\":{\"content\":\"half\"},\"finish_reason\":\"" +
            reason + "\"}]}\n\ndata: [DONE]\n", mediaType: "text/event-stream");
        var executor = new DefaultModelInvocationExecutor();
        await Assert.ThrowsAsync<ModelProviderException>(() => CollectAsync(executor.CompleteStreamingAsync(
            CreateClient(handler), CreateRequest([MultimodalMessageFactory.Text(MessageRole.User, "hello")]))));
    }

    [Fact]
    public async Task CompleteStreamingAsync_CancellationDoesNotPublishDone()
    {
        var handler = new CapturingHandler("""
            data: {"choices":[{"delta":{"content":"preview"}}]}

            data: [DONE]
            """, mediaType: "text/event-stream");
        using var source = new CancellationTokenSource();
        await using var reader = CreateClient(handler).CompleteStreamingAsync(CreateRequest(
            [MultimodalMessageFactory.Text(MessageRole.User, "hello")]), source.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("preview", reader.Current.Text);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
    }

    [Fact]
    public async Task CompleteStreamingAsync_ThrowsProviderExceptionOnHttpError()
    {
        CapturingHandler handler = new(
            """{"error":{"message":"stream denied"}}""",
            HttpStatusCode.Forbidden,
            "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => DrainAsync(client.CompleteStreamingAsync(CreateRequest(
                new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") }))));

        Assert.Equal("OpenAICompatible", exception.ProviderName);
        Assert.Equal(403, exception.StatusCode);
        Assert.Contains("stream denied", exception.ResponseBody);
    }

    [Fact]
    public async Task CompleteStreamingAsync_ThrowsProviderExceptionOnMalformedChunk()
    {
        CapturingHandler handler = new(
            """
            data: {not-json}
            """,
            mediaType: "text/event-stream");
        OpenAiCompatibleModelClient client = CreateClient(handler);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => DrainAsync(client.CompleteStreamingAsync(CreateRequest(
                new[] { MultimodalMessageFactory.Text(MessageRole.User, "hello") }))));

        Assert.Equal("OpenAICompatible", exception.ProviderName);
        Assert.Null(exception.StatusCode);
        Assert.Contains("not-json", exception.ResponseBody);
    }

    private static OpenAiCompatibleModelClient CreateClient(
        CapturingHandler handler,
        bool supportsStructuredOutput = false,
        bool supportsToolCalling = true,
        bool supportsVision = true,
        int? maxOutputTokens = null)
    {
        return new OpenAiCompatibleModelClient(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key",
                SupportsToolCalling: supportsToolCalling,
                SupportsVision: supportsVision,
                SupportsStructuredOutput: supportsStructuredOutput,
                MaxOutputTokens: maxOutputTokens),
            new HttpClient(handler));
    }

    private static ModelCompletionRequest CreateRequest(
        IReadOnlyList<MultimodalMessage> messages,
        IReadOnlyList<ToolDefinition>? tools = null,
        ModelResponseFormat? responseFormat = null)
    {
        AgentProfile agent = new(
            "agent-provider-conformance",
            "Provider Conformance",
            "Test agent.",
            new AgentExecutionPolicy());
        SessionDescriptor session = new("session-provider-conformance", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-provider-conformance",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        string systemPrompt = string.IsNullOrWhiteSpace(responseFormat?.Instructions)
            ? "Test system prompt."
            : $"Test system prompt.{Environment.NewLine}{responseFormat.Instructions}";
        MultimodalMessage[] modelMessages = new[]
            {
                MultimodalMessageFactory.Text(MessageRole.System, systemPrompt)
            }
            .Concat(messages)
            .ToArray();
        MemoryContextEnvelope memoryContext = new(messages, Array.Empty<RetrievedMemoryItem>(), modelMessages);

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            null,
            modelMessages,
            memoryContext,
            Array.Empty<SkillDefinition>(),
            tools ?? Array.Empty<ToolDefinition>(),
            1,
            responseFormat);
    }

    private static string SuccessResponse(string content)
    {
        return $$"""
        {
          "choices": [
            {
              "message": {
                "role": "assistant",
                "content": "{{content}}"
              },
              "finish_reason": "stop"
            }
          ]
        }
        """;
    }

    private static string Fingerprint(JsonElement element)
    {
        byte[] serialized = Encoding.UTF8.GetBytes(element.GetRawText());
        return Convert.ToHexString(SHA256.HashData(serialized)).ToLowerInvariant();
    }

    private static async Task<List<AgentStreamEvent>> CollectAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        List<AgentStreamEvent> result = new();
        await foreach (AgentStreamEvent @event in events)
        {
            result.Add(@event);
        }

        return result;
    }

    private static async Task DrainAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        await foreach (AgentStreamEvent _ in events)
        {
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseBody;
        private readonly HttpStatusCode _statusCode;
        private readonly string _mediaType;

        public CapturingHandler(
            string responseBody,
            HttpStatusCode statusCode = HttpStatusCode.OK,
            string mediaType = "application/json")
        {
            _responseBody = responseBody;
            _statusCode = statusCode;
            _mediaType = mediaType;
        }

        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, _mediaType)
            };
        }
    }
}
