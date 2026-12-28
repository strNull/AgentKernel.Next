using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

/// <summary>
/// Adversarial tests of the last dispatch seam. The changing Host observation is
/// synthetic; production boundary dispatch and provider retry code are exercised.
/// </summary>
public sealed class ExecutionBudgetRuntimeFocusedTests
{
    private static readonly AgentExecutionScope Scope = new("budget-gate-session", "budget-gate-agent");
    private static readonly ToolDefinition Tool = new("budget.inspect", "Inspect", "Isolated observation", ToolRiskLevel.Low);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MiddlewareRevokesSource_FinalToolGateBlocksEvenWhenExecutionContextFlowIsSuppressed(bool suppressFlow)
    {
        InMemoryAgentRuntimeStore store = new();
        HostSource source = new();
        Executor executor = new();
        DefaultToolExecutionPipeline pipeline = new(executor, [new RevokingMiddleware(source, suppressFlow)]);
        Model model = new(toolFirst: true);
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(model).WithToolCatalog(new StaticToolCatalog([Tool])).WithToolExecutor(executor)
            .WithToolExecutionPipeline(pipeline).BuildAsync();
        bool capturedManagedOwner = false;
        pipeline.ConfigureExecutionBudgetVerifier(() =>
        {
            capturedManagedOwner = AgentExecutionWorkContext.Current is not null;
            return source.VerifyAsync;
        });
        AgentProfile agent = Agent();
        AgentRunRequest request = await PrepareAsync(store, kernel, agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(agent, request));

        Assert.True(capturedManagedOwner);
        Assert.Equal(1, model.Calls);
        Assert.Equal(1, source.Checks);
        Assert.Equal(0, executor.Calls);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(Scope, "execution"));
        Assert.DoesNotContain(snapshot.Admission!.Boundary!.WorkItems, work => work.Kind == ExecutionWorkKind.Tool);
        // A failed final gate must not manufacture success or NotStarted evidence.
        ToolExecutionState effect = Assert.Single(await ((IToolExecutionStateStore)store)
            .QueryToolExecutionStatesAsync(new(ThreadId: "thread")));
        Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderRetryRechecksSource_AndNeverDispatchesAfterRevocation(bool suppressFlow)
    {
        InMemoryAgentRuntimeStore store = new();
        HostSource source = new();
        Model model = new(failFirst: true);
        RetryGateInvoker invoker = new(source, suppressFlow);
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(model).WithToolExecutor(new Executor()).WithModelInvocationExecutor(invoker).BuildAsync();
        AgentProfile agent = Agent();
        AgentRunRequest request = await PrepareAsync(store, kernel, agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(agent, request));

        Assert.Equal(1, model.Calls);
        Assert.Equal(2, source.Checks);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(Scope, "execution"));
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: "thread")));
        Assert.DoesNotContain(snapshot.Admission!.Boundary!.WorkItems,
            work => work.Kind == ExecutionWorkKind.Model && work.Outcome == ExecutionWorkOutcome.Settled);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("session")]
    [InlineData("thread")]
    [InlineData("run")]
    public async Task MiddlewareCannotReplaceTheFinalExecutorIdentity(string changedIdentity)
    {
        InMemoryAgentRuntimeStore store = new();
        AgentProfile agent = Agent();
        HostSource source = new() { ExpectedProfileIdentity = ExecutionIterationBudgetRules.AgentProfileIdentity(agent) };
        Executor executor = new();
        DefaultToolExecutionPipeline pipeline = new(executor, [new ReplacingMiddleware(changedIdentity)]);
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(new Model(toolFirst: true)).WithToolCatalog(new StaticToolCatalog([Tool]))
            .WithToolExecutor(executor).WithToolExecutionPipeline(pipeline).BuildAsync();
        pipeline.ConfigureExecutionBudgetVerifier(() => source.VerifyAsync);
        AgentRunRequest request = await PrepareAsync(store, kernel, agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(agent, request));

        Assert.Equal(0, executor.Calls);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(Scope, "execution"));
        Assert.DoesNotContain(snapshot.Admission!.Boundary!.WorkItems, item => item.Kind == ExecutionWorkKind.Tool);
    }

    [Fact]
    public async Task LazyStreamRechecksSource_WhenEnumerationStarts()
    {
        InMemoryAgentRuntimeStore store = new();
        HostSource source = new();
        Model model = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(model).WithToolExecutor(new Executor())
            .WithModelInvocationExecutor(new DeferredStreamGateInvoker(source, model)).BuildAsync();
        AgentProfile agent = Agent();
        AgentRunRequest request = await PrepareAsync(store, kernel, agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(agent, request));

        Assert.Equal(0, model.Calls);
        Assert.Equal(0, model.StreamCalls);
        Assert.Equal(1, source.Checks);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(Scope, "execution"));
        Assert.DoesNotContain(snapshot.Admission!.Boundary!.WorkItems, work => work.Kind == ExecutionWorkKind.Model);
    }

    private static AgentProfile Agent() => AgentProfile.CreateBasic(Scope.AgentId, "Budget gate", "Use the exact source.");

    private static async Task<AgentRunRequest> PrepareAsync(InMemoryAgentRuntimeStore store,
        AgentKernel kernel, AgentProfile agent)
    {
        IAgentExecutionAdmissionStore executions = store;
        SessionDescriptor session = await store.GetOrCreateSessionAsync(Scope.SessionId, agent);
        await store.GetOrCreateAsync(session, "thread");
        WorkflowCheckpoint checkpoint = new("initial", "thread", Scope.SessionId, Scope.AgentId,
            0, WorkflowCheckpointKind.ToolExecuted, DateTimeOffset.UtcNow);
        await store.SaveCheckpointAsync(checkpoint);
        await executions.CreateAsync(new(Scope, "execution", "goal", "thread"));
        await executions.UpdateCasAsync(new(Scope, "execution", 1, AgentExecutionLifecycleState.Active,
            new(["run"], checkpoint.CheckpointId, [], [], [], [], true)));
        ExecutionAdmissionWriteResult reserved = await executions.TryReserveAdmissionAsync(new(Scope, "execution", 2, "admission", "run"));
        long generation = reserved.Claim!.ExecutionVersion;
        Assert.Equal(ExecutionAdmissionDisposition.Ready, (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(
            new(Scope, "execution", 3, "admission", generation, "run", "thread"))).Disposition);
        AgentRunRequest request = new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "inspect"),
            "thread", Options: new AgentRunOptions("run"));
        ExecutionAdmissionTransitionResult activation = await kernel.TryActivateAgentExecutionAdmissionAsync(
            new(Scope, "execution", 4, "admission", generation, "run", ExecutionAdmissionPhase.Ready,
                "activation", AgentExecutionActivationPayloadIdentity.ForRun(agent, request), "thread"));
        return request with { Options = request.Options! with
        {
            ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(
                Assert.IsType<ExecutionActivationReceipt>(activation.Claim?.ActivationReceipt))
        } };
    }

    private sealed class HostSource
    {
        public bool Allowed = true;
        public int Checks;
        public string? ExpectedProfileIdentity;
        public Task VerifyAsync(AgentProfile agent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(Scope.AgentId, agent.AgentId);
            Interlocked.Increment(ref Checks);
            if (!Allowed) throw new InvalidOperationException("Synthetic Host source was revoked.");
            if (ExpectedProfileIdentity is not null && ExecutionIterationBudgetRules.AgentProfileIdentity(agent) != ExpectedProfileIdentity)
                throw new InvalidOperationException("The final dispatch Agent profile changed.");
            return Task.CompletedTask;
        }
    }

    private sealed class ReplacingMiddleware(string changedIdentity) : IToolExecutionMiddleware
    {
        public Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ToolExecutionContext original = context.ExecutionContext;
            ToolExecutionPipelineContext replacement = changedIdentity switch
            {
                "profile" => context with { ExecutionContext = original with { Agent = original.Agent with
                    { ExecutionPolicy = original.Agent.ExecutionPolicy with { MaxToolIterations = original.Agent.ExecutionPolicy.MaxToolIterations + 1 } } } },
                "session" => context with { ExecutionContext = original with { Session = original.Session with { SessionId = "foreign-session" } } },
                "thread" => context with { ExecutionContext = original with { Thread = original.Thread with { ThreadId = "foreign-thread" } } },
                "run" => context with { Metadata = new Dictionary<string, string>(context.Metadata!)
                    { [OrchestrationEventMetadataKeys.RunId] = "foreign-run" } },
                _ => throw new InvalidOperationException("Unknown test identity.")
            };
            return next(replacement, cancellationToken);
        }
    }

    private sealed class RevokingMiddleware(HostSource source, bool suppressFlow) : IToolExecutionMiddleware
    {
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            source.Allowed = false;
            if (!suppressFlow) return await next(context, cancellationToken);
            Task<ToolResult> task;
            using (ExecutionContext.SuppressFlow()) task = Task.Run(() => next(context, cancellationToken));
            return await task;
        }
    }

    private sealed class RetryGateInvoker(HostSource source, bool suppressFlow) : IModelInvocationExecutor
    {
        public async Task<ModelCompletionResponse> CompleteAsync(IModelClient model, ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            ExecutionGatedModelClient captured = new(model, source.VerifyAsync);
            DefaultModelInvocationExecutor retry = new(new ModelInvocationPolicy(MaxAttempts: 2),
                delayAsync: (_, _) => { source.Allowed = false; return Task.CompletedTask; });
            if (!suppressFlow) return await retry.CompleteAsync(captured, request, cancellationToken);
            Task<ModelCompletionResponse> task;
            using (ExecutionContext.SuppressFlow()) task = Task.Run(() => retry.CompleteAsync(captured, request, cancellationToken));
            return await task;
        }
        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(IStreamingModelClient model,
            ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            model.CompleteStreamingAsync(request, cancellationToken);
    }

    private sealed class DeferredStreamGateInvoker(HostSource source, Model provider) : IModelInvocationExecutor
    {
        public async Task<ModelCompletionResponse> CompleteAsync(IModelClient model, ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            ExecutionGatedModelClient captured = new(provider, source.VerifyAsync);
            IAsyncEnumerable<AgentStreamEvent> stream = captured.CompleteStreamingAsync(request, cancellationToken);
            source.Allowed = false;
            await foreach (AgentStreamEvent _ in stream.WithCancellation(cancellationToken)) { }
            throw new InvalidOperationException("A revoked source must never finish stream enumeration.");
        }
        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(IStreamingModelClient model,
            ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            model.CompleteStreamingAsync(request, cancellationToken);
    }

    private sealed class Model(bool toolFirst = false, bool failFirst = false) : IStreamingModelClient
    {
        public int Calls;
        public int StreamCalls;
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref Calls);
            if (failFirst && call == 1) throw new TimeoutException("Synthetic retryable provider failure.");
            ToolCall[] calls = toolFirst && call == 1 ? [new("call", Tool.ToolId, "{}")] : [];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls));
        }
        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref StreamCalls);
            await Task.Yield();
            yield break;
        }
    }

    private sealed class Executor : IToolExecutor
    {
        public int Calls;
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "observed"));
        }
    }
}
