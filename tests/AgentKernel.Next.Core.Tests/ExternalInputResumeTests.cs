using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class ExternalInputResumeTests
{
    [Fact]
    public async Task RequestAndResumeExternalInput_ContinuesSameRunAndThreadAtNextIteration()
    {
        const string runId = "run-external-input";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryExternalInputStore externalInputStore = new();
        CountingToolExecutor executor = new();
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I need one value."),
                new[]
                {
                    new ToolCall(
                        "call-external-input",
                        "kernel.request_external_input",
                        """{"prompt":"Provide the missing value.","inputKind":"text"}""")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Input received."),
                Array.Empty<ToolCall>())
        });
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            externalInputStore,
            modelClient,
            Array.Empty<ToolDefinition>(),
            executor);
        AgentProfile agent = CreateAgent();

        AgentRunResult paused = await orchestrator.RunAsync(
            agent,
            CreateRequest(runId, "Continue only after I provide a value."));

        ExternalInputRequest pending =
            Assert.IsType<ExternalInputRequest>(paused.PendingExternalInput);
        Assert.False(paused.IsCompleted);
        Assert.Null(paused.PendingApproval);
        Assert.Equal(runId, pending.RunId);
        Assert.Equal(paused.Thread.ThreadId, pending.ThreadId);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, paused.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.AwaitingExternalInput, paused.Checkpoint?.Kind);
        Assert.Equal(pending.RequestId, paused.Checkpoint?.Metadata?[
            OrchestrationEventMetadataKeys.ExternalInputRequestId]);
        ConversationThread? storedWaitingThread =
            await threadStore.GetAsync(paused.Thread.ThreadId);
        WorkflowCheckpoint? storedWaitingCheckpoint =
            await threadStore.GetLatestCheckpointAsync(paused.Thread.ThreadId);
        ExternalInputRequest storedPendingRequest = Assert.Single(
            await externalInputStore.QueryRequestsAsync(
                new ExternalInputQuery(
                    ThreadId: paused.Thread.ThreadId,
                    State: ExternalInputRequestState.Pending)));
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, storedWaitingThread?.Status);
        Assert.Equal(WorkflowCheckpointKind.AwaitingExternalInput, storedWaitingCheckpoint?.Kind);
        Assert.Equal(pending.RequestId, storedPendingRequest.RequestId);
        Assert.Contains(
            modelClient.Requests[0].AvailableTools,
            tool => tool.ToolId == "kernel.request_external_input");

        MultimodalMessage suppliedInput =
            MultimodalMessageFactory.Text(MessageRole.User, "The missing value is 42.");
        AgentRunResult resumed = await orchestrator.ResumeExternalInputAsync(
            agent,
            new ExternalInputResumeRequest(
                paused.Session.SessionId,
                paused.Thread.ThreadId,
                pending.RequestId,
                suppliedInput,
                "resume-once"));

        Assert.True(resumed.IsCompleted);
        Assert.Null(resumed.PendingExternalInput);
        Assert.Equal(paused.Session.SessionId, resumed.Session.SessionId);
        Assert.Equal(paused.Thread.ThreadId, resumed.Thread.ThreadId);
        Assert.Equal(runId, resumed.Checkpoint?.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(2, modelClient.Requests.Count);
        Assert.Equal(0, modelClient.Requests[0].Iteration);
        Assert.Equal(1, modelClient.Requests[1].Iteration);
        Assert.Equal(WorkflowCheckpointKind.ExternalInputReceived, modelClient.Requests[1].Checkpoint?.Kind);
        Assert.Equal(0, executor.ExecutionCount);
        int resumedToolMessageIndex = IndexOf(modelClient.Requests[1].Messages, message =>
            message.Role == MessageRole.Tool &&
            message.ToolCallId == "call-external-input");
        int resumedUserInputIndex = IndexOf(modelClient.Requests[1].Messages, message =>
            message.MessageId == suppliedInput.MessageId);
        Assert.True(resumedToolMessageIndex >= 0);
        Assert.True(resumedUserInputIndex > resumedToolMessageIndex);

        ToolResult resumeResult = Assert.Single(resumed.ToolResults);
        Assert.Equal("call-external-input", resumeResult.CallId);
        Assert.Equal(ExternalInputResolutionCodes.InputReceived, resumeResult.Code);

        IReadOnlyList<MultimodalMessage> messages = await conversationStore.GetMessagesAsync(
            resumed.Thread.ThreadId,
            20);
        int toolMessageIndex = IndexOf(messages, message =>
            message.Role == MessageRole.Tool &&
            message.ToolCallId == "call-external-input");
        int userInputIndex = IndexOf(messages, message =>
            message.MessageId == suppliedInput.MessageId);
        Assert.True(toolMessageIndex >= 0);
        Assert.True(userInputIndex > toolMessageIndex);

        ExternalInputResolution? resolution =
            await externalInputStore.GetResolutionAsync(pending.RequestId);
        Assert.NotNull(resolution);
        Assert.Equal(suppliedInput.MessageId, resolution.UserMessageId);
    }

    [Fact]
    public async Task ExternalInputMixedWithOrdinaryTool_RejectsEntireBatchWithoutExecution()
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryExternalInputStore externalInputStore = new();
        InMemoryToolExecutionStateStore toolExecutionStateStore = new();
        CountingToolExecutor executor = new();
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Invalid mixed batch."),
                new[]
                {
                    new ToolCall(
                        "call-external-mixed",
                        "kernel.request_external_input",
                        """{"prompt":"Provide input.","inputKind":"text"}"""),
                    new ToolCall("call-ordinary-mixed", "utility.echo", """{"value":"hello"}""")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Recovered."),
                Array.Empty<ToolCall>())
        });
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            externalInputStore,
            modelClient,
            new[] { CreateTool("utility.echo") },
            executor,
            toolExecutionStateStore);

        AgentRunResult result = await orchestrator.RunAsync(
            CreateAgent(),
            CreateRequest("run-external-mixed", "Try a mixed batch."));

        Assert.True(result.IsCompleted);
        Assert.Null(result.PendingExternalInput);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(2, modelClient.Requests.Count);
        Assert.Equal(2, result.ToolResults.Count);
        Assert.All(result.ToolResults, toolResult =>
        {
            Assert.False(toolResult.Success);
            Assert.Equal("externalInput.protocolError", toolResult.Code);
            Assert.Equal(ToolExecutionFailureKind.InvalidArguments, toolResult.FailureKind);
        });
        IReadOnlyList<ToolExecutionState> executionStates =
            await toolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(RunId: "run-external-mixed"));
        Assert.Equal(2, executionStates.Count);
        Assert.All(executionStates, state =>
        {
            Assert.Equal(ToolExecutionLifecycleState.Terminal, state.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.KnownNotExecuted, state.EffectKnowledge);
            Assert.Null(state.StartClaimId);
            Assert.Equal("externalInput.protocolError", state.Result?.Code);
        });
    }

    [Fact]
    public async Task ExternalInputSupport_DoesNotChangeApprovalPauseBehavior()
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryExternalInputStore externalInputStore = new();
        CountingToolExecutor executor = new();
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval required."),
                new[] { new ToolCall("call-risky", "system.change", "{}") })
        });
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            externalInputStore,
            modelClient,
            new[] { CreateTool("system.change", ToolRiskLevel.High) },
            executor);

        AgentRunResult result = await orchestrator.RunAsync(
            CreateAgent(),
            CreateRequest("run-approval-regression", "Perform a risky change."));

        Assert.NotNull(result.PendingApproval);
        Assert.Null(result.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.WaitingForApproval, result.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.AwaitingApproval, result.Checkpoint?.Kind);
        Assert.Equal(0, executor.ExecutionCount);
    }

    private static DefaultAgentOrchestrator CreateOrchestrator(
        InMemoryConversationStore conversationStore,
        InMemoryThreadStateStore threadStore,
        InMemoryExternalInputStore externalInputStore,
        IModelClient modelClient,
        IReadOnlyList<ToolDefinition> tools,
        IToolExecutor executor,
        IToolExecutionStateStore? toolExecutionStateStore = null)
    {
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(tools),
            executor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: NullLogger<DefaultMemoryContextPipeline>.Instance),
            externalInputStore,
            NullLogger<DefaultAgentWorkflowRuntime>.Instance,
            toolExecutionStateStore ?? new InMemoryToolExecutionStateStore());

        return new DefaultAgentOrchestrator(
            runtime,
            NullLogger<DefaultAgentOrchestrator>.Instance);
    }

    private static AgentRunRequest CreateRequest(string runId, string text)
    {
        return new AgentRunRequest(
            $"session-{runId}",
            MultimodalMessageFactory.Text(MessageRole.User, text),
            ThreadId: $"thread-{runId}",
            Options: new AgentRunOptions(RunId: runId));
    }

    private static AgentProfile CreateAgent()
    {
        return new AgentProfile(
            "external-input-agent",
            "External Input Agent",
            "Test external input pause and resume.",
            new AgentExecutionPolicy(MaxToolIterations: 4));
    }

    private static ToolDefinition CreateTool(
        string toolId,
        ToolRiskLevel riskLevel = ToolRiskLevel.Low)
    {
        return new ToolDefinition(
            toolId,
            toolId,
            "External input resume test tool.",
            riskLevel);
    }

    private static int IndexOf(
        IReadOnlyList<MultimodalMessage> messages,
        Func<MultimodalMessage, bool> predicate)
    {
        for (int index = 0; index < messages.Count; index++)
        {
            if (predicate(messages[index]))
            {
                return index;
            }
        }

        return -1;
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        public int ExecutionCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            return Task.FromResult(
                new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
        }
    }
}
