using System.Net;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class OpenAiCompatibleModelClientTests
{
    [Fact]
    public async Task CompleteAsync_SerializesToolMessagesWithToolCallId()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "done"
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """);

        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));

        ToolResult toolResult = new(
            "call-abc",
            "filesystem.list",
            true,
            "notes.txt");

        ModelCompletionRequest request = CreateRequest(new[]
        {
            MultimodalMessageFactory.Text(MessageRole.User, "list files"),
            MultimodalMessageFactory.ToolResult(toolResult)
        });

        await client.CompleteAsync(request);

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement messages = document.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        JsonElement toolMessage = messages.EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "tool");

        Assert.Equal("call-abc", toolMessage.GetProperty("tool_call_id").GetString());
        Assert.Equal(JsonValueKind.String, toolMessage.GetProperty("content").ValueKind);
        Assert.Equal("notes.txt", toolMessage.GetProperty("content").GetString());
        Assert.False(toolMessage.TryGetProperty("name", out _));
    }

    [Fact]
    public async Task CompleteAsync_RejectsToolMessagesWithoutToolCallId()
    {
        CapturingHandler handler = new("{}");
        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));

        ModelCompletionRequest request = CreateRequest(new[]
        {
            MultimodalMessageFactory.Text(MessageRole.Tool, "orphan result", "filesystem.list")
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CompleteAsync(request));

        Assert.Contains("tool call id", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompleteAsync_SerializesToolParameterSchema()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "done"
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """);

        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));

        ToolDefinition tool = new(
            "filesystem.read_text",
            "Read Text File",
            "Read text from a file.",
            ToolRiskLevel.Medium,
            ParametersJsonSchema: """
            {
              "type": "object",
              "required": ["path"],
              "additionalProperties": false,
              "properties": {
                "path": { "type": "string" }
              }
            }
            """);

        await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "read file") },
            new[] { tool }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement function = document.RootElement
            .GetProperty("tools")[0]
            .GetProperty("function");
        JsonElement parameters = function.GetProperty("parameters");

        Assert.Equal("object", parameters.GetProperty("type").GetString());
        Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("path", parameters.GetProperty("required")[0].GetString());
        Assert.Equal("string", parameters.GetProperty("properties").GetProperty("path").GetProperty("type").GetString());
    }

    [Fact]
    public async Task CompleteAsync_SerializesAssistantToolCallsForReplay()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "done"
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """);

        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));

        ToolCall toolCall = new("call-abc", "filesystem.list", "{\"path\":\".\"}");
        ToolResult toolResult = new("call-abc", "filesystem.list", true, "notes.txt");
        ToolDefinition tool = new("filesystem.list", "List Files", "List files.", ToolRiskLevel.Low);

        await client.CompleteAsync(CreateRequest(
            new[]
            {
                MultimodalMessageFactory.Text(MessageRole.User, "list files"),
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant,
                    string.Empty,
                    toolCalls: new[] { toolCall }),
                MultimodalMessageFactory.ToolResult(toolResult)
            },
            new[] { tool }));

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        JsonElement assistantMessage = document.RootElement.GetProperty("messages")
            .EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant");
        JsonElement serializedToolCall = assistantMessage.GetProperty("tool_calls")[0];
        JsonElement function = serializedToolCall.GetProperty("function");

        Assert.Equal("call-abc", serializedToolCall.GetProperty("id").GetString());
        Assert.Equal("function", serializedToolCall.GetProperty("type").GetString());
        Assert.Equal("filesystem_list", function.GetProperty("name").GetString());
        Assert.Equal("{\"path\":\".\"}", function.GetProperty("arguments").GetString());
    }

    [Fact]
    public async Task CompleteAsync_ParsesAssistantToolCallsIntoAssistantMessage()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "tool_calls": [
                      {
                        "id": "call-abc",
                        "type": "function",
                        "function": {
                          "name": "filesystem_list",
                          "arguments": "{\"path\":\".\"}"
                        }
                      }
                    ]
                  },
                  "finish_reason": "tool_calls"
                }
              ]
            }
            """);

        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));

        ToolDefinition tool = new("filesystem.list", "List Files", "List files.", ToolRiskLevel.Low);

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "list files") },
            new[] { tool }));

        Assert.NotNull(response.AssistantMessage);
        ToolCall parsedToolCall = Assert.Single(response.ToolCalls);
        ToolCall persistedToolCall = Assert.Single(response.AssistantMessage.ToolCalls ?? Array.Empty<ToolCall>());
        Assert.Equal("call-abc", parsedToolCall.CallId);
        Assert.Equal("filesystem.list", parsedToolCall.ToolId);
        Assert.Equal(parsedToolCall, persistedToolCall);
    }

    [Fact]
    public async Task CompleteAsync_PreservesMultipleAssistantToolCalls()
    {
        CapturingHandler handler = new(
            """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": null,
                    "tool_calls": [
                      {
                        "id": "call-alpha",
                        "type": "function",
                        "function": {
                          "name": "multi_alpha",
                          "arguments": "{\"value\":\"first\"}"
                        }
                      },
                      {
                        "id": "call-beta",
                        "type": "function",
                        "function": {
                          "name": "multi_beta",
                          "arguments": "{\"value\":\"second\"}"
                        }
                      }
                    ]
                  },
                  "finish_reason": "tool_calls"
                }
              ]
            }
            """);

        OpenAiCompatibleModelClient client = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key"),
            new HttpClient(handler));
        ToolDefinition[] tools =
        {
            new("multi.alpha", "Alpha", "Run alpha.", ToolRiskLevel.Low),
            new("multi.beta", "Beta", "Run beta.", ToolRiskLevel.Low)
        };

        ModelCompletionResponse response = await client.CompleteAsync(CreateRequest(
            new[] { MultimodalMessageFactory.Text(MessageRole.User, "run both") },
            tools));

        Assert.Collection(
            response.ToolCalls,
            alpha =>
            {
                Assert.Equal("call-alpha", alpha.CallId);
                Assert.Equal("multi.alpha", alpha.ToolId);
                Assert.Equal("{\"value\":\"first\"}", alpha.ArgumentsJson);
            },
            beta =>
            {
                Assert.Equal("call-beta", beta.CallId);
                Assert.Equal("multi.beta", beta.ToolId);
                Assert.Equal("{\"value\":\"second\"}", beta.ArgumentsJson);
            });
        Assert.Equal(
            response.ToolCalls,
            response.AssistantMessage?.ToolCalls ?? Array.Empty<ToolCall>());
    }

    private static ModelCompletionRequest CreateRequest(
        IReadOnlyList<MultimodalMessage> messages,
        IReadOnlyList<ToolDefinition>? tools = null)
    {
        AgentProfile agent = new(
            "agent-provider-test",
            "Provider Test",
            "Test agent.",
            new AgentExecutionPolicy());

        SessionDescriptor session = new("session-provider-test", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-provider-test",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        MultimodalMessage[] modelMessages = new[]
            {
                MultimodalMessageFactory.Text(MessageRole.System, "Test system prompt.")
            }
            .Concat(messages)
            .ToArray();
        MemoryContextEnvelope memoryContext = new(messages, Array.Empty<RetrievedMemoryItem>(), modelMessages);

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            Checkpoint: null,
            modelMessages,
            memoryContext,
            Skills: Array.Empty<SkillDefinition>(),
            AvailableTools: tools ?? Array.Empty<ToolDefinition>(),
            Iteration: 1);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseBody;

        public CapturingHandler(string responseBody)
        {
            _responseBody = responseBody;
        }

        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
