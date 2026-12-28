using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunControlTests
{
    [Fact]
    public async Task RunAsync_StopsBeforeModel_WhenCancelSignalExists()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-control", "Control", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryAgentRunControlStore runControlStore = new();
        await runControlStore.SignalAsync(new AgentRunControlSignal(
            "signal-cancel",
            "thread-cancel",
            AgentRunControlSignalKind.Cancel,
            DateTimeOffset.UtcNow,
            "session-cancel",
            agent.AgentId,
            "cancel requested"));

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            new CountingModelClient(),
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new CountingToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            runControlStore: runControlStore);

        AgentRunResult result = await runtime.RunAsync(
            agent,
            new AgentRunRequest(
                "session-cancel",
                MultimodalMessageFactory.Text(MessageRole.User, "cancel me"),
                "thread-cancel"));

        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Cancelled, result.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Cancelled, result.Checkpoint?.Kind);
        Assert.Equal("signal-cancel", result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.ControlSignalId]);
        Assert.Equal(AgentRunControlSignalKind.Cancel.ToString(), result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind]);
        Assert.Equal("cancel requested", result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.Reason]);
        Assert.NotNull(result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.RequestedAtUtc]);
    }

    [Fact]
    public async Task RunAsync_SuspendsBeforeToolExecution_WhenSuspendSignalArrivesAfterModel()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-suspend", "Suspend", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryAgentRunControlStore runControlStore = new();
        CountingToolExecutor toolExecutor = new();

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            new SignalingModelClient(runControlStore),
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("test.tool", "Test Tool", "Test tool.", ToolRiskLevel.Low)
            }),
            toolExecutor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            runControlStore: runControlStore);

        AgentRunResult result = await runtime.RunAsync(
            agent,
            new AgentRunRequest(
                "session-suspend",
                MultimodalMessageFactory.Text(MessageRole.User, "run then suspend"),
                "thread-suspend"));

        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Suspended, result.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Suspended, result.Checkpoint?.Kind);
        Assert.Equal("signal-suspend", result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.ControlSignalId]);
        Assert.Equal(AgentRunControlSignalKind.Suspend.ToString(), result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind]);
        Assert.Equal("suspend requested", result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.Reason]);
        Assert.NotNull(result.Checkpoint?.Metadata?[AgentRunControlMetadataKeys.RequestedAtUtc]);
        Assert.Equal(0, toolExecutor.CallCount);
        Assert.Empty(result.ToolResults);
    }

    [Fact]
    public async Task PreflightRunControlAsync_ReturnsIssuesBeforeSignalIsWritten()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-control-preflight", "Control", "Test agent.");
        InMemoryAgentRuntimeStore runtimeStore = new();
        SessionDescriptor session = await runtimeStore.GetOrCreateSessionAsync("session-control-preflight", agent);
        ConversationThread thread = await runtimeStore.GetOrCreateAsync(session, "thread-control-preflight");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(new CountingModelClient())
            .WithToolExecutor(new CountingToolExecutor())
            .BuildAsync();

        RunControlPreflightResult ready = await kernel.PreflightRunControlAsync(new RunControlPreflightRequest(
            thread.ThreadId,
            AgentRunControlSignalKind.Suspend,
            session.SessionId,
            agent.AgentId));
        RunControlPreflightResult mismatch = await kernel.PreflightRunControlAsync(new RunControlPreflightRequest(
            thread.ThreadId,
            AgentRunControlSignalKind.Cancel,
            "other-session",
            "other-agent"));
        RunControlPreflightResult missing = await kernel.PreflightRunControlAsync(new RunControlPreflightRequest(
            "missing-thread",
            AgentRunControlSignalKind.Cancel));
        RunControlPreflightResult none = await kernel.PreflightRunControlAsync(new RunControlPreflightRequest(
            thread.ThreadId,
            AgentRunControlSignalKind.None));

        await runtimeStore.UpdateStatusAsync(thread.ThreadId, ConversationThreadStatus.Completed);
        RunControlPreflightResult terminal = await kernel.PreflightRunControlAsync(new RunControlPreflightRequest(
            thread.ThreadId,
            AgentRunControlSignalKind.Cancel,
            session.SessionId,
            agent.AgentId));

        Assert.True(ready.CanSignal);
        Assert.Equal(thread.ThreadId, ready.Thread?.ThreadId);
        Assert.False(mismatch.CanSignal);
        Assert.Contains(mismatch.Issues, issue => issue.Code == RunControlPreflightIssueCodes.SessionMismatch);
        Assert.Contains(mismatch.Issues, issue => issue.Code == RunControlPreflightIssueCodes.AgentMismatch);
        Assert.False(missing.CanSignal);
        Assert.Contains(missing.Issues, issue => issue.Code == RunControlPreflightIssueCodes.ThreadNotFound);
        Assert.False(none.CanSignal);
        Assert.Contains(none.Issues, issue => issue.Code == RunControlPreflightIssueCodes.NoControlRequested);
        Assert.False(terminal.CanSignal);
        Assert.Contains(terminal.Issues, issue => issue.Code == RunControlPreflightIssueCodes.ThreadAlreadyTerminal);
    }

    [Fact]
    public async Task TryRequestRunControlAsync_WritesSignalOnlyWhenPreflightPasses()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-control-safe", "Control", "Test agent.");
        InMemoryAgentRuntimeStore runtimeStore = new();
        SessionDescriptor session = await runtimeStore.GetOrCreateSessionAsync("session-control-safe", agent);
        ConversationThread activeThread = await runtimeStore.GetOrCreateAsync(session, "thread-control-safe-active");
        ConversationThread completedThread = await runtimeStore.GetOrCreateAsync(session, "thread-control-safe-completed");
        await runtimeStore.UpdateStatusAsync(completedThread.ThreadId, ConversationThreadStatus.Completed);
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(new CountingModelClient())
            .WithToolExecutor(new CountingToolExecutor())
            .BuildAsync();

        RunControlRequestResult accepted = await kernel.TryRequestRunCancelAsync(
            activeThread.ThreadId,
            session.SessionId,
            agent.AgentId,
            "stop safely");
        RunControlRequestResult rejected = await kernel.TryRequestRunSuspendAsync(
            completedThread.ThreadId,
            session.SessionId,
            agent.AgentId,
            "too late");

        AgentRunControlSignal? activeSignal = await runtimeStore.GetLatestAsync(activeThread.ThreadId);
        AgentRunControlSignal? completedSignal = await runtimeStore.GetLatestAsync(completedThread.ThreadId);

        Assert.True(accepted.IsAccepted);
        Assert.True(accepted.Preflight.CanSignal);
        Assert.NotNull(accepted.Signal);
        Assert.Equal(activeSignal?.SignalId, accepted.Signal.SignalId);
        Assert.Equal(AgentRunControlSignalKind.Cancel, activeSignal?.Kind);
        Assert.Equal("stop safely", activeSignal?.Reason);
        Assert.False(rejected.IsAccepted);
        Assert.Null(rejected.Signal);
        Assert.Contains(rejected.Preflight.Issues, issue => issue.Code == RunControlPreflightIssueCodes.ThreadAlreadyTerminal);
        Assert.Null(completedSignal);
    }

    private sealed class CountingModelClient : IModelClient
    {
        public int CallCount { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "unexpected"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class SignalingModelClient : IModelClient
    {
        private readonly IAgentRunControlStore _runControlStore;

        public SignalingModelClient(IAgentRunControlStore runControlStore)
        {
            _runControlStore = runControlStore;
        }

        public async Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            await _runControlStore.SignalAsync(new AgentRunControlSignal(
                "signal-suspend",
                request.Thread.ThreadId,
                AgentRunControlSignalKind.Suspend,
                DateTimeOffset.UtcNow,
                request.Session.SessionId,
                request.Agent.AgentId,
                "suspend requested"),
                cancellationToken);

            return new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I will call a tool."),
                new[]
                {
                    new ToolCall("call-suspend", "test.tool", "{}")
                });
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        public int CallCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
        }
    }
}
