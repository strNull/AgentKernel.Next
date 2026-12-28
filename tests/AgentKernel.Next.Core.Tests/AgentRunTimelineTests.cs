using System.Text;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunTimelineTests
{
    [Fact]
    public async Task GetTimelineAsync_AggregatesItemsInTimeOrder()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-timeline", "Timeline", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        InMemoryModelInvocationAuditStore modelInvocationStore = new();
        InMemoryAgentArtifactStore artifactStore = new();
        InMemoryAgentRunControlStore runControlStore = new();

        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-timeline", agent);
        ConversationThread thread = await threadStateStore.GetOrCreateAsync(session, "thread-timeline");
        await conversationStore.AppendMessageAsync(
            thread.ThreadId,
            MultimodalMessageFactory.Text(MessageRole.User, "timeline"));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.ModelRequested,
            session.SessionId,
            "model requested",
            DateTimeOffset.UtcNow,
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId }));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.ToolStarted,
            session.SessionId,
            "tool started",
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
                [OrchestrationEventMetadataKeys.ToolId] = "tool.timeline"
            }));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.JobQueued,
            session.SessionId,
            "job queued",
            DateTimeOffset.UtcNow.AddMilliseconds(2),
            new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
                [AgentRunJobMetadataKeys.JobId] = "job-timeline",
                [AgentRunJobMetadataKeys.JobStatus] = AgentRunJobStatus.Queued.ToString()
            }));
        await auditStore.RecordAsync(new ToolExecutionRecord(
            "record-timeline",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            null,
            "tool.timeline",
            "call-timeline",
            "{}",
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            true,
            "ok"));
        AgentKernelError toolError = new(
            ToolExecutionResultCodes.Timeout,
            AgentKernelErrorCategory.Timeout,
            "tool timeout",
            IsRetryable: true,
            Source: "tool.timeline");
        await auditStore.RecordAsync(new ToolExecutionRecord(
            "record-error-timeline",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            null,
            "tool.timeline",
            "call-error-timeline",
            "{}",
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            false,
            "",
            "tool timeout",
            toolError.ToMetadata(),
            FailureKind: ToolExecutionFailureKind.Timeout,
            Code: ToolExecutionResultCodes.Timeout));
        DateTimeOffset modelInvocationAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(1);
        await modelInvocationStore.RecordAsync(new ModelInvocationRecord(
            "model-record-timeline",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            "test-provider",
            "test-model",
            ModelInvocationKind.Completion,
            1,
            1,
            modelInvocationAtUtc,
            modelInvocationAtUtc.AddMilliseconds(2),
            true,
            false,
            StopReason: "stop",
            MessageCount: 2,
            ToolCount: 1));
        AgentKernelError modelError = new(
            AgentKernelErrorCodes.ProviderUnavailable,
            AgentKernelErrorCategory.Provider,
            "model unavailable",
            IsRetryable: true,
            Source: "test-provider",
            StatusCode: 503);
        await modelInvocationStore.RecordAsync(new ModelInvocationRecord(
            "model-error-record-timeline",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            "test-provider",
            "test-model",
            ModelInvocationKind.Completion,
            1,
            2,
            modelInvocationAtUtc,
            modelInvocationAtUtc.AddMilliseconds(3),
            false,
            true,
            503,
            typeof(ModelProviderException).FullName,
            "model unavailable",
            MessageCount: 2,
            ToolCount: 1,
            Metadata: modelError.ToMetadata()));
        WorkflowCheckpoint checkpoint = new(
            "checkpoint-timeline",
            thread.ThreadId,
            session.SessionId,
            agent.AgentId,
            1,
            WorkflowCheckpointKind.ToolExecuted,
            DateTimeOffset.UtcNow.AddMilliseconds(2));
        await threadStateStore.SaveCheckpointAsync(checkpoint);
        await artifactStore.SaveAsync(
            new AgentArtifactWriteRequest(
                "log",
                DisplayName: "trace.log",
                SessionId: session.SessionId,
                ThreadId: thread.ThreadId,
                AgentId: agent.AgentId,
                SourceToolId: "tool.timeline",
                SourceCallId: "call-timeline"),
            new MemoryStream(Encoding.UTF8.GetBytes("trace")));
        await runControlStore.SignalAsync(new AgentRunControlSignal(
            "signal-timeline",
            thread.ThreadId,
            AgentRunControlSignalKind.Suspend,
            DateTimeOffset.UtcNow.AddMilliseconds(3),
            session.SessionId,
            agent.AgentId,
            "pause"));

        DefaultAgentRunTimelineReader reader = new(
            threadStateStore,
            conversationStore,
            eventStore,
            auditStore,
            modelInvocationStore,
            artifactStore,
            runControlStore);

        AgentRunTimeline timeline = await reader.GetTimelineAsync(new AgentRunTimelineRequest(thread.ThreadId));

        Assert.Equal(thread.ThreadId, timeline.ThreadId);
        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.Message);
        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.ModelEvent);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ToolEvent &&
            item.SourceType == "tool-event" &&
            item.SourceId == "tool.timeline");
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.JobEvent &&
            item.SourceType == "job-event" &&
            item.SourceId == "job-timeline");
        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.ToolExecution);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ToolExecution &&
            item.SourceId == "record-error-timeline" &&
            item.Metadata?[AgentKernelErrorMetadataKeys.HasKernelError] == bool.TrueString &&
            item.Metadata.TryReadKernelError(out AgentKernelError? error) &&
            error?.Category == AgentKernelErrorCategory.Timeout);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ModelEvent &&
            item.SourceType == "model-invocation" &&
            item.Metadata?[ModelInvocationMetadataKeys.ProviderName] == "test-provider");
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ModelEvent &&
            item.SourceId == "model-error-record-timeline" &&
            item.Metadata?[AgentKernelErrorMetadataKeys.HasKernelError] == bool.TrueString &&
            item.Metadata.TryReadKernelError(out AgentKernelError? error) &&
            error?.Code == AgentKernelErrorCodes.ProviderUnavailable);
        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.Checkpoint);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ControlSignal &&
            item.SourceId == "signal-timeline" &&
            item.Metadata?[AgentRunControlMetadataKeys.ControlSignalId] == "signal-timeline" &&
            item.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind] == AgentRunControlSignalKind.Suspend.ToString());
        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.Artifact);
        Assert.True(timeline.Items.SequenceEqual(timeline.Items.OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.ItemId, StringComparer.Ordinal)));
    }

    [Fact]
    public async Task AgentKernel_GetTimelineAsync_UsesConfiguredStores()
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryModelInvocationAuditStore modelInvocationStore = new();

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(conversationStore)
            .WithThreadStateStore(threadStateStore)
            .WithOrchestrationEventStore(eventStore)
            .WithModelInvocationAuditStore(modelInvocationStore)
            .WithModelClient(new TimelineModelClient())
            .WithToolExecutor(new TimelineToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-kernel-timeline", "Kernel Timeline", "Test agent."),
            new AgentRunRequest(
                "session-kernel-timeline",
                MultimodalMessageFactory.Text(MessageRole.User, "timeline"),
                "thread-kernel-timeline"));

        AgentRunTimeline timeline = await kernel.GetTimelineAsync(
            new AgentRunTimelineRequest(result.Thread.ThreadId));

        Assert.Contains(timeline.Items, item => item.Kind == AgentRunTimelineItemKind.Message);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.RunEvent &&
            item.Title == OrchestrationEventType.Completed.ToString());
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.Checkpoint &&
            item.Title == "Completed checkpoint");
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.ModelEvent &&
            item.SourceType == "model-invocation" &&
            item.Metadata?[ModelInvocationMetadataKeys.ModelName] == "TimelineModelClient");
    }

    [Fact]
    public async Task GetTimelineAsync_ReturnsCursorForIncrementalPages()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-cursor", "Cursor", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();

        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-cursor", agent);
        ConversationThread thread = await threadStateStore.GetOrCreateAsync(session, "thread-cursor");
        DateTimeOffset baseTime = DateTimeOffset.UtcNow;
        await conversationStore.AppendMessageAsync(
            thread.ThreadId,
            MultimodalMessageFactory.Text(MessageRole.User, "first"));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.Started,
            session.SessionId,
            "started",
            baseTime.AddMilliseconds(1),
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId }));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.ModelRequested,
            session.SessionId,
            "model requested",
            baseTime.AddMilliseconds(2),
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId }));
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.Completed,
            session.SessionId,
            "completed",
            baseTime.AddMilliseconds(3),
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId }));
        DefaultAgentRunTimelineReader reader = new(
            threadStateStore,
            conversationStore,
            eventStore);

        AgentRunTimeline firstPage = await reader.GetTimelineAsync(
            new AgentRunTimelineRequest(thread.ThreadId, Take: 2));
        AgentRunTimeline secondPage = await reader.GetTimelineAsync(
            new AgentRunTimelineRequest(
                thread.ThreadId,
                Take: 10,
                AfterUtc: firstPage.NextAfterUtc,
                AfterItemId: firstPage.NextAfterItemId));

        Assert.Equal(2, firstPage.Items.Count);
        Assert.True(firstPage.HasMore);
        Assert.NotNull(firstPage.NextAfterUtc);
        Assert.NotNull(firstPage.NextAfterItemId);
        Assert.NotEmpty(secondPage.Items);
        Assert.DoesNotContain(secondPage.Items, item => firstPage.Items.Any(first => first.ItemId == item.ItemId));
        Assert.False(secondPage.HasMore);
        Assert.True(secondPage.Items.All(item =>
            item.OccurredAtUtc > firstPage.NextAfterUtc ||
            (item.OccurredAtUtc == firstPage.NextAfterUtc &&
             string.Compare(item.ItemId, firstPage.NextAfterItemId, StringComparison.Ordinal) > 0)));
    }

    private sealed class TimelineModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "timeline complete"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class TimelineToolExecutor : IToolExecutor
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
