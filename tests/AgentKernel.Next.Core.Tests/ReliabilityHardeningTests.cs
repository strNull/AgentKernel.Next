using System.Runtime.CompilerServices;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ReliabilityHardeningTests
{
    [Fact]
    public async Task CompleteAsync_DoesNotRetryExternalCancellationDuringCall()
    {
        DelayedModelClient modelClient = new();
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 3);
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.CompleteAsync(modelClient, CreateRequest(), cts.Token));

        Assert.Equal(1, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteAsync_RetriesAttemptTimeoutAndThrowsTimeoutWhenExhausted()
    {
        TimeoutThenSuccessModelClient retryClient = new();
        DefaultModelInvocationExecutor retryExecutor = CreateExecutor(
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromMilliseconds(20));

        ModelCompletionResponse response = await retryExecutor.CompleteAsync(retryClient, CreateRequest());

        Assert.Equal(2, retryClient.Calls);
        Assert.Equal("after timeout", response.AssistantMessage?.GetPrimaryText());

        DelayedModelClient exhaustedClient = new();
        DefaultModelInvocationExecutor exhaustedExecutor = CreateExecutor(
            maxAttempts: 1,
            attemptTimeout: TimeSpan.FromMilliseconds(20));

        TimeoutException exception = await Assert.ThrowsAsync<TimeoutException>(
            () => exhaustedExecutor.CompleteAsync(exhaustedClient, CreateRequest()));
        Assert.IsType<TaskCanceledException>(exception.InnerException);
        Assert.Equal(1, exhaustedClient.Calls);
    }

    [Fact]
    public async Task CompleteAsync_TreatsProviderTaskCanceledAsTimeoutWhenExternalTokenIsNotCancelled()
    {
        SequenceModelClient modelClient = new(new object[]
        {
            new TaskCanceledException("provider timed out"),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "retried timeout"),
                Array.Empty<ToolCall>())
        });
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2);

        ModelCompletionResponse response = await executor.CompleteAsync(modelClient, CreateRequest());

        Assert.Equal(2, modelClient.Calls);
        Assert.Equal("retried timeout", response.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task CompleteAsync_RecordsTimeoutMetadataInsteadOfCancellationMetadata()
    {
        InMemoryModelInvocationAuditStore auditStore = new();
        SequenceModelClient modelClient = new(new object[] { new TaskCanceledException("provider timed out") });
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 1, recorder: auditStore);

        await Assert.ThrowsAsync<TimeoutException>(() => executor.CompleteAsync(modelClient, CreateRequest()));

        ModelInvocationRecord record = Assert.Single(await auditStore.QueryAsync(
            new ModelInvocationAuditQuery(ThreadId: "thread-reliability")));
        Assert.Equal(typeof(TimeoutException).FullName, record.ErrorType);
        Assert.DoesNotContain(nameof(OperationCanceledException), record.ErrorMessage ?? string.Empty);
    }

    [Fact]
    public async Task CompleteAsync_AttributesProviderUsageOnlyToSuccessfulRetryAttempt()
    {
        InMemoryModelInvocationAuditStore auditStore = new();
        ModelProviderReportedTokenUsage usage = new(
            InputTokens: 12,
            CachedInputTokens: 3,
            CacheWriteInputTokens: null,
            OutputTokens: 5,
            ReasoningTokens: 2,
            TotalTokens: 17);
        SequenceModelClient modelClient = new(new object[]
        {
            new HttpRequestException("transient failure"),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "retried"),
                Array.Empty<ToolCall>())
            {
                ProviderReportedUsage = usage
            }
        });
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2, recorder: auditStore);
        ModelInputTokenEstimate estimate = new(7, "retry-test-estimator");
        ModelCompletionRequest request = CreateRequest() with
        {
            InputSnapshot = new ModelInputSnapshot(
                "retry-provider",
                "retry-model",
                "retry-projection-v1",
                "retry-input-revision",
                Array.Empty<ModelInputComponentSnapshot>(),
                estimate),
            ActiveContext = new ModelActiveContextSnapshot(
                ModelActiveContextBasis.EstimateOnly,
                "retry-input-revision",
                7,
                100,
                estimate)
        };

        ModelCompletionResponse response = await executor.CompleteAsync(modelClient, request);

        Assert.Equal(usage, response.ProviderReportedUsage);
        Assert.False(string.IsNullOrWhiteSpace(response.InvocationId));
        Assert.Equal(2, response.InvocationAttempt);
        ModelInvocationRecord[] records = (await auditStore.QueryAsync(
                new ModelInvocationAuditQuery(ThreadId: "thread-reliability")))
            .OrderBy(record => record.Attempt)
            .ToArray();
        Assert.Equal(2, records.Length);
        Assert.False(records[0].Success);
        Assert.True(records[0].WillRetry);
        Assert.Null(records[0].ProviderReportedUsage);
        Assert.True(records[1].Success);
        Assert.False(records[1].WillRetry);
        Assert.Equal(usage, records[1].ProviderReportedUsage);
        Assert.False(string.IsNullOrWhiteSpace(records[0].InvocationId));
        Assert.Equal(records[0].InvocationId, records[1].InvocationId);
        Assert.NotEqual(records[0].RecordId, records[1].RecordId);
        Assert.All(records, record =>
        {
            Assert.Equal("retry-input-revision", record.InputSnapshot?.Revision);
            Assert.Equal(ModelActiveContextBasis.EstimateOnly, record.ActiveContext?.Basis);
            Assert.Equal(7, record.ActiveContext?.EffectiveInputTokens);
        });
    }

    [Fact]
    public async Task CompleteAsync_ExternalCancellationRecorderFailureDoesNotReplaceOriginalCancellation()
    {
        DelayedModelClient modelClient = new();
        DefaultModelInvocationExecutor executor = CreateExecutor(
            maxAttempts: 1,
            recorder: new ThrowingModelInvocationRecorder(new IOException("audit unavailable")));
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.CompleteAsync(modelClient, CreateRequest(), cts.Token));

        Assert.Equal(1, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteAsync_HangingRecorderDoesNotBlockExternalCancellation()
    {
        DelayedModelClient modelClient = new();
        DefaultModelInvocationExecutor executor = CreateExecutor(
            maxAttempts: 1,
            recorder: new HangingModelInvocationRecorder(),
            recordTimeout: TimeSpan.FromMilliseconds(20));
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.CompleteAsync(modelClient, CreateRequest(), cts.Token));

        Assert.Equal(1, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteStreamingAsync_RetriesAttemptTimeoutOnlyBeforeOutput()
    {
        InMemoryModelInvocationAuditStore auditStore = new();
        StreamingTimeoutThenSuccessModelClient retryClient = new(emitBeforeTimeout: false);
        DefaultModelInvocationExecutor retryExecutor = CreateExecutor(
            maxAttempts: 2,
            recorder: auditStore,
            attemptTimeout: TimeSpan.FromMilliseconds(20));

        List<AgentStreamEvent> events = await CollectAsync(retryExecutor.CompleteStreamingAsync(retryClient, CreateRequest()));

        Assert.Equal(2, retryClient.Calls);
        Assert.Equal("stream after timeout", Assert.Single(events).Text);
        ModelInvocationRecord[] retryRecords = (await auditStore.QueryAsync(
                new ModelInvocationAuditQuery(
                    ThreadId: "thread-reliability",
                    Kind: ModelInvocationKind.Streaming)))
            .OrderBy(record => record.Attempt)
            .ToArray();
        Assert.Equal(2, retryRecords.Length);
        Assert.False(string.IsNullOrWhiteSpace(retryRecords[0].InvocationId));
        Assert.Equal(retryRecords[0].InvocationId, retryRecords[1].InvocationId);
        Assert.All(retryRecords, record => Assert.Null(record.ProviderReportedUsage));

        StreamingTimeoutThenSuccessModelClient noRetryClient = new(emitBeforeTimeout: true);
        DefaultModelInvocationExecutor noRetryExecutor = CreateExecutor(
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<TimeoutException>(
            () => DrainAsync(noRetryExecutor.CompleteStreamingAsync(noRetryClient, CreateRequest())));
        Assert.Equal(1, noRetryClient.Calls);
    }

    [Fact]
    public async Task CompleteStreamingAsync_DoesNotRetryExternalCancellation()
    {
        StreamingTimeoutThenSuccessModelClient modelClient = new(emitBeforeTimeout: false);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2);
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest(), cts.Token)));

        Assert.Equal(1, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteStreamingAsync_ExternalCancellationRecorderFailureDoesNotReplaceOriginalCancellation()
    {
        StreamingTimeoutThenSuccessModelClient modelClient = new(emitBeforeTimeout: false);
        DefaultModelInvocationExecutor executor = CreateExecutor(
            maxAttempts: 1,
            recorder: new ThrowingModelInvocationRecorder(new IOException("audit unavailable")));
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest(), cts.Token)));

        Assert.Equal(1, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteStreamingAsync_DisposeFailureDoesNotReplacePrimaryFailure()
    {
        InvalidOperationException primary = new("primary provider failure");
        InvalidOperationException dispose = new("dispose failure");
        ManualStreamingModelClient modelClient = ManualStreamingModelClient.ThrowBeforeEvent(primary, dispose);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 1);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest())));

        Assert.Same(primary, exception);
    }

    [Fact]
    public async Task CompleteStreamingAsync_DisposeFailureDoesNotReplaceExternalCancellation()
    {
        using CancellationTokenSource cts = new();
        OperationCanceledException primary = new(cts.Token);
        InvalidOperationException dispose = new("dispose failure");
        CancellingManualStreamingModelClient modelClient = new(cts, primary, dispose);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 1);

        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest(), cts.Token)));

        Assert.Same(primary, exception);
    }

    [Fact]
    public async Task CompleteStreamingAsync_ReportsDisposeFailureWhenItIsTheOnlyFailure()
    {
        InvalidOperationException dispose = new("dispose failure");
        ManualStreamingModelClient modelClient = ManualStreamingModelClient.CompleteThenThrowOnDispose(dispose);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 1);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest())));

        Assert.Same(dispose, exception);
    }

    [Fact]
    public async Task RunStreamingAsync_ExternalCancellationDoesNotPublishRunFailed()
    {
        using CancellationTokenSource cts = new();
        CancelAfterRunStartedSink streamSink = new(cts);
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new SimpleModelClient())
            .WithToolExecutor(new NoopToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-cancel", "Stream Cancel", "Test agent."),
            new AgentRunRequest(
                "session-stream-cancel",
                MultimodalMessageFactory.Text(MessageRole.User, "cancel"),
                "thread-stream-cancel"),
            streamSink,
            cts.Token));

        Assert.DoesNotContain(streamSink.Events, @event => @event.Kind == AgentStreamEventKind.RunFailed);
    }

    [Fact]
    public async Task RunStreamingAsync_FailurePublishFailureDoesNotReplaceOriginalException()
    {
        FailingOnRunFailedSink streamSink = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new ThrowingModelClient())
            .WithToolExecutor(new NoopToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-publish-fail", "Stream Publish Fail", "Test agent."),
            new AgentRunRequest(
                "session-stream-publish-fail",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                "thread-stream-publish-fail"),
            streamSink));

        Assert.Equal("model failed", exception.Message);
    }

    [Fact]
    public async Task RunStreamingAsync_HangingErrorSinkDoesNotReplaceOriginalException()
    {
        HangingAfterRunStartedSink streamSink = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new ThrowingModelClient())
            .WithToolExecutor(new NoopToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunStreamingAsync(
            AgentProfile.CreateBasic("agent-stream-hanging-sink", "Stream Hanging Sink", "Test agent."),
            new AgentRunRequest(
                "session-stream-hanging-sink",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                "thread-stream-hanging-sink"),
            streamSink));

        Assert.Equal("model failed", exception.Message);
    }

    [Fact]
    public async Task RunAsync_UnexpectedFailureRethrowsOriginalException()
    {
        InMemoryThreadStateStore threadStateStore = new();
        DefaultAgentWorkflowRuntime runtime = CreateUnexpectedFailureRuntime(threadStateStore);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-failure-original", "Terminal Failure Original", "Test agent."),
            new AgentRunRequest(
                "session-terminal-failure-original",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                "thread-terminal-failure-original")));

        Assert.Equal("model failed", exception.Message);
    }

    [Fact]
    public async Task RunAsync_UnexpectedFailurePersistsFailedCheckpointAndThread()
    {
        const string threadId = "thread-terminal-failure-state";
        InMemoryThreadStateStore threadStateStore = new();
        DefaultAgentWorkflowRuntime runtime = CreateUnexpectedFailureRuntime(threadStateStore);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-failure-state", "Terminal Failure State", "Test agent."),
            new AgentRunRequest(
                "session-terminal-failure-state",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                threadId)));

        ConversationThread thread = Assert.IsType<ConversationThread>(await threadStateStore.GetAsync(threadId));
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(await threadStateStore.GetLatestCheckpointAsync(threadId));
        Assert.Equal(ConversationThreadStatus.Failed, thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Failed, checkpoint.Kind);
        Assert.Equal("unexpected_exception", checkpoint.Metadata?[OrchestrationEventMetadataKeys.Reason]);
        Assert.Equal("failed", checkpoint.Metadata?[OrchestrationEventMetadataKeys.ExecutionStatus]);
        Assert.Equal(typeof(InvalidOperationException).FullName, checkpoint.Metadata?[AgentKernelErrorMetadataKeys.ExceptionType]);
    }

    [Fact]
    public async Task RunAsync_UnexpectedFailureTerminalPersistenceAndReportingFailuresDoNotMaskOriginalException()
    {
        FailingTerminalCheckpointStore threadStateStore = new(new InMemoryThreadStateStore());
        DefaultAgentWorkflowRuntime runtime = CreateUnexpectedFailureRuntime(
            threadStateStore,
            new ThrowingFailureOrchestrationEventRecorder());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-failure-persistence", "Terminal Failure Persistence", "Test agent."),
            new AgentRunRequest(
                "session-terminal-failure-persistence",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                "thread-terminal-failure-persistence")));

        Assert.Equal("model failed", exception.Message);
    }

    [Fact]
    public async Task RunAsync_UnexpectedFailureDoesNotTerminalizeWhenCurrentRunCheckpointLookupIsUnavailable()
    {
        const string threadId = "thread-terminal-lookup-unavailable";
        InMemoryThreadStateStore innerStore = new();
        FailingTerminalCheckpointStore threadStateStore = new(
            innerStore,
            failSaveCheckpoint: false,
            failLatestCheckpointLookup: true);
        DefaultAgentWorkflowRuntime runtime = CreateUnexpectedFailureRuntime(threadStateStore);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-lookup-unavailable", "Terminal Lookup Unavailable", "Test agent."),
            new AgentRunRequest(
                "session-terminal-lookup-unavailable",
                MultimodalMessageFactory.Text(MessageRole.User, "fail"),
                threadId)));

        ConversationThread thread = Assert.IsType<ConversationThread>(await innerStore.GetAsync(threadId));
        Assert.Equal("model failed", exception.Message);
        Assert.Equal(0, threadStateStore.SaveCheckpointCalls);
        Assert.Equal(0, threadStateStore.UpdateStatusCalls);
        Assert.Equal(ConversationThreadStatus.Active, thread.Status);
    }

    [Fact]
    public async Task RunAsync_CurrentRunCompletedCheckpointIsNotRewrittenWhenCompletedEventFails()
    {
        const string runId = "run-terminal-completed-event";
        const string threadId = "thread-terminal-completed-event";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            new SimpleModelClient(),
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new NoopToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            orchestrationEventRecorder: new ThrowingCompletedEventRecorder());

        await Assert.ThrowsAsync<IOException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-completed-event", "Terminal Completed Event", "Test agent."),
            new AgentRunRequest(
                "session-terminal-completed-event",
                MultimodalMessageFactory.Text(MessageRole.User, "complete"),
                threadId,
                Options: new AgentRunOptions(RunId: runId))));

        ConversationThread thread = Assert.IsType<ConversationThread>(await threadStateStore.GetAsync(threadId));
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(await threadStateStore.GetLatestCheckpointAsync(threadId));
        Assert.Equal(ConversationThreadStatus.Completed, thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Completed, checkpoint.Kind);
        Assert.Equal(runId, checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId]);
    }

    [Fact]
    public async Task RunAsync_UnexpectedFailurePreservesCurrentRunCheckpointCursor()
    {
        const string runId = "run-terminal-current-cursor";
        const string threadId = "thread-terminal-current-cursor";
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        TwoToolCallModelClient modelClient = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("tool.cursor", "Cursor Tool", "Test tool.", ToolRiskLevel.Low)
            }),
            new SuccessfulToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            orchestrationEventRecorder: new ThrowingSecondToolCheckpointEventRecorder());

        await Assert.ThrowsAsync<IOException>(() => runtime.RunAsync(
            AgentProfile.CreateBasic("agent-terminal-current-cursor", "Terminal Current Cursor", "Test agent."),
            new AgentRunRequest(
                "session-terminal-current-cursor",
                MultimodalMessageFactory.Text(MessageRole.User, "use the tool twice"),
                threadId,
                Options: new AgentRunOptions(RunId: runId))));

        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(await threadStateStore.GetLatestCheckpointAsync(threadId));
        Assert.Equal(WorkflowCheckpointKind.Failed, checkpoint.Kind);
        Assert.Equal(1, checkpoint.Iteration);
        Assert.Equal(modelClient.LastAssistantMessageId, checkpoint.LastAssistantMessageId);
        Assert.Equal(runId, checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal("call-cursor-2", checkpoint.Metadata?[OrchestrationEventMetadataKeys.CompletedAction]);
        Assert.Equal("unexpected_exception", checkpoint.Metadata?[OrchestrationEventMetadataKeys.Reason]);
    }

    [Fact]
    public async Task ToolAuditRecorderFailureAfterResultDoesNotReplaceToolResult()
    {
        ToolResult success = await ExecuteToolPipelineAsync(
            new SuccessfulToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionAuditMiddleware(new ThrowingToolExecutionRecorder(new IOException("audit unavailable")))
            });

        Assert.True(success.Success);
        Assert.Equal("ok", success.Output);

        ToolResult failure = await ExecuteToolPipelineAsync(
            new FailureResultToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionAuditMiddleware(new ThrowingToolExecutionRecorder(new IOException("audit unavailable")))
            });

        Assert.False(failure.Success);
        Assert.Equal("tool failed", failure.Error);
    }

    [Fact]
    public async Task ToolAuditRecorderCancellationAfterResultDoesNotReplaceToolResult()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();

        ToolResult result = await ExecuteToolPipelineAsync(
            new SuccessfulToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionAuditMiddleware(new RespectfulCancellingToolExecutionRecorder())
            },
            cts.Token);

        Assert.True(result.Success);
        Assert.Equal("ok", result.Output);
    }

    [Fact]
    public async Task ToolCompletedEventFailureAfterResultDoesNotReplaceToolResult()
    {
        ToolResult result = await ExecuteToolPipelineAsync(
            new SuccessfulToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(new ThrowingOrchestrationEventRecorder(throwOnStarted: false))
            });

        Assert.True(result.Success);
        Assert.Equal("ok", result.Output);
    }

    [Fact]
    public async Task ToolCompletedEventHangingRecorderDoesNotBlockToolResult()
    {
        ToolResult result = await ExecuteToolPipelineAsync(
            new SuccessfulToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(new HangingOrchestrationEventRecorder(allowStarted: true))
            });

        Assert.True(result.Success);
        Assert.Equal("ok", result.Output);
    }

    [Fact]
    public async Task ToolFailedEventFailureDoesNotReplaceToolOriginalException()
    {
        DefaultToolExecutionPipeline pipeline = new(
            new ThrowingToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(new ThrowingOrchestrationEventRecorder(throwOnStarted: false))
            });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.ExecuteAsync(CreateToolContext()));

        Assert.Equal("tool exploded", exception.Message);
    }

    [Fact]
    public async Task ToolFailedEventHangingRecorderDoesNotReplaceToolOriginalException()
    {
        DefaultToolExecutionPipeline pipeline = new(
            new ThrowingToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(new HangingOrchestrationEventRecorder(allowStarted: true))
            });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.ExecuteAsync(CreateToolContext()));

        Assert.Equal("tool exploded", exception.Message);
    }

    [Fact]
    public async Task ToolStartedEventFailureKeepsExistingPreExecutionBehavior()
    {
        DefaultToolExecutionPipeline pipeline = new(
            new SuccessfulToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(new ThrowingOrchestrationEventRecorder(throwOnStarted: true))
            });

        await Assert.ThrowsAsync<IOException>(() => pipeline.ExecuteAsync(CreateToolContext()));
    }

    [Fact]
    public async Task RunAsync_ReturnsCancelledAfterThreadIsCreated()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-cancel-boundary", "Cancel Boundary", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        CancellingOrchestrationEventRecorder recorder = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            new SimpleModelClient(),
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new NoopToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            orchestrationEventRecorder: recorder);

        AgentRunResult result = await runtime.RunAsync(
            agent,
            new AgentRunRequest(
                "session-cancel-boundary",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                "thread-cancel-boundary"));

        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Cancelled, result.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Cancelled, result.Checkpoint?.Kind);
    }

    [Fact]
    public async Task ResumeApprovalAsync_CancellationAfterApprovedToolResultPreservesToolResult()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-resume-cancel-tool", "Resume Cancel Tool", "Test agent.");
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryApprovalStore approvalStore = new();
        using CancellationTokenSource cts = new();
        CancellingAfterSuccessToolExecutor toolExecutor = new(cts);
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            new ApprovalThenCancellationAwareModelClient(),
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("shell.delete", "Delete File", "Dangerous delete operation.", ToolRiskLevel.High)
            }),
            toolExecutor,
            approvalStore,
            new DefaultMemoryContextPipeline(conversationStore));

        AgentRunResult firstResult = await runtime.RunAsync(
            agent,
            new AgentRunRequest(
                "session-resume-cancel-tool",
                MultimodalMessageFactory.Text(MessageRole.User, "delete"),
                "thread-resume-cancel-tool"));

        Assert.NotNull(firstResult.PendingApproval);

        AgentRunResult resumedResult = await runtime.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                firstResult.Session.SessionId,
                firstResult.Thread.ThreadId,
                firstResult.PendingApproval!.ApprovalId,
                ApprovalDecisionKind.Approved),
            cancellationToken: cts.Token);

        ToolResult result = Assert.Single(resumedResult.ToolResults);
        Assert.Equal("shell.delete", result.ToolId);
        Assert.True(result.Success);
        Assert.Equal(ConversationThreadStatus.Cancelled, resumedResult.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Cancelled, resumedResult.Checkpoint?.Kind);
        ApprovalContinuation? continuation = await approvalStore.GetContinuationAsync(
            firstResult.PendingApproval.ApprovalId);
        Assert.Equal(ApprovalContinuationState.Claimed, continuation?.State);
        Assert.Null(continuation?.AppliedAtUtc);
    }

    private static DefaultModelInvocationExecutor CreateExecutor(
        int maxAttempts,
        IModelInvocationRecorder? recorder = null,
        TimeSpan? attemptTimeout = null,
        TimeSpan? recordTimeout = null)
    {
        return new DefaultModelInvocationExecutor(
            new ModelInvocationPolicy(
                MaxAttempts: maxAttempts,
                AttemptTimeout: attemptTimeout,
                RecordTimeout: recordTimeout,
                InitialRetryDelay: TimeSpan.Zero,
                MaxRetryDelay: TimeSpan.Zero),
            recorder: recorder,
            delayAsync: (_, _) => Task.CompletedTask);
    }

    private static DefaultAgentWorkflowRuntime CreateUnexpectedFailureRuntime(
        IThreadStateStore threadStateStore,
        IOrchestrationEventRecorder? orchestrationEventRecorder = null)
    {
        InMemoryConversationStore conversationStore = new();
        return new DefaultAgentWorkflowRuntime(
            conversationStore,
            threadStateStore,
            new ThrowingModelClient(),
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new NoopToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore),
            orchestrationEventRecorder: orchestrationEventRecorder);
    }

    private static ModelCompletionRequest CreateRequest()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-reliability", "Reliability", "Test agent.");
        SessionDescriptor session = new("session-reliability", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-reliability",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        MultimodalMessage message = MultimodalMessageFactory.Text(MessageRole.User, "hello");
        MemoryContextEnvelope memoryContext = new(
            new[] { message },
            Array.Empty<RetrievedMemoryItem>(),
            new[] { message });

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            null,
            new[] { message },
            memoryContext,
            Array.Empty<SkillDefinition>(),
            Array.Empty<ToolDefinition>(),
            0);
    }

    private static async Task<List<AgentStreamEvent>> CollectAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        List<AgentStreamEvent> result = new();
        await foreach (AgentStreamEvent @event in events)
        {
            result.Add(@event);
        }

        return result;
    }

    private static async Task DrainAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        await foreach (AgentStreamEvent _ in events)
        {
        }
    }

    private static ToolExecutionPipelineContext CreateToolContext()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-tool-hardening", "Tool", "Test agent.");
        SessionDescriptor session = new("session-tool-hardening", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-tool-hardening",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        return new ToolExecutionPipelineContext(
            new ToolCall("call-tool-hardening", "safe.tool", "{}"),
            new ToolDefinition("safe.tool", "Safe Tool", "Test tool.", ToolRiskLevel.Low),
            new ToolExecutionContext(session, thread, agent));
    }

    private static Task<ToolResult> ExecuteToolPipelineAsync(
        IToolExecutor executor,
        IReadOnlyList<IToolExecutionMiddleware> middlewares,
        CancellationToken cancellationToken = default)
    {
        DefaultToolExecutionPipeline pipeline = new(executor, middlewares);
        return pipeline.ExecuteAsync(CreateToolContext(), cancellationToken);
    }

    private static AgentStreamEvent CreateToken(ModelCompletionRequest request, string text)
    {
        return new AgentStreamEvent(
            Guid.NewGuid().ToString("N"),
            AgentStreamEventKind.ModelToken,
            DateTimeOffset.UtcNow,
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.Agent.AgentId,
            text);
    }

    private sealed class SequenceModelClient : IModelClient
    {
        private readonly Queue<object> _outcomes;

        public SequenceModelClient(IEnumerable<object> outcomes)
        {
            _outcomes = new Queue<object>(outcomes);
        }

        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            object outcome = _outcomes.Dequeue();
            if (outcome is Exception exception)
            {
                throw exception;
            }

            return Task.FromResult((ModelCompletionResponse)outcome);
        }
    }

    private sealed class DelayedModelClient : IModelClient
    {
        public int Calls { get; private set; }

        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class TimeoutThenSuccessModelClient : IModelClient
    {
        public int Calls { get; private set; }

        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "after timeout"),
                Array.Empty<ToolCall>());
        }
    }

    private sealed class StreamingTimeoutThenSuccessModelClient : IStreamingModelClient
    {
        private readonly bool _emitBeforeTimeout;

        public StreamingTimeoutThenSuccessModelClient(bool emitBeforeTimeout)
        {
            _emitBeforeTimeout = emitBeforeTimeout;
        }

        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1)
            {
                if (_emitBeforeTimeout)
                {
                    yield return CreateToken(request, "partial");
                    await Task.Yield();
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            yield return CreateToken(request, "stream after timeout");
        }
    }

    private sealed class ManualStreamingModelClient : IStreamingModelClient
    {
        private readonly Func<ModelCompletionRequest, IAsyncEnumerable<AgentStreamEvent>> _streamFactory;

        private ManualStreamingModelClient(Func<ModelCompletionRequest, IAsyncEnumerable<AgentStreamEvent>> streamFactory)
        {
            _streamFactory = streamFactory;
        }

        public static ManualStreamingModelClient ThrowBeforeEvent(Exception moveNextException, Exception disposeException)
            => new(request => new ManualStream(request, moveNextException, disposeException, completeWithoutMoveNextFailure: false));

        public static ManualStreamingModelClient CompleteThenThrowOnDispose(Exception disposeException)
            => new(request => new ManualStream(request, moveNextException: null, disposeException, completeWithoutMoveNextFailure: true));

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => _streamFactory(request);

        private sealed class ManualStream : IAsyncEnumerable<AgentStreamEvent>, IAsyncEnumerator<AgentStreamEvent>
        {
            private readonly Exception? _moveNextException;
            private readonly Exception _disposeException;
            private readonly bool _completeWithoutMoveNextFailure;

            public ManualStream(
                ModelCompletionRequest request,
                Exception? moveNextException,
                Exception disposeException,
                bool completeWithoutMoveNextFailure)
            {
                _moveNextException = moveNextException;
                _disposeException = disposeException;
                _completeWithoutMoveNextFailure = completeWithoutMoveNextFailure;
                Current = CreateToken(request, "unused");
            }

            public AgentStreamEvent Current { get; }

            public IAsyncEnumerator<AgentStreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

            public ValueTask DisposeAsync() => ValueTask.FromException(_disposeException);

            public ValueTask<bool> MoveNextAsync()
            {
                if (_completeWithoutMoveNextFailure)
                {
                    return ValueTask.FromResult(false);
                }

                return ValueTask.FromException<bool>(_moveNextException ?? new InvalidOperationException("missing primary"));
            }
        }
    }

    private sealed class CancellingManualStreamingModelClient : IStreamingModelClient
    {
        private readonly CancellationTokenSource _source;
        private readonly OperationCanceledException _primaryException;
        private readonly Exception _disposeException;

        public CancellingManualStreamingModelClient(
            CancellationTokenSource source,
            OperationCanceledException primaryException,
            Exception disposeException)
        {
            _source = source;
            _primaryException = primaryException;
            _disposeException = disposeException;
        }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => new Stream(_source, _primaryException, _disposeException);

        private sealed class Stream : IAsyncEnumerable<AgentStreamEvent>, IAsyncEnumerator<AgentStreamEvent>
        {
            private readonly CancellationTokenSource _source;
            private readonly OperationCanceledException _primaryException;
            private readonly Exception _disposeException;

            public Stream(
                CancellationTokenSource source,
                OperationCanceledException primaryException,
                Exception disposeException)
            {
                _source = source;
                _primaryException = primaryException;
                _disposeException = disposeException;
            }

            public AgentStreamEvent Current => null!;

            public IAsyncEnumerator<AgentStreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

            public ValueTask DisposeAsync() => ValueTask.FromException(_disposeException);

            public ValueTask<bool> MoveNextAsync()
            {
                _source.Cancel();
                return ValueTask.FromException<bool>(_primaryException);
            }
        }
    }

    private sealed class SimpleModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "ok"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class ThrowingModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("model failed");
    }

    private sealed class TwoToolCallModelClient : IModelClient
    {
        private int _calls;

        public string? LastAssistantMessageId { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            _calls++;
            MultimodalMessage message = MultimodalMessageFactory.Text(MessageRole.Assistant, $"tool turn {_calls}");
            LastAssistantMessageId = message.MessageId;
            return Task.FromResult(new ModelCompletionResponse(
                message,
                new[]
                {
                    new ToolCall($"call-cursor-{_calls}", "tool.cursor", "{}")
                }));
        }
    }

    private sealed class FailingTerminalCheckpointStore : IThreadStateStore
    {
        private readonly IThreadStateStore _inner;
        private readonly bool _failSaveCheckpoint;
        private readonly bool _failLatestCheckpointLookup;

        public FailingTerminalCheckpointStore(
            IThreadStateStore inner,
            bool failSaveCheckpoint = true,
            bool failLatestCheckpointLookup = false)
        {
            _inner = inner;
            _failSaveCheckpoint = failSaveCheckpoint;
            _failLatestCheckpointLookup = failLatestCheckpointLookup;
        }

        public int SaveCheckpointCalls { get; private set; }

        public int UpdateStatusCalls { get; private set; }

        public Task<ConversationThread> GetOrCreateAsync(
            SessionDescriptor session,
            string? threadId = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default)
            => _inner.GetOrCreateAsync(session, threadId, metadata, cancellationToken);

        public Task<ConversationThread?> GetAsync(string threadId, CancellationToken cancellationToken = default)
            => _inner.GetAsync(threadId, cancellationToken);

        public Task<IReadOnlyList<ConversationThread>> QueryAsync(
            ConversationThreadQuery query,
            CancellationToken cancellationToken = default)
            => _inner.QueryAsync(query, cancellationToken);

        public Task<ConversationThread> UpdateStatusAsync(
            string threadId,
            ConversationThreadStatus status,
            CancellationToken cancellationToken = default)
        {
            UpdateStatusCalls++;
            return _inner.UpdateStatusAsync(threadId, status, cancellationToken);
        }

        public Task SaveCheckpointAsync(WorkflowCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            SaveCheckpointCalls++;
            if (_failSaveCheckpoint)
            {
                throw new IOException("checkpoint unavailable");
            }

            return _inner.SaveCheckpointAsync(checkpoint, cancellationToken);
        }

        public Task<WorkflowCheckpoint?> GetCheckpointAsync(string checkpointId, CancellationToken cancellationToken = default)
            => _inner.GetCheckpointAsync(checkpointId, cancellationToken);

        public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(string threadId, CancellationToken cancellationToken = default)
        {
            if (_failLatestCheckpointLookup)
            {
                throw new IOException("checkpoint lookup unavailable");
            }

            return _inner.GetLatestCheckpointAsync(threadId, cancellationToken);
        }
    }

    private sealed class ThrowingFailureOrchestrationEventRecorder : IOrchestrationEventRecorder
    {
        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
        {
            if (@event.EventType == OrchestrationEventType.Failed)
            {
                throw new IOException("failure event unavailable");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingCompletedEventRecorder : IOrchestrationEventRecorder
    {
        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
        {
            if (@event.EventType == OrchestrationEventType.Completed)
            {
                throw new IOException("completed event unavailable");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingSecondToolCheckpointEventRecorder : IOrchestrationEventRecorder
    {
        private int _toolCheckpointEvents;

        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
        {
            if (@event.EventType == OrchestrationEventType.CheckpointSaved &&
                @event.Message == "Tool execution checkpoint saved." &&
                ++_toolCheckpointEvents == 2)
            {
                throw new IOException("second tool checkpoint event unavailable");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ApprovalThenCancellationAwareModelClient : IModelClient
    {
        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (Calls == 1)
            {
                return Task.FromResult(new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval needed."),
                    new[]
                    {
                        new ToolCall("call-resume-cancel-tool", "shell.delete", "{\"path\":\"C:/safe.txt\"}")
                    }));
            }

            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Should be cancelled before this response."),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class NoopToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class SuccessfulToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
    }

    private sealed class FailureResultToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, false, string.Empty, "tool failed"));
    }

    private sealed class ThrowingToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("tool exploded");
    }

    private sealed class CancellingAfterSuccessToolExecutor : IToolExecutor
    {
        private readonly CancellationTokenSource _source;

        public CancellingAfterSuccessToolExecutor(CancellationTokenSource source)
        {
            _source = source;
        }

        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            _source.Cancel();
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "deleted"));
        }
    }

    private sealed class ThrowingModelInvocationRecorder : IModelInvocationRecorder
    {
        private readonly Exception _exception;

        public ThrowingModelInvocationRecorder(Exception exception)
        {
            _exception = exception;
        }

        public Task RecordAsync(ModelInvocationRecord record, CancellationToken cancellationToken = default)
            => throw _exception;
    }

    private sealed class HangingModelInvocationRecorder : IModelInvocationRecorder
    {
        public Task RecordAsync(ModelInvocationRecord record, CancellationToken cancellationToken = default)
            => Task.Delay(Timeout.InfiniteTimeSpan);
    }

    private sealed class ThrowingToolExecutionRecorder : IToolExecutionRecorder
    {
        private readonly Exception _exception;

        public ThrowingToolExecutionRecorder(Exception exception)
        {
            _exception = exception;
        }

        public Task RecordAsync(ToolExecutionRecord record, CancellationToken cancellationToken = default)
            => throw _exception;
    }

    private sealed class RespectfulCancellingToolExecutionRecorder : IToolExecutionRecorder
    {
        public Task RecordAsync(ToolExecutionRecord record, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingOrchestrationEventRecorder : IOrchestrationEventRecorder
    {
        private readonly bool _throwOnStarted;

        public ThrowingOrchestrationEventRecorder(bool throwOnStarted)
        {
            _throwOnStarted = throwOnStarted;
        }

        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
        {
            if (_throwOnStarted || @event.EventType != OrchestrationEventType.ToolStarted)
            {
                throw new IOException("event store unavailable");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class HangingOrchestrationEventRecorder : IOrchestrationEventRecorder
    {
        private readonly bool _allowStarted;

        public HangingOrchestrationEventRecorder(bool allowStarted)
        {
            _allowStarted = allowStarted;
        }

        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
        {
            if (_allowStarted && @event.EventType == OrchestrationEventType.ToolStarted)
            {
                return Task.CompletedTask;
            }

            return Task.Delay(Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class CancellingOrchestrationEventRecorder : IOrchestrationEventRecorder
    {
        public Task RecordAsync(OrchestrationEvent @event, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException(cancellationToken);
    }

    private sealed class CancelAfterRunStartedSink : IAgentStreamSink
    {
        private readonly CancellationTokenSource _source;
        private bool _cancelled;

        public CancelAfterRunStartedSink(CancellationTokenSource source)
        {
            _source = source;
        }

        public List<AgentStreamEvent> Events { get; } = new();

        public Task PublishAsync(AgentStreamEvent @event, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Events.Add(@event);
            if (!_cancelled && @event.Kind == AgentStreamEventKind.RunStarted)
            {
                _cancelled = true;
                _source.Cancel();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FailingOnRunFailedSink : IAgentStreamSink
    {
        public Task PublishAsync(AgentStreamEvent @event, CancellationToken cancellationToken = default)
        {
            if (@event.Kind == AgentStreamEventKind.RunFailed)
            {
                throw new IOException("cannot publish failure");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class HangingAfterRunStartedSink : IAgentStreamSink
    {
        public Task PublishAsync(AgentStreamEvent @event, CancellationToken cancellationToken = default)
            => @event.Kind == AgentStreamEventKind.RunStarted
                ? Task.CompletedTask
                : Task.Delay(Timeout.InfiniteTimeSpan);
    }
}
