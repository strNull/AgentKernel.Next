using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class SystemIntegrationTests
{
    [Fact]
    public async Task BuilderRunApprovalResume_CompletesEndToEnd()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval is required before running the operation."),
                new[]
                {
                    new ToolCall("call-integration-1", "integration.risky", "{\"value\":\"42\"}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "The approved operation completed."),
                Array.Empty<ToolCall>())
        });
        CapturingToolExecutor executor = new();
        CapabilityPackDefinition pack = CreateIntegrationPack();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .AddCapabilityPack(pack, executor)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-integration",
            "Integration Agent",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("integration.capability", CapabilityPermission.Execute)
            });

        AgentRunResult first = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-integration",
                MultimodalMessageFactory.Text(MessageRole.User, "run the risky operation"),
                "thread-integration"));

        Assert.False(first.IsCompleted);
        Assert.Equal(ConversationThreadStatus.WaitingForApproval, first.Thread.Status);
        Assert.NotNull(first.PendingApproval);
        Assert.Equal(WorkflowCheckpointKind.AwaitingApproval, first.Checkpoint?.Kind);
        Assert.Equal(0, executor.CallCount);

        AgentRunResult resumed = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                first.Session.SessionId,
                first.Thread.ThreadId,
                first.PendingApproval!.ApprovalId,
                ApprovalDecisionKind.Approved,
                Comment: "approved by test",
                UserMessage: MultimodalMessageFactory.Text(MessageRole.User, "approved")));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Completed, resumed.Thread.Status);
        Assert.Equal("The approved operation completed.", resumed.AssistantMessage?.GetPrimaryText());
        ToolResult toolResult = Assert.Single(resumed.ToolResults);
        Assert.True(toolResult.Success);
        Assert.Equal("integration.risky", toolResult.ToolId);
        Assert.Equal(1, executor.CallCount);
        Assert.Equal("call-integration-1", executor.LastToolCall?.CallId);
        Assert.Equal(WorkflowCheckpointKind.AwaitingApproval, executor.LastContext?.Checkpoint?.Kind);

        ApprovalResolution? resolution = await kernel.GetApprovalResolutionAsync(first.PendingApproval.ApprovalId);
        Assert.NotNull(resolution);
        Assert.Equal(ApprovalDecisionKind.Approved, resolution.Decision);
        Assert.Equal(ApprovalResolutionCodes.Approved, resolution.Code);

        WorkflowCheckpoint? latestCheckpoint = await kernel.GetLatestCheckpointAsync(resumed.Thread.ThreadId);
        Assert.Equal(WorkflowCheckpointKind.Completed, latestCheckpoint?.Kind);

        IReadOnlyList<ToolExecutionRecord> audits = await kernel.QueryToolExecutionsAsync(
            new ToolExecutionAuditQuery(
                ThreadId: resumed.Thread.ThreadId,
                ToolId: "integration.risky",
                Success: true));
        ToolExecutionRecord audit = Assert.Single(audits);
        Assert.Equal("call-integration-1", audit.CallId);
        Assert.Equal(ToolExecutionResultCodes.Succeeded, audit.Code);

        IReadOnlyList<OrchestrationEvent> events = await kernel.QueryOrchestrationEventsAsync(
            new OrchestrationEventQuery(
                ThreadId: resumed.Thread.ThreadId,
                Take: 50));
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.Started);
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.ToolConfirmationRequired);
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.ToolCompleted);
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.Completed);

        IReadOnlyList<MultimodalMessage> messages = await kernel.GetThreadMessagesAsync(
            resumed.Thread.ThreadId,
            take: 20);
        Assert.Contains(messages, message => message.Role == MessageRole.User && message.GetPrimaryText() == "run the risky operation");
        Assert.Contains(messages, message => message.Role == MessageRole.User && message.GetPrimaryText() == "approved");
        Assert.Contains(messages, message => message.Role == MessageRole.Tool);
        Assert.Contains(messages, message => message.Role == MessageRole.Assistant && message.GetPrimaryText() == "The approved operation completed.");

        AgentRunSnapshot snapshot = await kernel.GetSnapshotAsync(
            new AgentRunSnapshotRequest(resumed.Thread.ThreadId));
        Assert.NotNull(snapshot.Thread);
        Assert.Equal(ConversationThreadStatus.Completed, snapshot.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Completed, snapshot.LatestCheckpoint?.Kind);
        Assert.Contains(snapshot.RecentToolExecutions, record => record.ToolId == "integration.risky");
    }

    private static CapabilityPackDefinition CreateIntegrationPack()
    {
        return new CapabilityPackDefinition(
            "integration",
            "Integration Pack",
            "End-to-end integration test pack.",
            new[]
            {
                new CapabilityDefinition(
                    "integration.capability",
                    "Integration Capability",
                    "Test capability.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "integration.risky",
                    "Risky Integration Tool",
                    "A high-risk test tool that requires approval.",
                    ToolRiskLevel.High,
                    RequiresConfirmation: true,
                    ParametersJsonSchema: """
                    {
                      "type": "object",
                      "required": [ "value" ],
                      "additionalProperties": false,
                      "properties": {
                        "value": { "type": "string" }
                      }
                    }
                    """,
                    CapabilityId: "integration.capability",
                    RequiredPermission: CapabilityPermission.Execute)
            });
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class CapturingToolExecutor : IToolExecutor
    {
        public int CallCount { get; private set; }

        public ToolCall? LastToolCall { get; private set; }

        public ToolExecutionContext? LastContext { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastToolCall = toolCall;
            LastContext = context;
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "integration tool output"));
        }
    }
}
