using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class MultiToolExecutionTests
{
    [Fact]
    public async Task RunAsync_ExecutesIndependentToolCallsAndReturnsBothResults()
    {
        RecordingModelClient modelClient = CreateModelClient();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor);

        AgentRunResult result = await RunAsync(kernel, "thread-multi-tool-success");

        Assert.True(result.IsCompleted);
        Assert.Collection(
            toolExecutor.Calls,
            first => Assert.Equal("call-alpha", first.CallId),
            second => Assert.Equal("call-beta", second.CallId));
        Assert.Collection(
            result.ToolResults,
            first =>
            {
                Assert.True(first.Success);
                Assert.Equal("call-alpha", first.CallId);
                Assert.Equal("multi.alpha", first.ToolId);
            },
            second =>
            {
                Assert.True(second.Success);
                Assert.Equal("call-beta", second.CallId);
                Assert.Equal("multi.beta", second.ToolId);
            });

        Assert.Equal(2, modelClient.Requests.Count);
        ModelCompletionRequest followUp = modelClient.Requests[1];
        Assert.Equal(
            new[] { "call-alpha", "call-beta" },
            followUp.Messages
                .Where(message => message.Role == MessageRole.Tool)
                .Select(message => message.ToolCallId)
                .ToArray());
    }

    [Fact]
    public async Task RunAsync_ContinuesWithIndependentToolAfterFirstToolFails()
    {
        RecordingModelClient modelClient = CreateModelClient();
        RecordingToolExecutor toolExecutor = new(failedToolId: "multi.alpha");
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor);

        AgentRunResult result = await RunAsync(kernel, "thread-multi-tool-failure");

        Assert.True(result.IsCompleted);
        Assert.Equal(
            new[] { "call-alpha", "call-beta" },
            toolExecutor.Calls.Select(call => call.CallId).ToArray());
        Assert.Collection(
            result.ToolResults,
            first =>
            {
                Assert.False(first.Success);
                Assert.Equal("multi.alpha", first.ToolId);
                Assert.Equal("alpha failed", first.Error);
            },
            second =>
            {
                Assert.True(second.Success);
                Assert.Equal("multi.beta", second.ToolId);
            });
    }

    [Fact]
    public async Task RunAsync_MultipleToolCallsConsumeOneToolIteration()
    {
        RecordingModelClient modelClient = CreateModelClient();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor);

        AgentRunResult result = await RunAsync(kernel, "thread-multi-tool-iteration");

        Assert.True(result.IsCompleted);
        Assert.Equal(2, toolExecutor.Calls.Count);
        Assert.Equal(new[] { 0, 1 }, modelClient.Requests.Select(request => request.Iteration).ToArray());
        Assert.Equal(1, result.Checkpoint?.Iteration);
    }

    [Fact]
    public async Task RunAsync_ExecutesAllowedToolAndRejectsCapabilityDeniedToolIndependently()
    {
        RecordingModelClient modelClient = CreateModelClient();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .AddCapabilityPack(CreatePartiallyProtectedPack(), toolExecutor)
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic(
                "agent-partial-capability",
                "Partial Capability Agent",
                "Test agent."),
            new AgentRunRequest(
                "session-thread-multi-tool-partial",
                MultimodalMessageFactory.Text(MessageRole.User, "run both tools"),
                "thread-multi-tool-partial"));

        Assert.True(result.IsCompleted);
        Assert.Collection(
            toolExecutor.Calls,
            call => Assert.Equal("call-alpha", call.CallId));
        Assert.Collection(
            result.ToolResults,
            first =>
            {
                Assert.True(first.Success);
                Assert.Equal("multi.alpha", first.ToolId);
            },
            second =>
            {
                Assert.False(second.Success);
                Assert.Equal("multi.beta", second.ToolId);
                Assert.Equal(ToolExecutionFailureKind.PermissionDenied, second.FailureKind);
            });

        Assert.Contains(modelClient.Requests[0].AvailableTools, tool => tool.ToolId == "multi.alpha");
        Assert.DoesNotContain(modelClient.Requests[0].AvailableTools, tool => tool.ToolId == "multi.beta");
        Assert.Equal(2, modelClient.Requests.Count);
        Assert.Equal(
            new[] { "call-alpha", "call-beta" },
            modelClient.Requests[1].Messages
                .Where(message => message.Role == MessageRole.Tool)
                .Select(message => message.ToolCallId)
                .ToArray());
    }

    private static RecordingModelClient CreateModelClient()
    {
        ToolCall[] toolCalls =
        {
            new("call-alpha", "multi.alpha", "{\"value\":\"first\"}"),
            new("call-beta", "multi.beta", "{\"value\":\"second\"}")
        };

        return new RecordingModelClient(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant,
                    string.Empty,
                    toolCalls: toolCalls),
                toolCalls),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>())
        });
    }

    private static async Task<AgentKernel> CreateKernelAsync(
        IModelClient modelClient,
        IToolExecutor toolExecutor)
    {
        return await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .AddCapabilityPack(CreatePack(), toolExecutor)
            .BuildAsync();
    }

    private static Task<AgentRunResult> RunAsync(AgentKernel kernel, string threadId)
    {
        return kernel.RunAsync(
            AgentProfile.CreateWithCapabilities(
                "agent-multi-tool",
                "Multi Tool Agent",
                "Test agent.",
                new[]
                {
                    new AgentCapabilityGrant("multi.capability", CapabilityPermission.Execute)
                }),
            new AgentRunRequest(
                $"session-{threadId}",
                MultimodalMessageFactory.Text(MessageRole.User, "run both tools"),
                threadId));
    }

    private static CapabilityPackDefinition CreatePack()
    {
        return new CapabilityPackDefinition(
            "multi",
            "Multi Tool Pack",
            "Independent tools used by multi-tool runtime tests.",
            new[]
            {
                new CapabilityDefinition(
                    "multi.capability",
                    "Multi Tool Capability",
                    "Test capability.",
                    ToolRiskLevel.Low)
            },
            new[]
            {
                new ToolDefinition(
                    "multi.alpha",
                    "Alpha",
                    "Run alpha.",
                    ToolRiskLevel.Low,
                    CapabilityId: "multi.capability"),
                new ToolDefinition(
                    "multi.beta",
                    "Beta",
                    "Run beta.",
                    ToolRiskLevel.Low,
                    CapabilityId: "multi.capability")
            });
    }

    private static CapabilityPackDefinition CreatePartiallyProtectedPack()
    {
        return new CapabilityPackDefinition(
            "multi",
            "Multi Tool Pack",
            "Independent tools used by multi-tool runtime tests.",
            new[]
            {
                new CapabilityDefinition(
                    "multi.capability",
                    "Multi Tool Capability",
                    "Test capability.",
                    ToolRiskLevel.Low)
            },
            new[]
            {
                new ToolDefinition(
                    "multi.alpha",
                    "Alpha",
                    "Run alpha.",
                    ToolRiskLevel.Low),
                new ToolDefinition(
                    "multi.beta",
                    "Beta",
                    "Run beta.",
                    ToolRiskLevel.Low,
                    CapabilityId: "multi.capability")
            });
    }

    private sealed class RecordingModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public RecordingModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class RecordingToolExecutor : IToolExecutor
    {
        private readonly string? _failedToolId;

        public RecordingToolExecutor(string? failedToolId = null)
        {
            _failedToolId = failedToolId;
        }

        public List<ToolCall> Calls { get; } = new();

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(toolCall);

            return Task.FromResult(toolCall.ToolId == _failedToolId
                ? new ToolResult(
                    toolCall.CallId,
                    toolCall.ToolId,
                    false,
                    string.Empty,
                    "alpha failed",
                    FailureKind: ToolExecutionFailureKind.ProcessFailed)
                : new ToolResult(
                    toolCall.CallId,
                    toolCall.ToolId,
                    true,
                    $"{toolCall.ToolId} completed"));
        }
    }
}
