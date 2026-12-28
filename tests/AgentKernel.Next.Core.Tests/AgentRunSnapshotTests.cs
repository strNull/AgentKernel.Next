using System.Text;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunSnapshotTests
{
    [Fact]
    public async Task GetSnapshotAsync_AggregatesThreadCheckpointEventsAuditAndArtifacts()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-snapshot", "Snapshot", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        InMemoryAgentArtifactStore artifactStore = new();
        InMemoryModelInvocationAuditStore modelInvocationStore = new();
        InMemoryAgentRunControlStore runControlStore = new();

        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-snapshot", agent);
        ConversationThread thread = await threadStateStore.GetOrCreateAsync(session, "thread-snapshot");
        await conversationStore.AppendMessageAsync(
            thread.ThreadId,
            MultimodalMessageFactory.Text(MessageRole.User, "hello"));
        WorkflowCheckpoint checkpoint = new(
            "checkpoint-snapshot",
            thread.ThreadId,
            session.SessionId,
            agent.AgentId,
            1,
            WorkflowCheckpointKind.ToolExecuted,
            DateTimeOffset.UtcNow);
        await threadStateStore.SaveCheckpointAsync(checkpoint);
        AgentKernelError eventError = new(
            AgentKernelErrorCodes.Internal,
            AgentKernelErrorCategory.Internal,
            "event failed",
            Source: "snapshot-event");
        Dictionary<string, string> eventMetadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId
        };
        foreach (KeyValuePair<string, string> pair in eventError.ToMetadata())
        {
            eventMetadata[pair.Key] = pair.Value;
        }

        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.ToolFailed,
            session.SessionId,
            "event failed",
            DateTimeOffset.UtcNow,
            eventMetadata));
        AgentKernelError toolError = new(
            ToolExecutionResultCodes.Timeout,
            AgentKernelErrorCategory.Timeout,
            "tool timeout",
            IsRetryable: true,
            Source: "tool.snapshot");
        await auditStore.RecordAsync(new ToolExecutionRecord(
            "record-snapshot",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            null,
            "tool.snapshot",
            "call-snapshot",
            "{}",
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            false,
            "",
            "tool timeout",
            toolError.ToMetadata(),
            FailureKind: ToolExecutionFailureKind.Timeout,
            Code: ToolExecutionResultCodes.Timeout));
        DateTimeOffset modelInvocationAtUtc = DateTimeOffset.UtcNow;
        AgentKernelError modelError = new(
            AgentKernelErrorCodes.ProviderUnavailable,
            AgentKernelErrorCategory.Provider,
            "model unavailable",
            IsRetryable: true,
            Source: "snapshot-provider",
            StatusCode: 503);
        await modelInvocationStore.RecordAsync(new ModelInvocationRecord(
            "model-record-snapshot",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            "snapshot-provider",
            "snapshot-model",
            ModelInvocationKind.Completion,
            1,
            1,
            modelInvocationAtUtc,
            modelInvocationAtUtc.AddMilliseconds(10),
            false,
            true,
            503,
            typeof(ModelProviderException).FullName,
            "model unavailable",
            MessageCount: 1,
            Metadata: modelError.ToMetadata()));
        await artifactStore.SaveAsync(
            new AgentArtifactWriteRequest(
                "log",
                SessionId: session.SessionId,
                ThreadId: thread.ThreadId,
                AgentId: agent.AgentId),
            new MemoryStream(Encoding.UTF8.GetBytes("artifact")));
        await runControlStore.SignalAsync(new AgentRunControlSignal(
            "signal-snapshot",
            thread.ThreadId,
            AgentRunControlSignalKind.Suspend,
            DateTimeOffset.UtcNow,
            session.SessionId,
            agent.AgentId));

        DefaultAgentRunSnapshotReader reader = new(
            threadStateStore,
            conversationStore,
            eventStore,
            auditStore,
            artifactStore,
            modelInvocationStore,
            runControlStore);

        AgentRunSnapshot snapshot = await reader.GetSnapshotAsync(new AgentRunSnapshotRequest(thread.ThreadId));

        Assert.Equal(thread.ThreadId, snapshot.Thread?.ThreadId);
        Assert.Equal(checkpoint.CheckpointId, snapshot.LatestCheckpoint?.CheckpointId);
        Assert.Equal("signal-snapshot", snapshot.PendingControlSignal?.SignalId);
        Assert.Single(snapshot.RecentMessages);
        Assert.Single(snapshot.RecentEvents);
        Assert.Single(snapshot.RecentToolExecutions);
        Assert.Single(snapshot.RecentArtifacts);
        ModelInvocationRecord modelInvocation = Assert.Single(snapshot.RecentModelInvocations);
        Assert.Equal("model-record-snapshot", modelInvocation.RecordId);
        Assert.Equal("snapshot-provider", modelInvocation.ProviderName);
        Assert.Equal(3, snapshot.RecentErrors.Count);
        Assert.Contains(snapshot.RecentErrors, error =>
            error.SourceType == "orchestration-event" &&
            error.Error.Code == AgentKernelErrorCodes.Internal);
        Assert.Contains(snapshot.RecentErrors, error =>
            error.SourceType == "tool-execution" &&
            error.SourceId == "record-snapshot" &&
            error.Error.Category == AgentKernelErrorCategory.Timeout);
        Assert.Contains(snapshot.RecentErrors, error =>
            error.SourceType == "model-invocation" &&
            error.SourceId == "model-record-snapshot" &&
            error.Error.Code == AgentKernelErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task AgentKernel_GetSnapshotAsync_UsesConfiguredStores()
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
            .WithModelClient(new SnapshotModelClient())
            .WithToolExecutor(new SnapshotToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-kernel-snapshot", "Kernel Snapshot", "Test agent."),
            new AgentRunRequest(
                "session-kernel-snapshot",
                MultimodalMessageFactory.Text(MessageRole.User, "snapshot"),
                "thread-kernel-snapshot"));

        AgentRunSnapshot snapshot = await kernel.GetSnapshotAsync(
            new AgentRunSnapshotRequest(result.Thread.ThreadId));

        Assert.Equal(result.Thread.ThreadId, snapshot.Thread?.ThreadId);
        Assert.Equal(WorkflowCheckpointKind.Completed, snapshot.LatestCheckpoint?.Kind);
        Assert.NotEmpty(snapshot.RecentMessages);
        Assert.Contains(snapshot.RecentEvents, @event => @event.EventType == OrchestrationEventType.Completed);
        ModelInvocationRecord modelInvocation = Assert.Single(snapshot.RecentModelInvocations);
        Assert.Equal("SnapshotModelClient", modelInvocation.ModelName);
        Assert.True(modelInvocation.Success);
    }

    [Fact]
    public async Task AgentKernel_QueryErrorsAsync_ReturnsStandardErrorsFromConfiguredStores()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-kernel-errors", "Kernel Errors", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        InMemoryToolExecutionAuditStore toolAuditStore = new();
        InMemoryModelInvocationAuditStore modelInvocationStore = new();

        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-kernel-errors", agent);
        ConversationThread thread = await threadStateStore.GetOrCreateAsync(session, "thread-kernel-errors");
        await eventStore.RecordAsync(new OrchestrationEvent(
            OrchestrationEventType.JobFailed,
            session.SessionId,
            "job failed",
            DateTimeOffset.UtcNow,
            new Dictionary<string, string>(AgentKernelErrorFactory
                .FromException(new InvalidOperationException("job failed"), "job.runner")
                .ToMetadata())
            {
                [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
                [OrchestrationEventMetadataKeys.AgentId] = agent.AgentId,
                [AgentRunJobMetadataKeys.JobId] = "job-kernel-errors"
            }));
        await toolAuditStore.RecordAsync(new ToolExecutionRecord(
            "tool-error-record",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            null,
            "tool.errors",
            "call-errors",
            "{}",
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            false,
            "",
            "tool denied",
            AgentKernelErrorFactory.FromToolResult(new ToolResult(
                "call-errors",
                "tool.errors",
                false,
                "",
                "tool denied",
                FailureKind: ToolExecutionFailureKind.PermissionDenied,
                Code: ToolExecutionResultCodes.PermissionDenied)).ToMetadata(),
            FailureKind: ToolExecutionFailureKind.PermissionDenied,
            Code: ToolExecutionResultCodes.PermissionDenied));
        await modelInvocationStore.RecordAsync(new ModelInvocationRecord(
            "model-error-record",
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            "provider-errors",
            "model-errors",
            ModelInvocationKind.Completion,
            1,
            1,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMilliseconds(1),
            false,
            false,
            503,
            typeof(ModelProviderException).FullName,
            "model unavailable",
            Metadata: AgentKernelErrorFactory
                .FromException(new ModelProviderException("provider-errors", "model unavailable", 503))
                .ToMetadata()));

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(conversationStore)
            .WithThreadStateStore(threadStateStore)
            .WithOrchestrationEventStore(eventStore)
            .WithToolExecutionAuditStore(toolAuditStore)
            .WithModelInvocationAuditStore(modelInvocationStore)
            .WithModelClient(new SnapshotModelClient())
            .WithToolExecutor(new SnapshotToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        IReadOnlyList<AgentKernelErrorOccurrence> allErrors = await kernel.QueryErrorsAsync(
            new AgentKernelErrorQuery(ThreadId: thread.ThreadId));
        IReadOnlyList<AgentKernelErrorOccurrence> providerErrors = await kernel.QueryErrorsAsync(
            new AgentKernelErrorQuery(
                ThreadId: thread.ThreadId,
                Category: AgentKernelErrorCategory.Provider));

        Assert.Equal(3, allErrors.Count);
        Assert.Contains(allErrors, error =>
            error.SourceType == "orchestration-event" &&
            error.SourceId == "job-kernel-errors");
        Assert.Contains(allErrors, error =>
            error.SourceType == "tool-execution" &&
            error.Error.Category == AgentKernelErrorCategory.PermissionDenied);
        AgentKernelErrorOccurrence providerError = Assert.Single(providerErrors);
        Assert.Equal("model-invocation", providerError.SourceType);
        Assert.Equal(AgentKernelErrorCodes.ProviderUnavailable, providerError.Error.Code);
    }

    [Fact]
    public async Task AgentKernel_RunAsync_RecordsStandardErrorWhenIterationLimitIsReached()
    {
        InMemoryOrchestrationEventStore eventStore = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithOrchestrationEventStore(eventStore)
            .WithToolCatalog(new StaticToolCatalog(new[]
            {
                new ToolDefinition("tool.loop", "Loop Tool", "Keeps the loop alive.", ToolRiskLevel.Low)
            }))
            .WithModelClient(new LoopingToolModelClient())
            .WithToolExecutor(new SuccessfulToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-iteration-limit",
            "Iteration Limit",
            "Test agent.",
            new AgentExecutionPolicy(MaxToolIterations: 1));

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-iteration-limit",
                MultimodalMessageFactory.Text(MessageRole.User, "loop"),
                "thread-iteration-limit"));
        IReadOnlyList<AgentKernelErrorOccurrence> errors = await kernel.QueryErrorsAsync(
            new AgentKernelErrorQuery(ThreadId: result.Thread.ThreadId));

        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Failed, result.Thread.Status);
        AgentKernelErrorOccurrence error = Assert.Single(errors);
        Assert.Equal("orchestration-event", error.SourceType);
        Assert.Equal(AgentKernelErrorCodes.IterationLimit, error.Error.Code);
        Assert.Equal(AgentKernelErrorCategory.Policy, error.Error.Category);
        Assert.Equal("1", error.Error.Metadata?[AgentExecutionPolicyMetadataKeys.MaxToolIterations]);
    }

    private sealed class SnapshotModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "snapshot complete"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class SnapshotToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class LoopingToolModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "calling tool"),
                new[]
                {
                    new ToolCall("call-loop", "tool.loop", "{}")
                }));
        }
    }

    private sealed class SuccessfulToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "ok"));
        }
    }
}
