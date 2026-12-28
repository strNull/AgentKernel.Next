using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolExecutionEvidenceRuntimeTests
{
    [Fact]
    public async Task RuntimeStoreComposition_ExposesQueryableToolExecutionStateStore()
    {
        InMemoryAgentRuntimeStore runtimeStore = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(new QueueModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolCatalog(new StaticToolCatalog(Array.Empty<ToolDefinition>()))
            .WithToolExecutor(new CountingExecutor())
            .BuildAsync();

        Assert.Same(runtimeStore, kernel.ToolExecutionStateStore);
    }

    [Fact]
    public void LegacyConstructors_PositionalNullLoggerRemainUnambiguous()
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        QueueModelClient modelClient = new(Array.Empty<ModelCompletionResponse>());
        EmptySkillRegistry skillRegistry = new();
        StaticToolCatalog toolCatalog = new(Array.Empty<ToolDefinition>());
        CountingExecutor executor = new();
        InMemoryApprovalStore approvalStore = new();
        DefaultMemoryContextPipeline memoryContextPipeline = new(conversationStore);

        _ = new DefaultAgentWorkflowRuntime(
            conversationStore,
            threadStore,
            modelClient,
            skillRegistry,
            toolCatalog,
            executor,
            approvalStore,
            memoryContextPipeline,
            (Microsoft.Extensions.Logging.ILogger<DefaultAgentWorkflowRuntime>?)null);
        _ = new DefaultAgentWorkflowRuntime(
            conversationStore,
            threadStore,
            modelClient,
            skillRegistry,
            toolCatalog,
            executor,
            approvalStore,
            memoryContextPipeline,
            new InMemoryExternalInputStore(),
            null);
    }

    [Fact]
    public async Task CustomPipeline_CannotBypassAuthoritativeLifecycle()
    {
        InMemoryToolExecutionStateStore stateStore = new();
        InspectingPipeline pipeline = new(stateStore);
        RuntimeScenario scenario = CreateScenario(stateStore, pipeline);

        AgentRunResult result = await scenario.Runtime.RunAsync(scenario.Agent, CreateRequest("run-custom"));

        ToolExecutionState state = Assert.Single(await stateStore.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(RunId: "run-custom")));
        Assert.True(result.IsCompleted);
        Assert.Equal(1, pipeline.ExecutionCount);
        Assert.True(pipeline.ObservedStartedBeforeEntry);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, state.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, state.EffectKnowledge);
        Assert.Equal(state.ExecutionId, Assert.Single(result.ToolResults).Metadata?[ToolExecutionMetadataKeys.ExecutionId]);
    }

    [Fact]
    public async Task PrepareOrStartPersistenceFailure_PreventsPipelineEntry()
    {
        foreach (FailurePoint failurePoint in new[] { FailurePoint.Prepare, FailurePoint.Start })
        {
            FaultingStateStore stateStore = new(failurePoint);
            CountingPipeline pipeline = new();
            RuntimeScenario scenario = CreateScenario(stateStore, pipeline, $"-{failurePoint}");

            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => scenario.Runtime.RunAsync(scenario.Agent, CreateRequest($"run-{failurePoint}")));

            Assert.Contains("simulated", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, pipeline.ExecutionCount);
        }
    }

    [Fact]
    public async Task TerminalPersistenceFailure_LeavesStartedUnknownAndStopsToolProjection()
    {
        FaultingStateStore stateStore = new(FailurePoint.Complete);
        CountingPipeline pipeline = new();
        RuntimeScenario scenario = CreateScenario(stateStore, pipeline, "-terminal");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Runtime.RunAsync(scenario.Agent, CreateRequest("run-terminal")));

        ToolExecutionState state = Assert.Single(await stateStore.Inner.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(RunId: "run-terminal")));
        Assert.Equal(1, pipeline.ExecutionCount);
        Assert.Equal(ToolExecutionLifecycleState.Started, state.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, state.EffectKnowledge);
        IReadOnlyList<MultimodalMessage> messages = await scenario.ConversationStore.GetMessagesAsync(
            "thread-run-terminal",
            20);
        Assert.DoesNotContain(messages, message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task NonCooperativeTimeout_IsTerminalUnknownAndLateSuccessCannotOverwriteIt()
    {
        InMemoryToolExecutionStateStore stateStore = new();
        BlockingExecutor executor = new();
        DefaultToolExecutionPipeline timeoutPipeline = new(
            executor,
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionResultNormalizationMiddleware(),
                new ToolExecutionExceptionMiddleware(),
                new ToolExecutionTimeoutMiddleware(TimeSpan.FromMilliseconds(20))
            });
        RuntimeScenario scenario = CreateScenario(stateStore, timeoutPipeline, "-timeout");

        AgentRunResult result = await scenario.Runtime.RunAsync(scenario.Agent, CreateRequest("run-timeout"));
        ToolExecutionState beforeRelease = Assert.Single(
            await stateStore.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(RunId: "run-timeout")));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, beforeRelease.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, beforeRelease.EffectKnowledge);
        Assert.Equal(ToolExecutionFailureKind.Timeout, beforeRelease.Result?.FailureKind);
        Assert.Equal(1, executor.ExecutionCount);

        executor.Release();
        await executor.Returned.WaitAsync(TimeSpan.FromSeconds(2));

        ToolExecutionState afterRelease = Assert.IsType<ToolExecutionState>(
            await stateStore.GetToolExecutionStateAsync(beforeRelease.ExecutionId));
        Assert.Equal(beforeRelease, afterRelease);
        Assert.Equal(ToolExecutionFailureKind.Timeout, Assert.Single(result.ToolResults).FailureKind);
        Assert.Equal(1, executor.ExecutionCount);
    }

    [Fact]
    public async Task Convergence_TerminalToolEvidenceAndProjectedHistoryRemainAuthoritativeAndComplete()
    {
        InMemoryToolExecutionStateStore stateStore = new();
        CountingPipeline pipeline = new();
        RuntimeScenario scenario = CreateScenario(stateStore, pipeline, "-convergence");

        AgentRunResult result = await scenario.Runtime.RunAsync(
            scenario.Agent,
            CreateRequest("run-convergence"));
        ToolExecutionState canonicalBeforeSelection = Assert.Single(
            await stateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(RunId: "run-convergence")));
        IReadOnlyList<MultimodalMessage> raw = await scenario.ConversationStore.GetMessagesAsync(
            "thread-run-convergence",
            int.MaxValue);
        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            raw,
            targetMessageCount: 3);
        ToolExecutionState canonicalAfterSelection = Assert.IsType<ToolExecutionState>(
            await stateStore.GetToolExecutionStateAsync(canonicalBeforeSelection.ExecutionId));

        Assert.True(result.IsCompleted);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, canonicalBeforeSelection.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, canonicalBeforeSelection.EffectKnowledge);
        Assert.Equal(canonicalBeforeSelection, canonicalAfterSelection);
        Assert.Contains(selection.Messages, message => message.ToolCalls?.Count == 1);
        MultimodalMessage projectedTool = Assert.Single(
            selection.Messages, message => message.Role == MessageRole.Tool);
        Assert.Equal(canonicalBeforeSelection.Preparation.CallId, projectedTool.ToolCallId);
        Assert.Equal(canonicalBeforeSelection.Preparation.ToolId, projectedTool.Name);
        Assert.Equal(canonicalBeforeSelection.Result?.Output, projectedTool.GetPrimaryText());
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    private static RuntimeScenario CreateScenario(
        IToolExecutionStateStore stateStore,
        IToolExecutionPipeline pipeline,
        string suffix = "")
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        string toolId = $"evidence.tool{suffix}";
        QueueModelClient model = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Using evidence Tool."),
                new[] { new ToolCall("provider-call", toolId, "{}") }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Done."),
                Array.Empty<ToolCall>())
        });
        AgentProfile agent = AgentProfile.CreateBasic(
            $"evidence-agent{suffix}",
            "Evidence Agent",
            "Test durable Tool execution evidence.");
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStore,
            model,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(toolId, "Evidence Tool", "Test Tool.", ToolRiskLevel.Low)
            }),
            new CountingExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            null,
            stateStore,
            toolExecutionPipeline: pipeline);
        return new RuntimeScenario(runtime, conversationStore, agent);
    }

    private static AgentRunRequest CreateRequest(string runId) => new(
        $"session-{runId}",
        MultimodalMessageFactory.Text(MessageRole.User, "execute"),
        $"thread-{runId}",
        Options: new AgentRunOptions(RunId: runId));

    private sealed record RuntimeScenario(
        DefaultAgentWorkflowRuntime Runtime,
        InMemoryConversationStore ConversationStore,
        AgentProfile Agent);

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses) =>
            _responses = new Queue<ModelCompletionResponse>(responses);

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_responses.Dequeue());
    }

    private sealed class CountingExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
    }

    private sealed class CountingPipeline : IToolExecutionPipeline
    {
        private int _executionCount;
        public int ExecutionCount => Volatile.Read(ref _executionCount);

        public Task<ToolResult> ExecuteAsync(
            ToolExecutionPipelineContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            return Task.FromResult(new ToolResult(
                context.ToolCall.CallId,
                context.ToolDefinition.ToolId,
                true,
                "ok"));
        }
    }

    private sealed class InspectingPipeline : IToolExecutionPipeline
    {
        private readonly IToolExecutionStateStore _store;
        private int _executionCount;
        public InspectingPipeline(IToolExecutionStateStore store) => _store = store;
        public int ExecutionCount => Volatile.Read(ref _executionCount);
        public bool ObservedStartedBeforeEntry { get; private set; }

        public async Task<ToolResult> ExecuteAsync(
            ToolExecutionPipelineContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            ToolExecutionState? state = await _store.GetToolExecutionStateAsync(
                Assert.IsType<string>(context.ExecutionId),
                cancellationToken);
            ObservedStartedBeforeEntry = state?.Lifecycle == ToolExecutionLifecycleState.Started &&
                state.EffectKnowledge == ToolEffectKnowledge.Unknown;
            return new ToolResult(context.ToolCall.CallId, context.ToolDefinition.ToolId, true, "ok");
        }
    }

    private sealed class BlockingExecutor : IToolExecutor
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _returned =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executionCount;

        public int ExecutionCount => Volatile.Read(ref _executionCount);
        public Task Returned => _returned.Task;
        public void Release() => _release.TrySetResult();

        public async Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            await _release.Task;
            _returned.TrySetResult();
            return new ToolResult(toolCall.CallId, toolCall.ToolId, true, "late success");
        }
    }

    private enum FailurePoint
    {
        Prepare,
        Start,
        Complete
    }

    private sealed class FaultingStateStore : IToolExecutionStateStore
    {
        private readonly FailurePoint _failurePoint;
        public FaultingStateStore(FailurePoint failurePoint) => _failurePoint = failurePoint;
        public InMemoryToolExecutionStateStore Inner { get; } = new();

        public Task<ToolExecutionPrepareResult> TryPrepareAsync(
            ToolExecutionPreparation preparation,
            CancellationToken cancellationToken = default) =>
            _failurePoint == FailurePoint.Prepare
                ? Task.FromException<ToolExecutionPrepareResult>(new InvalidOperationException("simulated prepare failure"))
                : Inner.TryPrepareAsync(preparation, cancellationToken);

        public Task<ToolExecutionStartResult> TryStartAsync(
            ToolExecutionStartRequest request,
            CancellationToken cancellationToken = default) =>
            _failurePoint == FailurePoint.Start
                ? Task.FromException<ToolExecutionStartResult>(new InvalidOperationException("simulated start failure"))
                : Inner.TryStartAsync(request, cancellationToken);

        public Task<ToolExecutionCompleteResult> TryCompleteAsync(
            ToolExecutionCompletion completion,
            CancellationToken cancellationToken = default) =>
            _failurePoint == FailurePoint.Complete
                ? Task.FromException<ToolExecutionCompleteResult>(new InvalidOperationException("simulated completion failure"))
                : Inner.TryCompleteAsync(completion, cancellationToken);

        public Task<ToolExecutionState?> GetToolExecutionStateAsync(
            string executionId,
            CancellationToken cancellationToken = default) =>
            Inner.GetToolExecutionStateAsync(executionId, cancellationToken);

        public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
            ToolExecutionStateQuery query,
            CancellationToken cancellationToken = default) =>
            Inner.QueryToolExecutionStatesAsync(query, cancellationToken);
    }
}
