using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class RuntimeObservabilityTests
{
    [Fact]
    public async Task RunAsync_NormalToolFlow_CorrelatesRunToolResultAndCheckpoint()
    {
        const string runId = "run-observability-normal";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        QueueModelClient modelClient = CreateToolThenAnswerModel(
            new ToolCall("call-normal", "utility.echo", """{"value":"hello"}"""));
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            eventStore,
            auditStore,
            modelClient,
            new[] { CreateTool("utility.echo") },
            new ResultToolExecutor(success: true));

        AgentRunResult result = await orchestrator.RunAsync(
            CreateAgent(),
            CreateRequest(runId, "run echo"));

        IReadOnlyList<OrchestrationEvent> events = await eventStore.QueryAsync(
            new OrchestrationEventQuery(ThreadId: result.Thread.ThreadId, Take: 100));
        ToolExecutionRecord audit = Assert.Single(await auditStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: result.Thread.ThreadId)));
        ToolResult toolResult = Assert.Single(result.ToolResults);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);
        OrchestrationEvent completedEvent = Assert.Single(events, item =>
            item.EventType == OrchestrationEventType.ToolCompleted);

        Assert.True(result.IsCompleted);
        Assert.Contains(events, item =>
            item.EventType == OrchestrationEventType.ToolPlanned &&
            item.Metadata?[OrchestrationEventMetadataKeys.CallId] == "call-normal");
        Assert.Contains(events, item => item.EventType == OrchestrationEventType.ToolStarted);
        Assert.Contains(events, item => item.EventType == OrchestrationEventType.ToolCompleted);
        Assert.All(events, item =>
            Assert.Equal(runId, item.Metadata?[OrchestrationEventMetadataKeys.RunId]));
        Assert.Equal(runId, audit.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(runId, toolResult.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(runId, checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal("call-normal", audit.CallId);
        Assert.Equal("completed", audit.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal("completed", checkpoint.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal(
            ToolExecutionLifecycleState.Terminal.ToString(),
            completedEvent.Metadata?[ToolExecutionMetadataKeys.Lifecycle]);
        Assert.Equal(
            ToolEffectKnowledge.OutcomeObserved.ToString(),
            completedEvent.Metadata?[ToolExecutionMetadataKeys.EffectKnowledge]);
        Assert.Equal(2, modelClient.Requests.Count);

        IReadOnlyList<MultimodalMessage> messages = await conversationStore.GetMessagesAsync(
            result.Thread.ThreadId,
            20);
        Assert.Contains(messages, message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task RunAsync_CapabilityDenied_CorrelatesPolicyDecisionAndAudit()
    {
        const string runId = "run-observability-denied";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        QueueModelClient modelClient = CreateToolThenAnswerModel(
            new ToolCall("call-denied", "documents.read", "{}"));
        AgentProfile agent = CreateAgent();
        ResultToolExecutor executor = new(success: true);
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            eventStore,
            auditStore,
            modelClient,
            new[]
            {
                CreateTool(
                    "documents.read",
                    capabilityId: "documents",
                    requiredPermission: CapabilityPermission.Read)
            },
            executor);

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            CreateRequest(runId, "read document"));

        ToolExecutionRecord audit = Assert.Single(await auditStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: result.Thread.ThreadId)));
        ToolResult deniedResult = Assert.Single(result.ToolResults);

        Assert.False(deniedResult.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, deniedResult.FailureKind);
        Assert.Equal(runId, audit.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(
            ToolPolicyDecisionCodes.CapabilityGrantMissing,
            audit.Metadata?[OrchestrationEventMetadataKeys.PolicyDecision]);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            audit.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal("denied", audit.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.DoesNotContain(
            modelClient.Requests[0].AvailableTools,
            tool => tool.ToolId == "documents.read");
        Assert.Equal(0, executor.CallCount);
    }

    [Fact]
    public async Task RunAsync_ApprovalPause_CorrelatesRunApprovalAndCheckpoint()
    {
        const string runId = "run-observability-approval";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval required."),
                new[] { new ToolCall("call-approval", "system.change", "{}") })
        });
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            eventStore,
            auditStore,
            modelClient,
            new[] { CreateTool("system.change", ToolRiskLevel.High) },
            new ResultToolExecutor(success: true));

        AgentRunResult result = await orchestrator.RunAsync(
            CreateAgent(),
            CreateRequest(runId, "change system"));

        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(result.PendingApproval);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);
        IReadOnlyList<OrchestrationEvent> checkpointEvents = await eventStore.QueryAsync(
            new OrchestrationEventQuery(
                ThreadId: result.Thread.ThreadId,
                EventType: OrchestrationEventType.CheckpointSaved));

        Assert.Equal(ConversationThreadStatus.WaitingForApproval, result.Thread.Status);
        Assert.Equal(runId, approval.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(runId, checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal("approval", checkpoint.Metadata?[OrchestrationEventMetadataKeys.WaitingReason]);
        Assert.Equal("waiting", checkpoint.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal(checkpoint.CheckpointId, approval.Metadata?[OrchestrationEventMetadataKeys.CheckpointId]);
        Assert.Equal(approval.ApprovalId, checkpoint.ApprovalId);
        Assert.Contains(checkpointEvents, item =>
            item.Metadata?[OrchestrationEventMetadataKeys.RunId] == runId &&
            item.Metadata?[OrchestrationEventMetadataKeys.CheckpointId] == checkpoint.CheckpointId);
    }

    [Fact]
    public async Task RunAsync_ToolFailure_CorrelatesFailureReasonAcrossEventAuditAndResult()
    {
        const string runId = "run-observability-failure";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        QueueModelClient modelClient = CreateToolThenAnswerModel(
            new ToolCall("call-failed", "utility.fail", "{}"));
        DefaultAgentOrchestrator orchestrator = CreateOrchestrator(
            conversationStore,
            threadStore,
            eventStore,
            auditStore,
            modelClient,
            new[] { CreateTool("utility.fail") },
            new ResultToolExecutor(success: false));

        AgentRunResult result = await orchestrator.RunAsync(
            CreateAgent(),
            CreateRequest(runId, "run failing tool"));

        ToolResult failedResult = Assert.Single(result.ToolResults);
        ToolExecutionRecord audit = Assert.Single(await auditStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: result.Thread.ThreadId)));
        OrchestrationEvent failedEvent = Assert.Single(await eventStore.QueryAsync(
            new OrchestrationEventQuery(
                ThreadId: result.Thread.ThreadId,
                EventType: OrchestrationEventType.ToolFailed)));

        Assert.False(failedResult.Success);
        Assert.Equal("simulated failure", failedResult.Error);
        Assert.Equal(runId, failedResult.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(runId, audit.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(runId, failedEvent.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal("failed", audit.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal("failed", failedEvent.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal(ToolExecutionResultCodes.Exception, audit.Code);
        Assert.Equal(
            AgentKernelErrorCategory.Internal.ToString(),
            audit.Metadata?[AgentKernelErrorMetadataKeys.ErrorCategory]);
    }

    private static DefaultAgentOrchestrator CreateOrchestrator(
        InMemoryConversationStore conversationStore,
        InMemoryThreadStateStore threadStore,
        InMemoryOrchestrationEventStore eventStore,
        InMemoryToolExecutionAuditStore auditStore,
        IModelClient modelClient,
        IReadOnlyList<ToolDefinition> tools,
        IToolExecutor executor)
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
            NullLogger<DefaultAgentWorkflowRuntime>.Instance,
            toolExecutionRecorder: auditStore,
            orchestrationEventRecorder: eventStore);

        return new DefaultAgentOrchestrator(
            runtime,
            NullLogger<DefaultAgentOrchestrator>.Instance);
    }

    private static QueueModelClient CreateToolThenAnswerModel(ToolCall toolCall)
    {
        return new QueueModelClient(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Using a tool."),
                new[] { toolCall }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Done."),
                Array.Empty<ToolCall>())
        });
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
            "observability-agent",
            "Observability Agent",
            "Test runtime observability.",
            new AgentExecutionPolicy());
    }

    private static ToolDefinition CreateTool(
        string toolId,
        ToolRiskLevel riskLevel = ToolRiskLevel.Low,
        string? capabilityId = null,
        CapabilityPermission requiredPermission = CapabilityPermission.None)
    {
        return new ToolDefinition(
            toolId,
            toolId,
            "Observability test tool.",
            riskLevel,
            CapabilityId: capabilityId,
            RequiredPermission: requiredPermission);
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

    private sealed class ResultToolExecutor : IToolExecutor
    {
        private readonly bool _success;

        public ResultToolExecutor(bool success)
        {
            _success = success;
        }

        public int CallCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_success
                ? new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok")
                : new ToolResult(
                    toolCall.CallId,
                    toolCall.ToolId,
                    false,
                    string.Empty,
                    "simulated failure",
                    FailureKind: ToolExecutionFailureKind.Exception,
                    Code: ToolExecutionResultCodes.Exception));
        }
    }
}
