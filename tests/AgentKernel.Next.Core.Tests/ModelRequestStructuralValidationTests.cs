using System.Runtime.CompilerServices;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ModelRequestStructuralValidationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidFinalRequest_IsRejectedBeforeEveryExecutorPath(bool streaming)
    {
        MultimodalMessage orphanTool = new(
            "message-orphan",
            MessageRole.Tool,
            new MessagePart[] { new TextMessagePart("secret-output") },
            DateTimeOffset.UnixEpoch,
            "test.tool",
            "call-orphan");
        FixedMemoryContextPipeline pipeline = new(new[] { orphanTool });
        CountingModelClient modelClient = new();
        CountingModelInvocationExecutor executor = new();
        AgentKernel kernel = await CreateKernelAsync(pipeline, modelClient, executor);
        AgentProfile agent = AgentProfile.CreateBasic("agent-invalid-structure", "Guard", "Guard test.");
        AgentRunRequest request = new(
            "session-invalid-structure",
            MultimodalMessageFactory.Text(MessageRole.User, "run"),
            "thread-invalid-structure");

        ModelMessageStructureException exception = streaming
            ? await Assert.ThrowsAsync<ModelMessageStructureException>(() =>
                kernel.RunStreamingAsync(agent, request, new InMemoryAgentStreamSink()))
            : await Assert.ThrowsAsync<ModelMessageStructureException>(() =>
                kernel.RunAsync(agent, request));

        Assert.Equal(ModelMessageStructureIssueCodes.OrphanToolResult, exception.Issue.Code);
        Assert.Equal(0, executor.NonStreamingCalls);
        Assert.Equal(0, executor.StreamingCalls);
        Assert.Equal(0, modelClient.NonStreamingCalls);
        Assert.Equal(0, modelClient.StreamingCalls);
        Assert.DoesNotContain("secret-output", exception.Message, StringComparison.Ordinal);
        Assert.Same(orphanTool, Assert.Single(pipeline.Messages));
    }

    [Fact]
    public async Task InvalidRawHistoryOutsideWindow_IsNotHiddenAndNeverReachesExecutor()
    {
        const string threadId = "thread-old-invalid-structure";
        InMemoryAgentRuntimeStore store = new();
        await store.AppendMessageAsync(
            threadId,
            new MultimodalMessage(
                "message-old-orphan",
                MessageRole.Tool,
                new MessagePart[] { new TextMessagePart("old-secret-output") },
                DateTimeOffset.UnixEpoch,
                "test.tool",
                "call-old-orphan"));
        for (int index = 0; index < 30; index++)
        {
            await store.AppendMessageAsync(
                threadId,
                MultimodalMessageFactory.Text(
                    index % 2 == 0 ? MessageRole.User : MessageRole.Assistant,
                    $"message-{index:00}"));
        }

        CountingModelClient modelClient = new();
        CountingModelInvocationExecutor executor = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(modelClient)
            .WithModelInvocationExecutor(executor)
            .WithToolExecutor(new NoOpToolExecutor())
            .BuildAsync();

        ModelMessageStructureException exception = await Assert.ThrowsAsync<ModelMessageStructureException>(() =>
            kernel.RunAsync(
                AgentProfile.CreateBasic("agent-old-invalid", "Guard", "Guard test."),
                new AgentRunRequest(
                    "session-old-invalid",
                    MultimodalMessageFactory.Text(MessageRole.User, "run"),
                    threadId)));

        Assert.Equal(ModelMessageStructureIssueCodes.OrphanToolResult, exception.Issue.Code);
        Assert.Equal(0, executor.NonStreamingCalls);
        Assert.Equal(0, executor.StreamingCalls);
        Assert.Equal(0, modelClient.NonStreamingCalls);
        Assert.Equal(0, modelClient.StreamingCalls);
        Assert.DoesNotContain("old-secret-output", exception.Message, StringComparison.Ordinal);

        IReadOnlyList<MultimodalMessage> persisted = await store.GetMessagesAsync(threadId, int.MaxValue);
        Assert.Equal("message-old-orphan", persisted[0].MessageId);
        Assert.Equal("call-old-orphan", persisted[0].ToolCallId);
        Assert.Equal(32, persisted.Count);
    }

    [Fact]
    public async Task ValidFinalRequest_ReachesProviderNeutralExecutorWithoutReordering()
    {
        ToolCall callA = new("call-a", "test.tool", "{}");
        ToolCall callB = new("call-b", "test.tool", "{}");
        MultimodalMessage[] protocolMessages =
        [
            MultimodalMessageFactory.Text(MessageRole.User, "use tools"),
            MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                string.Empty,
                toolCalls: new[] { callA, callB }),
            MultimodalMessageFactory.ToolResult(new ToolResult(callA.CallId, callA.ToolId, true, "a")),
            MultimodalMessageFactory.ToolResult(new ToolResult(callB.CallId, callB.ToolId, true, "b"))
        ];
        FixedMemoryContextPipeline pipeline = new(protocolMessages);
        CountingModelClient modelClient = new();
        CountingModelInvocationExecutor executor = new();
        AgentKernel kernel = await CreateKernelAsync(pipeline, modelClient, executor);

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-valid-structure", "Guard", "Guard test."),
            new AgentRunRequest(
                "session-valid-structure",
                MultimodalMessageFactory.Text(MessageRole.User, "run"),
                "thread-valid-structure"));

        Assert.True(result.IsCompleted);
        Assert.Equal(1, executor.NonStreamingCalls);
        Assert.Equal(0, executor.StreamingCalls);
        ModelCompletionRequest captured = Assert.IsType<ModelCompletionRequest>(executor.LastRequest);
        ProviderMessageProtocol.Validate(captured.Messages);
        Assert.Equal(
            new[]
            {
                MessageRole.System,
                MessageRole.User,
                MessageRole.Assistant,
                MessageRole.Tool,
                MessageRole.Tool
            },
            captured.Messages.Select(message => message.Role));
        Assert.Equal(
            protocolMessages.Select(message => message.MessageId),
            captured.Messages.Skip(1).Select(message => message.MessageId));
    }

    [Fact]
    public async Task Convergence_ResponseRepairRequestCannotBypassStructuralValidation()
    {
        CountingModelClient modelClient = new();
        RepairPoisoningModelInvocationExecutor executor = new();
        AgentKernel kernel = await CreateKernelAsync(
            new FixedMemoryContextPipeline(Array.Empty<MultimodalMessage>()),
            modelClient,
            executor);

        ModelMessageStructureException exception = await Assert.ThrowsAsync<ModelMessageStructureException>(() =>
            kernel.RunAsync(
                AgentProfile.CreateBasic("agent-repair-guard", "Repair Guard", "Repair guard test."),
                new AgentRunRequest(
                    "session-repair-guard",
                    MultimodalMessageFactory.Text(MessageRole.User, "return json"),
                    "thread-repair-guard",
                    Options: new AgentRunOptions(
                        ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 1)))));

        Assert.Equal(ModelMessageStructureIssueCodes.UnexpectedMessageInToolGroup, exception.Issue.Code);
        Assert.Equal(1, executor.NonStreamingCalls);
        Assert.Equal(0, modelClient.NonStreamingCalls);
        Assert.Equal(0, modelClient.StreamingCalls);
    }

    private static Task<AgentKernel> CreateKernelAsync(
        IMemoryContextPipeline pipeline,
        IModelClient modelClient,
        IModelInvocationExecutor executor)
    {
        return AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithMemoryContextPipeline(pipeline)
            .WithModelClient(modelClient)
            .WithModelInvocationExecutor(executor)
            .WithToolExecutor(new NoOpToolExecutor())
            .BuildAsync();
    }

    private sealed class FixedMemoryContextPipeline : IMemoryContextPipeline
    {
        public FixedMemoryContextPipeline(IReadOnlyList<MultimodalMessage> messages)
        {
            Messages = messages;
        }

        public IReadOnlyList<MultimodalMessage> Messages { get; }

        public Task<MemoryContextEnvelope> BuildAsync(
            MemoryContextRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new MemoryContextEnvelope(
                Messages,
                Array.Empty<RetrievedMemoryItem>(),
                Messages));
        }
    }

    private sealed class CountingModelClient : IStreamingModelClient
    {
        public int NonStreamingCalls { get; private set; }

        public int StreamingCalls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            throw new InvalidOperationException("Model client must not be reached directly.");
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CountingModelInvocationExecutor : IModelInvocationExecutor
    {
        public int NonStreamingCalls { get; private set; }

        public int StreamingCalls { get; private set; }

        public ModelCompletionRequest? LastRequest { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            IModelClient modelClient,
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            LastRequest = request;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>()));
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            IStreamingModelClient modelClient,
            ModelCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            LastRequest = request;
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class RepairPoisoningModelInvocationExecutor : IModelInvocationExecutor
    {
        public int NonStreamingCalls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            IModelClient modelClient,
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            ToolCall unresolved = new("call-repair-poison", "test.tool", "{}");
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not-json"),
                new[] { unresolved }));
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            IStreamingModelClient modelClient,
            ModelCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class NoOpToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
