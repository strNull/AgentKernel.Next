using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentStreamingTests
{
    [Fact]
    public async Task RunStreamingAsync_PublishesRunAndOrchestrationEvents()
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryAgentStreamSink streamSink = new();

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(conversationStore)
            .WithThreadStateStore(threadStateStore)
            .WithOrchestrationEventStore(eventStore)
            .WithModelClient(new StreamingModelClient())
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream", "Stream", "Test agent."),
            new AgentRunRequest(
                "session-stream",
                MultimodalMessageFactory.Text(MessageRole.User, "stream"),
                "thread-stream"),
            streamSink);

        Assert.True(result.IsCompleted);
        Assert.Contains(streamSink.Events, @event => @event.Kind == AgentStreamEventKind.RunStarted);
        Assert.Contains(streamSink.Events, @event => @event.Kind == AgentStreamEventKind.RunCompleted);
        Assert.Contains(streamSink.Events, @event =>
            @event.Kind == AgentStreamEventKind.OrchestrationEvent &&
            @event.OrchestrationEvent?.EventType == OrchestrationEventType.Started);
        Assert.Contains(streamSink.Events, @event =>
            @event.Kind == AgentStreamEventKind.OrchestrationEvent &&
            @event.OrchestrationEvent?.EventType == OrchestrationEventType.Completed);
    }

    [Fact]
    public async Task RunStreamingAsync_UsesStreamingModelClientAndPublishesModelEvents()
    {
        StreamingOnlyModelClient modelClient = new();
        InMemoryAgentStreamSink streamSink = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(modelClient)
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-model", "Stream Model", "Test agent."),
            new AgentRunRequest(
                "session-stream-model",
                MultimodalMessageFactory.Text(MessageRole.User, "stream model"),
                "thread-stream-model"),
            streamSink);

        Assert.True(result.IsCompleted);
        Assert.Equal(1, modelClient.StreamingCalls);
        Assert.Equal(0, modelClient.NonStreamingCalls);
        Assert.Equal("hello world", result.AssistantMessage?.GetPrimaryText());
        Assert.Contains(streamSink.Events, @event =>
            @event.Kind == AgentStreamEventKind.ModelToken &&
            @event.Text == "hello ");
        Assert.Contains(streamSink.Events, @event =>
            @event.Kind == AgentStreamEventKind.ModelToken &&
            @event.Text == "world");
    }

    [Fact]
    public async Task TryRunStreamingAsync_StartsOnlyWhenStreamingPreflightPasses()
    {
        StreamingOnlyModelClient streamingModel = new();
        InMemoryAgentStreamSink acceptedSink = new();
        AgentKernel acceptedKernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(streamingModel)
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunStartResult accepted = await acceptedKernel.TryRunStreamingAsync(
            AgentProfile.CreateBasic("agent-try-stream", "Try Stream", "Test agent."),
            new AgentRunRequest(
                "session-try-stream",
                MultimodalMessageFactory.Text(MessageRole.User, "stream"),
                "thread-try-stream"),
            acceptedSink);

        DisabledStreamingModelClient disabledModel = new();
        InMemoryAgentStreamSink rejectedSink = new();
        AgentKernel rejectedKernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(disabledModel)
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunStartResult rejected = await rejectedKernel.TryRunStreamingAsync(
            AgentProfile.CreateBasic("agent-try-stream-rejected", "Try Stream Rejected", "Test agent."),
            new AgentRunRequest(
                "session-try-stream-rejected",
                MultimodalMessageFactory.Text(MessageRole.User, "stream"),
                "thread-try-stream-rejected"),
            rejectedSink);

        Assert.True(accepted.IsStarted);
        Assert.True(accepted.Preflight.CanRun);
        Assert.True(accepted.Preflight.ModelPreflight.RequiresStreaming);
        Assert.True(accepted.Result?.IsCompleted);
        Assert.Equal(1, streamingModel.StreamingCalls);
        Assert.Equal(0, streamingModel.NonStreamingCalls);
        Assert.Contains(acceptedSink.Events, @event => @event.Kind == AgentStreamEventKind.RunStarted);
        Assert.Contains(acceptedSink.Events, @event => @event.Kind == AgentStreamEventKind.ModelToken);

        Assert.False(rejected.IsStarted);
        Assert.False(rejected.Preflight.CanRun);
        Assert.True(rejected.Preflight.ModelPreflight.RequiresStreaming);
        Assert.Null(rejected.Result);
        Assert.Equal(0, disabledModel.StreamingCalls);
        Assert.Equal(0, disabledModel.NonStreamingCalls);
        Assert.Empty(rejectedSink.Events);
        Assert.Contains(rejected.Preflight.ModelPreflight.Issues, issue =>
            issue.Code == ModelRequestCompatibilityIssueCodes.StreamingUnsupported);
    }

    [Fact]
    public async Task RunStreamingAsync_AssemblesStreamingToolCallAndContinuesWorkflow()
    {
        ToolCallingStreamingModelClient modelClient = new();
        CapturingToolExecutor toolExecutor = new();
        InMemoryAgentStreamSink streamSink = new();
        ToolDefinition toolDefinition = new("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.Low);
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithToolCatalog(new StaticToolCatalog(new[] { toolDefinition }))
            .WithModelClient(modelClient)
            .WithToolExecutor(toolExecutor)
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-tool", "Stream Tool", "Test agent."),
            new AgentRunRequest(
                "session-stream-tool",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                "thread-stream-tool"),
            streamSink);

        Assert.True(result.IsCompleted);
        Assert.Equal(2, modelClient.StreamingCalls);
        Assert.Equal(0, modelClient.NonStreamingCalls);
        Assert.Equal("tool complete", result.AssistantMessage?.GetPrimaryText());
        Assert.NotNull(toolExecutor.LastCall);
        Assert.Equal("call-stream-1", toolExecutor.LastCall?.CallId);
        Assert.Equal("desktop.shell", toolExecutor.LastCall?.ToolId);
        Assert.Equal("{\"command\":\"dir\"}", toolExecutor.LastCall?.ArgumentsJson);
        Assert.Contains(streamSink.Events, @event =>
            @event.Kind == AgentStreamEventKind.ModelMessageDelta &&
            @event.Metadata?[AgentStreamMetadataKeys.DeltaType] == AgentStreamDeltaTypes.ToolCall);
    }

    [Fact]
    public async Task RunStreamingAsync_AssemblesMultiFragmentJsonToolArguments()
    {
        CapturingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-json", "desktop.shell", "{\"command\""),
                new StreamingToolCallDelta(0, null, null, ":\"dir\"}")
            }),
            toolExecutor);

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-json", "Stream Json", "Test agent."),
            new AgentRunRequest(
                "session-stream-json",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                "thread-stream-json"),
            new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal("{\"command\":\"dir\"}", Assert.Single(toolExecutor.Calls).ArgumentsJson);
    }

    [Fact]
    public async Task RunStreamingAsync_PreservesChineseToolArguments()
    {
        CapturingToolExecutor toolExecutor = new();
        string arguments = JsonSerializer.Serialize(new { text = "你好，世界", path = "笔记.txt" });
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-zh", "desktop.shell", arguments)
            }),
            toolExecutor);

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-zh", "Stream Chinese", "Test agent."),
            new AgentRunRequest(
                "session-stream-zh",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                "thread-stream-zh"),
            new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal(arguments, Assert.Single(toolExecutor.Calls).ArgumentsJson);
    }

    [Fact]
    public async Task RunStreamingAsync_PreservesLargeJsonToolArguments()
    {
        CapturingToolExecutor toolExecutor = new();
        string payload = new('x', 16_384);
        string arguments = JsonSerializer.Serialize(new { content = payload });
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-large", "desktop.shell", arguments[..4096]),
                new StreamingToolCallDelta(0, null, null, arguments[4096..])
            }),
            toolExecutor);

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-large", "Stream Large", "Test agent."),
            new AgentRunRequest(
                "session-stream-large",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                "thread-stream-large"),
            new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal(arguments, Assert.Single(toolExecutor.Calls).ArgumentsJson);
    }

    [Fact]
    public async Task RunStreamingAsync_AssemblesMultipleToolCallIndexes()
    {
        CapturingToolExecutor toolExecutor = new();
        ToolDefinition[] toolDefinitions =
        {
            new("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.Low),
            new("desktop.write", "Write", "Write text.", ToolRiskLevel.Low)
        };
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(1, "call-write", "desktop.write", "{\"text\":\"second\"}"),
                new StreamingToolCallDelta(0, "call-shell", "desktop.shell", "{\"command\":\"first\"}")
            }),
            toolExecutor,
            toolDefinitions);

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-indexes", "Stream Indexes", "Test agent."),
            new AgentRunRequest(
                "session-stream-indexes",
                MultimodalMessageFactory.Text(MessageRole.User, "run tools"),
                "thread-stream-indexes"),
            new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal(new[] { "call-shell", "call-write" }, toolExecutor.Calls.Select(call => call.CallId));
        Assert.Equal(new[] { "desktop.shell", "desktop.write" }, toolExecutor.Calls.Select(call => call.ToolId));
    }

    [Fact]
    public async Task RunStreamingAsync_NormalizesEmptyToolArgumentsToJsonObject()
    {
        CapturingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-empty", "desktop.shell", null)
            }),
            toolExecutor);

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-empty", "Stream Empty", "Test agent."),
            new AgentRunRequest(
                "session-stream-empty",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                "thread-stream-empty"),
            new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal("{}", Assert.Single(toolExecutor.Calls).ArgumentsJson);
    }

    [Fact]
    public async Task RunStreamingAsync_RejectsInvalidJsonToolArguments()
    {
        CapturingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-invalid", "desktop.shell", "{\"command\":")
            }),
            toolExecutor);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunStreamingAsync(
                AgentProfile.CreateBasic("agent-stream-invalid", "Stream Invalid", "Test agent."),
                new AgentRunRequest(
                    "session-stream-invalid",
                    MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                    "thread-stream-invalid"),
                new InMemoryAgentStreamSink()));

        Assert.Contains("invalid JSON arguments", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("desktop.shell", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("call-invalid", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(toolExecutor.Calls);
    }

    [Theory]
    [InlineData("[]", JsonValueKind.Array)]
    [InlineData("\"abc\"", JsonValueKind.String)]
    [InlineData("123", JsonValueKind.Number)]
    public async Task RunStreamingAsync_RejectsNonObjectJsonToolArguments(
        string argumentsJson,
        JsonValueKind expectedRootKind)
    {
        CapturingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateStreamingToolKernelAsync(
            new ConfigurableToolCallingStreamingModelClient(new[]
            {
                new StreamingToolCallDelta(0, "call-non-object", "desktop.shell", argumentsJson)
            }),
            toolExecutor);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunStreamingAsync(
                AgentProfile.CreateBasic("agent-stream-non-object", "Stream Non Object", "Test agent."),
                new AgentRunRequest(
                    "session-stream-non-object",
                    MultimodalMessageFactory.Text(MessageRole.User, "run tool"),
                    "thread-stream-non-object"),
                new InMemoryAgentStreamSink()));

        Assert.Contains("must be a JSON object", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedRootKind.ToString(), exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("desktop.shell", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("call-non-object", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(toolExecutor.Calls);
    }

    [Fact]
    public async Task RunStreamingAsync_FallsBackToCompleteAsync_WhenStreamingCapabilityIsDisabled()
    {
        DisabledStreamingModelClient modelClient = new();
        InMemoryAgentStreamSink streamSink = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(modelClient)
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-disabled", "Stream Disabled", "Test agent."),
            new AgentRunRequest(
                "session-stream-disabled",
                MultimodalMessageFactory.Text(MessageRole.User, "stream disabled"),
                "thread-stream-disabled"),
            streamSink);

        Assert.True(result.IsCompleted);
        Assert.Equal(0, modelClient.StreamingCalls);
        Assert.Equal(1, modelClient.NonStreamingCalls);
        Assert.Equal("fallback complete", result.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task RunStreamingAsync_PublishesFailureEvent_WhenRunThrows()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new ThrowingModelClient())
            .WithToolExecutor(new StreamingToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();
        InMemoryAgentStreamSink streamSink = new();

        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-fail", "Stream Fail", "Test agent."),
            new AgentRunRequest(
                "session-stream-fail",
                MultimodalMessageFactory.Text(MessageRole.User, "stream fail"),
                "thread-stream-fail"),
            streamSink));

        Assert.Contains(streamSink.Events, @event => @event.Kind == AgentStreamEventKind.RunStarted);
        AgentStreamEvent failed = Assert.Single(streamSink.Events, @event => @event.Kind == AgentStreamEventKind.RunFailed);
        Assert.Equal("model failed", failed.Text);
        Assert.Equal(typeof(InvalidOperationException).FullName, failed.Metadata?[AgentKernelErrorMetadataKeys.ExceptionType]);
        Assert.Equal(AgentKernelErrorCodes.Configuration, failed.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode]);
        Assert.Equal(AgentKernelErrorCategory.Configuration.ToString(), failed.Metadata?[AgentKernelErrorMetadataKeys.ErrorCategory]);
        Assert.Equal(bool.FalseString, failed.Metadata?[AgentKernelErrorMetadataKeys.IsUserVisible]);
        Assert.True(failed.Metadata.TryReadKernelError(failed.Text, out AgentKernelError? error));
        Assert.Equal(AgentKernelErrorCategory.Configuration, error?.Category);
    }

    [Fact]
    public async Task AgentStreamProgressBridge_ForwardsProgressAsStreamEvents()
    {
        InMemoryAgentStreamSink streamSink = new();
        AgentStreamProgressBridge bridge = new(streamSink);

        bridge.Report(new OrchestrationEvent(
            OrchestrationEventType.ToolStarted,
            "session-bridge",
            "tool started",
            DateTimeOffset.UtcNow,
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = "thread-bridge" }));
        await bridge.FlushAsync();

        AgentStreamEvent @event = Assert.Single(streamSink.Events);
        Assert.Equal(AgentStreamEventKind.OrchestrationEvent, @event.Kind);
        Assert.Equal("session-bridge", @event.SessionId);
        Assert.Equal("thread-bridge", @event.ThreadId);
        Assert.Equal(OrchestrationEventType.ToolStarted, @event.OrchestrationEvent?.EventType);
    }

    private static Task<AgentKernel> CreateStreamingToolKernelAsync(
        IModelClient modelClient,
        CapturingToolExecutor toolExecutor,
        IReadOnlyList<ToolDefinition>? toolDefinitions = null)
    {
        return AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithToolCatalog(new StaticToolCatalog(toolDefinitions ?? new[]
            {
                new ToolDefinition("desktop.shell", "Shell", "Run shell.", ToolRiskLevel.Low)
            }))
            .WithModelClient(modelClient)
            .WithToolExecutor(toolExecutor)
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();
    }

    private sealed record StreamingToolCallDelta(
        int Index,
        string? CallId,
        string? ToolId,
        string? ArgumentsDelta);

    private sealed class StreamingModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "stream complete"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class StreamingOnlyModelClient : IStreamingModelClient, IModelClientCapabilityProvider
    {
        public int StreamingCalls { get; private set; }

        public int NonStreamingCalls { get; private set; }

        public ModelClientCapabilities Capabilities { get; } = new(
            "test",
            "stream-model",
            SupportsStreaming: true);

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            throw new InvalidOperationException("non-streaming completion should not be called");
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            yield return CreateModelEvent(request, AgentStreamEventKind.ModelToken, "hello ");
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return CreateModelEvent(request, AgentStreamEventKind.ModelToken, "world");
            yield return CreateModelEvent(
                request,
                AgentStreamEventKind.Diagnostic,
                "done",
                new Dictionary<string, string>
                {
                    [AgentStreamMetadataKeys.StreamDone] = "true",
                    [AgentStreamMetadataKeys.FinishReason] = "stop"
                });
        }

        private static AgentStreamEvent CreateModelEvent(
            ModelCompletionRequest request,
            AgentStreamEventKind kind,
            string text,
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
    }

    private sealed class ConfigurableToolCallingStreamingModelClient : IStreamingModelClient
    {
        private readonly IReadOnlyList<StreamingToolCallDelta> _deltas;

        public ConfigurableToolCallingStreamingModelClient(IReadOnlyList<StreamingToolCallDelta> deltas)
        {
            _deltas = deltas;
        }

        public int StreamingCalls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("non-streaming completion should not be called");
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            if (StreamingCalls == 1)
            {
                foreach (StreamingToolCallDelta delta in _deltas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return CreateToolCallDeltaEvent(request, delta);
                    await Task.Yield();
                }

                yield return CreateModelEvent(
                    request,
                    AgentStreamEventKind.Diagnostic,
                    "done",
                    new Dictionary<string, string>
                    {
                        [AgentStreamMetadataKeys.StreamDone] = "true",
                        [AgentStreamMetadataKeys.FinishReason] = "tool_calls"
                    });
                yield break;
            }

            yield return CreateModelEvent(request, AgentStreamEventKind.ModelToken, "tool complete");
            yield return CreateModelEvent(
                request,
                AgentStreamEventKind.Diagnostic,
                "done",
                new Dictionary<string, string>
                {
                    [AgentStreamMetadataKeys.StreamDone] = "true",
                    [AgentStreamMetadataKeys.FinishReason] = "stop"
                });
        }

        private static AgentStreamEvent CreateToolCallDeltaEvent(
            ModelCompletionRequest request,
            StreamingToolCallDelta delta)
        {
            Dictionary<string, string> metadata = new()
            {
                [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.ToolCall,
                [AgentStreamMetadataKeys.ToolCallIndex] = delta.Index.ToString()
            };

            if (!string.IsNullOrWhiteSpace(delta.CallId))
            {
                metadata[OrchestrationEventMetadataKeys.CallId] = delta.CallId;
            }

            if (!string.IsNullOrWhiteSpace(delta.ToolId))
            {
                metadata[OrchestrationEventMetadataKeys.ToolId] = delta.ToolId;
            }

            if (delta.ArgumentsDelta is not null)
            {
                metadata[AgentStreamMetadataKeys.ArgumentsDelta] = delta.ArgumentsDelta;
            }

            return CreateModelEvent(
                request,
                AgentStreamEventKind.ModelMessageDelta,
                delta.ArgumentsDelta ?? string.Empty,
                metadata);
        }

        private static AgentStreamEvent CreateModelEvent(
            ModelCompletionRequest request,
            AgentStreamEventKind kind,
            string text,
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
    }

    private sealed class ToolCallingStreamingModelClient : IStreamingModelClient
    {
        public int StreamingCalls { get; private set; }

        public int NonStreamingCalls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            throw new InvalidOperationException("non-streaming completion should not be called");
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            if (StreamingCalls == 1)
            {
                yield return CreateModelEvent(
                    request,
                    AgentStreamEventKind.ModelMessageDelta,
                    "{\"command\"",
                    new Dictionary<string, string>
                    {
                        [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.ToolCall,
                        [AgentStreamMetadataKeys.ToolCallIndex] = "0",
                        [OrchestrationEventMetadataKeys.CallId] = "call-stream-1",
                        [OrchestrationEventMetadataKeys.ToolId] = "desktop.shell",
                        [AgentStreamMetadataKeys.ArgumentsDelta] = "{\"command\""
                    });
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return CreateModelEvent(
                    request,
                    AgentStreamEventKind.ModelMessageDelta,
                    ":\"dir\"}",
                    new Dictionary<string, string>
                    {
                        [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.ToolCall,
                        [AgentStreamMetadataKeys.ToolCallIndex] = "0",
                        [AgentStreamMetadataKeys.ArgumentsDelta] = ":\"dir\"}"
                    });
                yield return CreateModelEvent(
                    request,
                    AgentStreamEventKind.Diagnostic,
                    "done",
                    new Dictionary<string, string>
                    {
                    [AgentStreamMetadataKeys.StreamDone] = "true",
                    [AgentStreamMetadataKeys.FinishReason] = "tool_calls"
                });
                yield break;
            }

            yield return CreateModelEvent(request, AgentStreamEventKind.ModelToken, "tool complete");
            yield return CreateModelEvent(
                request,
                AgentStreamEventKind.Diagnostic,
                "done",
                new Dictionary<string, string>
                {
                    [AgentStreamMetadataKeys.StreamDone] = "true",
                    [AgentStreamMetadataKeys.FinishReason] = "stop"
                });
        }

        private static AgentStreamEvent CreateModelEvent(
            ModelCompletionRequest request,
            AgentStreamEventKind kind,
            string text,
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
    }

    private sealed class DisabledStreamingModelClient : IStreamingModelClient, IModelClientCapabilityProvider
    {
        public int StreamingCalls { get; private set; }

        public int NonStreamingCalls { get; private set; }

        public ModelClientCapabilities Capabilities { get; } = new(
            "test",
            "disabled-stream-model",
            SupportsStreaming: false);

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "fallback complete"),
                Array.Empty<ToolCall>()));
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            await Task.Yield();
            yield return new AgentStreamEvent(
                Guid.NewGuid().ToString("N"),
                AgentStreamEventKind.Diagnostic,
                DateTimeOffset.UtcNow,
                request.Session.SessionId,
                request.Thread.ThreadId,
                request.Agent.AgentId,
                "unexpected streaming call");
            throw new InvalidOperationException("streaming completion should not be called");
        }
    }

    private sealed class ThrowingModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("model failed");
        }
    }

    private sealed class StreamingToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class CapturingToolExecutor : IToolExecutor
    {
        private readonly List<ToolCall> _calls = new();

        public ToolCall? LastCall { get; private set; }

        public IReadOnlyList<ToolCall> Calls => _calls;

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            LastCall = toolCall;
            _calls.Add(toolCall);
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "tool output"));
        }
    }
}
