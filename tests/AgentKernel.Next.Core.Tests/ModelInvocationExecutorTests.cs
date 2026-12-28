using System.Runtime.CompilerServices;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ModelInvocationExecutorTests
{
    [Fact]
    public async Task CompleteAsync_RetriesTransientProviderErrors()
    {
        Queue<object> outcomes = new();
        outcomes.Enqueue(new ModelProviderException("test", "rate limited", 429));
        outcomes.Enqueue(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "retried"),
            Array.Empty<ToolCall>()));
        SequenceModelClient modelClient = new(outcomes);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2);

        ModelCompletionResponse response = await executor.CompleteAsync(modelClient, CreateRequest());

        Assert.Equal(2, modelClient.Calls);
        Assert.Equal("retried", response.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task CompleteAsync_RecordsEveryAttempt()
    {
        InMemoryModelInvocationAuditStore auditStore = new();
        Queue<object> outcomes = new();
        outcomes.Enqueue(new ModelProviderException("test", "rate limited", 429));
        outcomes.Enqueue(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "retried"),
            Array.Empty<ToolCall>(),
            "stop"));
        SequenceModelClient modelClient = new(outcomes);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2, auditStore);

        await executor.CompleteAsync(modelClient, CreateRequest());

        IReadOnlyList<ModelInvocationRecord> records = await auditStore.QueryAsync(
            new ModelInvocationAuditQuery(ThreadId: "thread-model-invocation"));
        ModelInvocationRecord firstAttempt = Assert.Single(records, record => record.Attempt == 1);
        ModelInvocationRecord secondAttempt = Assert.Single(records, record => record.Attempt == 2);

        Assert.False(firstAttempt.Success);
        Assert.True(firstAttempt.WillRetry);
        Assert.Equal(429, firstAttempt.StatusCode);
        Assert.Equal(ModelInvocationKind.Completion, firstAttempt.Kind);
        Assert.Equal(AgentKernelErrorCodes.ProviderRateLimited, firstAttempt.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode]);
        Assert.Equal(AgentKernelErrorCategory.Provider.ToString(), firstAttempt.Metadata?[AgentKernelErrorMetadataKeys.ErrorCategory]);
        Assert.Equal(bool.TrueString, firstAttempt.Metadata?[AgentKernelErrorMetadataKeys.IsRetryable]);
        Assert.True(secondAttempt.Success);
        Assert.False(secondAttempt.WillRetry);
        Assert.Equal("stop", secondAttempt.StopReason);
        Assert.Equal("SequenceModelClient", secondAttempt.ProviderName);
        Assert.Equal("SequenceModelClient", secondAttempt.ModelName);
        Assert.Equal(bool.FalseString, secondAttempt.Metadata?[ModelClientCapabilityMetadataKeys.SupportsStreaming]);
        Assert.Equal(bool.FalseString, secondAttempt.Metadata?[ModelClientCapabilityMetadataKeys.SupportsToolCalling]);
        Assert.Equal(ModelToolCallFormat.None.ToString(), secondAttempt.Metadata?[ModelClientCapabilityMetadataKeys.ToolCallFormat]);
        Assert.Equal(ModelVisionInputFormat.None.ToString(), secondAttempt.Metadata?[ModelClientCapabilityMetadataKeys.VisionInputFormat]);
        Assert.Equal(ModelStructuredOutputFormat.None.ToString(), secondAttempt.Metadata?[ModelClientCapabilityMetadataKeys.StructuredOutputFormat]);
        Assert.False(secondAttempt.Metadata?.ContainsKey(AgentKernelErrorMetadataKeys.ErrorCode));
    }

    [Fact]
    public async Task CompleteAsync_DoesNotRetryNonTransientProviderErrors()
    {
        SequenceModelClient modelClient = new(new object[]
        {
            new ModelProviderException("test", "bad request", 400),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "should not happen"),
                Array.Empty<ToolCall>())
        });
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 3);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => executor.CompleteAsync(modelClient, CreateRequest()));

        Assert.Equal(1, modelClient.Calls);
        Assert.Equal(400, exception.StatusCode);
    }

    [Fact]
    public async Task CompleteAsync_ContinuesWhenRecorderFails()
    {
        SequenceModelClient modelClient = new(new object[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "ok"),
                Array.Empty<ToolCall>())
        });
        DefaultModelInvocationExecutor executor = new(
            new ModelInvocationPolicy(MaxAttempts: 1, RecordTimeout: TimeSpan.FromMilliseconds(10)),
            recorder: new ThrowingRecorder());

        ModelCompletionResponse response = await executor.CompleteAsync(modelClient, CreateRequest());

        Assert.Equal(1, modelClient.Calls);
        Assert.Equal("ok", response.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task CompleteAsync_DoesNotCallModelWhenMainRequestIsCancelled()
    {
        SequenceModelClient modelClient = new(new object[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "should not run"),
                Array.Empty<ToolCall>())
        });
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 1);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => executor.CompleteAsync(modelClient, CreateRequest(), cts.Token));

        Assert.Equal(0, modelClient.Calls);
    }

    [Fact]
    public async Task CompleteStreamingAsync_RetriesWhenFailureHappensBeforeAnyEvent()
    {
        InMemoryModelInvocationAuditStore auditStore = new();
        RetryableStreamingModelClient modelClient = new(failAfterFirstEvent: false);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2, auditStore);

        List<AgentStreamEvent> events = await CollectAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest()));

        Assert.Equal(2, modelClient.Calls);
        AgentStreamEvent token = Assert.Single(events);
        Assert.Equal(AgentStreamEventKind.ModelToken, token.Kind);
        Assert.Equal("ok", token.Text);

        IReadOnlyList<ModelInvocationRecord> records = await auditStore.QueryAsync(
            new ModelInvocationAuditQuery(Kind: ModelInvocationKind.Streaming));
        Assert.Contains(records, record =>
            record.Attempt == 1 &&
            !record.Success &&
            record.WillRetry &&
            record.StreamEventCount == 0 &&
            record.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode] == AgentKernelErrorCodes.ProviderUnavailable);
        Assert.Contains(records, record => record.Attempt == 2 && record.Success && record.StreamEventCount == 1);
    }

    [Fact]
    public async Task CompleteStreamingAsync_DoesNotRetryWhenFailureHappensAfterAnEvent()
    {
        RetryableStreamingModelClient modelClient = new(failAfterFirstEvent: true);
        DefaultModelInvocationExecutor executor = CreateExecutor(maxAttempts: 2);

        ModelProviderException exception = await Assert.ThrowsAsync<ModelProviderException>(
            () => DrainAsync(executor.CompleteStreamingAsync(modelClient, CreateRequest())));

        Assert.Equal(1, modelClient.Calls);
        Assert.Equal(503, exception.StatusCode);
    }

    [Fact]
    public async Task TypedTerminalResponse_PreservesUsageAndBindsInvocationIdentity()
    {
        InMemoryModelInvocationAuditStore audit = new();
        ModelCompletionResponse completion = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "canonical"), [], "completed")
        {
            ProviderReportedUsage = new(InputTokens: 11, OutputTokens: 3, TotalTokens: 99)
        };
        TerminalStreamingClient client = new([
            new AgentStreamEvent("terminal", AgentStreamEventKind.ModelResponseCompleted, DateTimeOffset.UtcNow)
            { CompletionResponse = completion }
        ]);

        AgentStreamEvent terminal = Assert.Single(await CollectAsync(
            CreateExecutor(2, audit).CompleteStreamingAsync(client, CreateRequest())));

        ModelInvocationRecord record = Assert.Single(await audit.QueryAsync(new(Kind: ModelInvocationKind.Streaming)));
        Assert.True(record.Success);
        Assert.Equal(record.InvocationId, terminal.CompletionResponse!.InvocationId);
        Assert.Equal(1, terminal.CompletionResponse.InvocationAttempt);
        Assert.Equal(99L, record.ProviderReportedUsage!.TotalTokens);
        Assert.Equal(completion.ProviderReportedUsage, terminal.CompletionResponse.ProviderReportedUsage);
        Assert.Equal("completed", record.StopReason);
        Assert.Equal(1, client.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong_kind")]
    [InlineData("duplicate")]
    [InlineData("after_terminal")]
    public async Task MalformedTerminalSequence_IsAuditedAsFailure_AndNeverRetried(string scenario)
    {
        ModelCompletionResponse completion = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "private candidate"), [], "completed")
        {
            ProviderReportedUsage = new(TotalTokens: 17)
        };
        AgentStreamEvent terminal = new("terminal", AgentStreamEventKind.ModelResponseCompleted, DateTimeOffset.UtcNow)
        { CompletionResponse = completion };
        AgentStreamEvent delta = new("delta", AgentStreamEventKind.ModelToken, DateTimeOffset.UtcNow, Text: "preview");
        AgentStreamEvent[] events = scenario switch
        {
            "missing" => [terminal with { CompletionResponse = null }],
            "wrong_kind" => [delta with { CompletionResponse = completion }],
            "duplicate" => [terminal, terminal],
            _ => [terminal, delta]
        };
        TerminalStreamingClient client = new(events);
        InMemoryModelInvocationAuditStore audit = new();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(
            CreateExecutor(3, audit).CompleteStreamingAsync(client, CreateRequest())));

        ModelInvocationRecord record = Assert.Single(await audit.QueryAsync(new(Kind: ModelInvocationKind.Streaming)));
        Assert.False(record.Success);
        Assert.False(record.WillRetry);
        Assert.Equal(1, client.Calls);
        // A subsequent protocol failure cannot erase an already reported observation.
        Assert.Equal(scenario is "duplicate" or "after_terminal" ? 17L : (long?)null,
            record.ProviderReportedUsage?.TotalTokens);
    }

    private sealed class TerminalStreamingClient(IReadOnlyList<AgentStreamEvent> events) : IStreamingModelClient
    {
        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The non-streaming path must not run.");

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            await Task.CompletedTask;
            foreach (AgentStreamEvent item in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    private static DefaultModelInvocationExecutor CreateExecutor(
        int maxAttempts,
        IModelInvocationRecorder? recorder = null)
    {
        return new DefaultModelInvocationExecutor(
            new ModelInvocationPolicy(
                MaxAttempts: maxAttempts,
                InitialRetryDelay: TimeSpan.Zero,
                MaxRetryDelay: TimeSpan.Zero),
            recorder: recorder,
            delayAsync: (_, _) => Task.CompletedTask);
    }

    private static ModelCompletionRequest CreateRequest()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-model-invocation", "Model", "Test agent.");
        SessionDescriptor session = new("session-model-invocation", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-model-invocation",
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

    private sealed class SequenceModelClient : IModelClient
    {
        private readonly Queue<object> _outcomes;

        public SequenceModelClient(IEnumerable<object> outcomes)
        {
            _outcomes = new Queue<object>(outcomes);
        }

        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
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

    private sealed class RetryableStreamingModelClient : IStreamingModelClient
    {
        private readonly bool _failAfterFirstEvent;

        public RetryableStreamingModelClient(bool failAfterFirstEvent)
        {
            _failAfterFirstEvent = failAfterFirstEvent;
        }

        public int Calls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
            ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1)
            {
                if (_failAfterFirstEvent)
                {
                    yield return CreateToken(request, "partial");
                    await Task.Yield();
                }

                throw new ModelProviderException("test", "temporarily unavailable", 503);
            }

            yield return CreateToken(request, "ok");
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
    }

    private sealed class ThrowingRecorder : IModelInvocationRecorder
    {
        public Task RecordAsync(ModelInvocationRecord record, CancellationToken cancellationToken = default)
            => throw new IOException("record store unavailable");
    }
}
