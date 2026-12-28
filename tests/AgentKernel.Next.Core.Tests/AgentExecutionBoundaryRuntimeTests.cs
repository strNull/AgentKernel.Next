using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionBoundaryRuntimeTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-runtime-session", "boundary-runtime-agent");
    private static readonly ToolDefinition Tool = new("boundary.tool", "Boundary tool", "Runtime boundary test", ToolRiskLevel.Low);

    [Fact]
    public async Task DirectRun_ReturnOnlySettlesRuntimeAndCapturesExactCheckpoint_DoesNotRelease()
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new();
        await using AgentKernel kernel = await Build(store, model);
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        AgentRunResult result = await kernel.RunAsync(agent, request);
        AgentExecutionSnapshot snapshot = await Read(store);
        ExecutionBoundaryState boundary = Assert.IsType<ExecutionBoundaryState>(snapshot.Admission?.Boundary);

        Assert.Equal(ExecutionAdmissionPhase.Activated, snapshot.Admission!.Phase);
        Assert.Null(boundary.ExitReceipt);
        Assert.All(boundary.WorkItems, item => Assert.Equal(ExecutionWorkOutcome.Settled, item.Outcome));
        Assert.Single(boundary.WorkItems, item => item.Kind == ExecutionWorkKind.Runtime);
        Assert.Equal(result.Checkpoint!.CheckpointId, boundary.ObservedCheckpoint!.CheckpointId);
        Assert.Equal(ExecutionCheckpointIdentity.Compute(result.Checkpoint), boundary.ObservedCheckpoint.CanonicalDigest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(agent,
            request with { Options = request.Options! with { ExecutionAdmission = null } }));
        Assert.Equal(1, model.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedModelInvoker_BeginHandoffThenResume_CannotDispatchProvider(bool suppressContextFlow)
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new();
        PausedInvoker invoker = new(suppressContextFlow: suppressContextFlow);
        await using AgentKernel kernel = await Build(store, model, invoker: invoker);
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        Task<AgentRunResult> running = kernel.RunAsync(agent, request);
        await invoker.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AgentExecutionSnapshot before = await Read(store);
        Assert.Contains(before.Admission!.Boundary!.WorkItems,
            item => item.Kind == ExecutionWorkKind.Runtime && item.Outcome == ExecutionWorkOutcome.InFlight);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
                ExecutionBoundaryRules.CreateFence(before), "paused-model-exit"))).Outcome);
        invoker.Resume.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Equal(0, model.Calls);
        AgentExecutionSnapshot after = await Read(store);
        Assert.DoesNotContain(after.Admission!.Boundary!.WorkItems, item => item.Kind == ExecutionWorkKind.Model);
        Assert.Equal(ExecutionAdmissionPhase.Activated, after.Admission.Phase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedToolMiddleware_BeginHandoffThenResume_CannotInvokeExecutor(bool suppressContextFlow)
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new(toolFirst: true);
        Executor executor = new();
        PausedMiddleware middleware = new(suppressContextFlow);
        await using AgentKernel kernel = await Build(store, model, executor,
            pipeline: new DefaultToolExecutionPipeline(executor, [middleware]));
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        Task<AgentRunResult> running = kernel.RunAsync(agent, request);
        await middleware.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AgentExecutionSnapshot before = await Read(store);
        await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(before), "paused-tool-exit"));
        middleware.Resume.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Equal(0, executor.Calls);
        AgentExecutionSnapshot after = await Read(store);
        Assert.Single(after.Admission!.Boundary!.RuntimeReferences.ToolExecutionIds);
        Assert.DoesNotContain(after.Admission.Boundary.WorkItems, item => item.Kind == ExecutionWorkKind.Tool);
    }

    [Fact]
    public async Task InflightTool_BeginHandoff_PreservesLateTerminalFactAndBlocksNextModel()
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new(toolFirst: true);
        Executor executor = new(pause: true);
        await using AgentKernel kernel = await Build(store, model, executor);
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        Task<AgentRunResult> running = kernel.RunAsync(agent, request);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AgentExecutionSnapshot before = await Read(store);
        string toolId = Assert.Single(before.Admission!.Boundary!.RuntimeReferences.ToolExecutionIds);
        Assert.Contains(before.Admission.Boundary.WorkItems,
            item => item.Kind == ExecutionWorkKind.Tool && item.Outcome == ExecutionWorkOutcome.InFlight);
        await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(before), "late-tool-exit"));
        executor.Resume.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        ToolExecutionState actual = Assert.IsType<ToolExecutionState>(
            await ((IToolExecutionStateStore)store).GetToolExecutionStateAsync(toolId));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, actual.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, actual.EffectKnowledge);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task JobWorker_PropagatesRuntimeFenceInsteadOfStrippingIt()
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new();
        PausedInvoker invoker = new();
        await using AgentKernel kernel = await Build(store, model, invoker: invoker);
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(agent, request);
        await invoker.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AgentExecutionSnapshot before = await Read(store);
        Assert.Contains(job.JobId, before.Admission!.Boundary!.RuntimeReferences.JobIds);
        Assert.Equal(ExecutionActivationDeliveryKind.Job, before.Admission.EntryReceipt!.DeliveryKind);
        await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(before), "job-exit"));
        invoker.Resume.TrySetResult();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        AgentRunJobDescriptor? current;
        do
        {
            await Task.Delay(10, timeout.Token);
            current = await ((IAgentRunJobStore)store).GetAsync(job.JobId, timeout.Token);
        } while (current?.Status == AgentRunJobStatus.Running || current?.Status == AgentRunJobStatus.Queued);
        Assert.Equal(0, model.Calls);
        Assert.Equal(ExecutionAdmissionPhase.Activated, (await Read(store)).Admission!.Phase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedApprovalResume_PropagatesFenceAndNeverCreatesOriginalToolExecution(bool jobBacked)
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new(toolFirst: true);
        Executor executor = new();
        PausedInvoker invoker = new(skipCalls: 1);
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(model).WithToolCatalog(new StaticToolCatalog([Tool with { RequiresConfirmation = true }]))
            .WithToolExecutor(executor).WithModelInvocationExecutor(invoker).BuildAsync();
        AgentProfile agent = Agent();
        AgentRunResult waiting = await kernel.RunAsync(agent, new AgentRunRequest(Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "needs approval"), "thread", Options: new AgentRunOptions("run")));
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(waiting.PendingApproval);
        IAgentExecutionAdmissionStore executions = store;
        await executions.CreateAsync(new(Scope, "execution", "goal", "thread"));
        await executions.UpdateCasAsync(new(Scope, "execution", 1, AgentExecutionLifecycleState.WaitingForApproval,
            new(["run"], waiting.Checkpoint!.CheckpointId, [], [approval.ApprovalId], [], [], true)));
        ExecutionAdmissionWriteResult reservation = await executions.TryReserveAdmissionAsync(new(Scope, "execution", 2, "admission", "run"));
        long generation = reservation.Claim!.ExecutionVersion;
        Assert.Equal(ExecutionAdmissionDisposition.Ready, (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(
            new(Scope, "execution", 3, "admission", generation, "run", "thread", ExecutionActivationKind.ApprovalResume, approval.ApprovalId))).Disposition);
        ApprovalResumeRequest request = new(Scope.SessionId, "thread", approval.ApprovalId, ApprovalDecisionKind.Rejected);
        ExecutionAdmissionTransitionResult activation = await kernel.TryActivateAgentExecutionAdmissionAsync(
            new(Scope, "execution", 4, "admission", generation, "run", ExecutionAdmissionPhase.Ready,
                "activation", AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, request), "thread",
                ExecutionActivationKind.ApprovalResume, approval.ApprovalId));
        request = request with { ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(activation.Claim!.ActivationReceipt!) };
        Task<AgentRunResult>? direct = null;
        if (jobBacked) await kernel.SubmitResumeApprovalAsync(agent, request);
        else direct = kernel.ResumeApprovalAsync(agent, request);
        await invoker.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AgentExecutionSnapshot before = await Read(store);
        Assert.Contains(before.Admission!.Boundary!.WorkItems,
            item => item.Kind == ExecutionWorkKind.ApprovalContinuation && item.Outcome == ExecutionWorkOutcome.Settled);
        Assert.Contains(approval.ApprovalId, before.Admission.Boundary.RuntimeReferences.ApprovalIds);
        await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(before), "approval-exit"));
        invoker.Resume.TrySetResult();
        if (direct is not null) await Assert.ThrowsAsync<InvalidOperationException>(() => direct);
        // Dispose waits for the Job worker when this is a durable delivery.
        await kernel.DisposeAsync();
        Assert.Equal(1, model.Calls);
        Assert.Equal(0, executor.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: "thread")));
        Assert.Equal(ApprovalDecisionKind.Rejected,
            (await ((IApprovalStore)store).GetResolutionAsync(approval.ApprovalId))!.Decision);
    }

    [Fact]
    public async Task ProviderRetry_IsNewDispatchAndIsBlockedAfterBeginHandoff()
    {
        InMemoryAgentRuntimeStore store = new();
        Model model = new(failFirst: true);
        TaskCompletionSource delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DefaultModelInvocationExecutor invoker = new(new ModelInvocationPolicy(MaxAttempts: 2),
            delayAsync: (_, _) => { delayed.TrySetResult(); return resume.Task; });
        await using AgentKernel kernel = await Build(store, model, invoker: invoker);
        AgentProfile agent = Agent();
        AgentRunRequest request = await Prepare(store, kernel, agent);
        Task<AgentRunResult> running = kernel.RunAsync(agent, request);
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ((IAgentExecutionBoundaryStore)store).BeginHandoffAsync(new(
            ExecutionBoundaryRules.CreateFence(await Read(store)), "retry-exit"));
        resume.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Equal(1, model.Calls);
    }

    private static AgentProfile Agent() => AgentProfile.CreateBasic(Scope.AgentId, "Boundary", "Boundary runtime tests.");

    private static Task<AgentKernel> Build(InMemoryAgentRuntimeStore store, Model model,
        Executor? executor = null, IToolExecutionPipeline? pipeline = null, IModelInvocationExecutor? invoker = null)
    {
        AgentKernelBuilder builder = AgentKernelBuilder.Create().WithInMemoryRuntimeStore(store)
            .WithModelClient(model).WithToolCatalog(new StaticToolCatalog([Tool])).WithToolExecutor(executor ?? new());
        if (pipeline is not null) builder.WithToolExecutionPipeline(pipeline);
        if (invoker is not null) builder.WithModelInvocationExecutor(invoker);
        return builder.BuildAsync();
    }

    private static Task<AgentExecutionSnapshot> Read(InMemoryAgentRuntimeStore store) => ReadCore(store);
    private static async Task<AgentExecutionSnapshot> ReadCore(InMemoryAgentRuntimeStore store) =>
        Assert.IsType<AgentExecutionSnapshot>(await ((IAgentExecutionStore)store).GetAsync(Scope, "execution"));

    private static async Task<AgentRunRequest> Prepare(InMemoryAgentRuntimeStore store, AgentKernel kernel, AgentProfile agent)
    {
        IAgentExecutionAdmissionStore executions = store;
        SessionDescriptor session = await store.GetOrCreateSessionAsync(Scope.SessionId, agent);
        await store.GetOrCreateAsync(session, "thread");
        WorkflowCheckpoint checkpoint = new("initial-checkpoint", "thread", Scope.SessionId, Scope.AgentId,
            0, WorkflowCheckpointKind.ToolExecuted, DateTimeOffset.UtcNow);
        await store.SaveCheckpointAsync(checkpoint);
        await executions.CreateAsync(new(Scope, "execution", "goal", "thread"));
        await executions.UpdateCasAsync(new(Scope, "execution", 1, AgentExecutionLifecycleState.Active,
            new(["run"], checkpoint.CheckpointId, [], [], [], [], true)));
        ExecutionAdmissionWriteResult reservation = await executions.TryReserveAdmissionAsync(new(Scope, "execution", 2, "admission", "run"));
        long generation = reservation.Claim!.ExecutionVersion;
        Assert.Equal(ExecutionAdmissionDisposition.Ready, (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(
            new(Scope, "execution", 3, "admission", generation, "run", "thread"))).Disposition);
        AgentRunRequest request = new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "test"),
            "thread", Options: new AgentRunOptions("run"));
        ExecutionAdmissionTransitionResult activation = await kernel.TryActivateAgentExecutionAdmissionAsync(
            new(Scope, "execution", 4, "admission", generation, "run", ExecutionAdmissionPhase.Ready,
                "activation", AgentExecutionActivationPayloadIdentity.ForRun(agent, request), "thread"));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(activation.Claim?.ActivationReceipt);
        return request with { Options = request.Options! with { ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt) } };
    }

    private sealed class Model(bool toolFirst = false, bool failFirst = false) : IModelClient
    {
        public int Calls;
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref Calls);
            if (failFirst && call == 1) throw new TimeoutException("Provider attempt outcome unavailable.");
            ToolCall[] tools = toolFirst && call == 1 ? [new("call", Tool.ToolId, "{}")] : [];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, tools.Length == 0 ? "done" : "", toolCalls: tools), tools));
        }
    }

    private sealed class Executor(bool pause = false) : IToolExecutor
    {
        public int Calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            if (pause) await Resume.Task;
            return new(call.CallId, call.ToolId, true, "observed");
        }
    }

    private sealed class PausedMiddleware(bool suppressContextFlow = false) : IToolExecutionMiddleware
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            Paused.TrySetResult();
            await Resume.Task;
            if (suppressContextFlow)
            {
                Task<ToolResult> detached;
                using (ExecutionContext.SuppressFlow()) detached = Task.Run(() => next(context, cancellationToken));
                return await detached;
            }
            return await next(context, cancellationToken);
        }
    }

    private sealed class PausedInvoker(int skipCalls = 0, bool suppressContextFlow = false) : IModelInvocationExecutor
    {
        private int _calls;
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(IModelClient model, ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) <= skipCalls)
                return await model.CompleteAsync(request, cancellationToken);
            Paused.TrySetResult();
            await Resume.Task;
            if (suppressContextFlow)
            {
                Task<ModelCompletionResponse> detached;
                using (ExecutionContext.SuppressFlow()) detached = Task.Run(() => model.CompleteAsync(request, cancellationToken));
                return await detached;
            }
            return await model.CompleteAsync(request, cancellationToken);
        }
        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(IStreamingModelClient model,
            ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            model.CompleteStreamingAsync(request, cancellationToken);
    }
}
