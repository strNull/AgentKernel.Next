using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionStartCoordinatorTests
{
    private static readonly AgentExecutionScope Scope = new("start-session", "start-agent");

    [Fact]
    public async Task FreshExecution_RequiresStart_NotNormalResume_AndSubmissionDoesNotRunWorker()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionContinuationResult invalid = await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "resume", 1,
            "nonexistent-boundary", ExecutionContinuationIntent.NormalResume, f.Agent, f.Request.RunRequest));
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, invalid.Disposition);
        Assert.Empty(await f.JobListAsync());
        Assert.Equal(1, (await f.CurrentAsync()).Record.Version);

        AgentExecutionStartResult started = await f.Kernel.StartAgentExecutionAsync(f.Request);
        Assert.True(started.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(",", started.Issues));
        Assert.Equal(AgentRunJobStatus.Queued, started.Job!.Status);
        Assert.Equal(0, f.Model.Calls);
        Assert.Null((await f.CurrentAsync()).Admission?.Boundary?.ExitReceipt);
        long version = (await f.CurrentAsync()).Record.Version;
        f.Kernel.ExecutionStartCoordinator!.Observer = _ => throw new InvalidOperationException("Submitted retry must not advance again");
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(started.Request, retry.Request);
        Assert.Equal(started.Job.JobId, retry.Job!.JobId);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Single(await f.JobListAsync());
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    [InlineData((int)ExecutionContinuationStage.JobSubmitted)]
    public async Task CrashAtAThroughE_RetryPreservesDurableIdentities(int stageValue)
    {
        await using Fixture f = await Fixture.CreateAsync();
        bool crashed = false;
        int submissions = 0;
        f.Kernel.ExecutionStartCoordinator!.Observer = stage =>
        {
            if (stage == ExecutionContinuationStage.Submitting) submissions++;
            if (!crashed && stage == (ExecutionContinuationStage)stageValue)
            {
                crashed = true;
                throw new IOException("Injected process loss after durable operation");
            }
            return Task.CompletedTask;
        };
        try { await f.Kernel.StartAgentExecutionAsync(f.Request); } catch (IOException) { }
        Assert.True(crashed);
        AgentExecutionStartResult diagnosis = await f.Kernel.DiagnoseAgentExecutionStartAsync(Scope, "execution", "start");
        ExecutionStartRecord bound = Assert.IsType<ExecutionStartRecord>(diagnosis.Request);
        f.Kernel.ExecutionStartCoordinator.Observer = stage =>
        {
            if (stage == ExecutionContinuationStage.Submitting) submissions++;
            return Task.CompletedTask;
        };
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(bound.Plan, retry.Request!.Plan);
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.Equal(bound.Plan.AdmissionId, snapshot.Admission!.AdmissionId);
        Assert.Equal(bound.Plan.RunId, snapshot.Admission.RunId);
        Assert.Equal(bound.Plan.ActivationId, snapshot.Admission.ActivationReceipt!.ActivationId);
        Assert.Single(await f.JobListAsync());
        Assert.Equal(1, submissions);
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task F_ActualWorkerInsideModel_RetryDoesNotSubmitOrReplaceLease()
    {
        await using Fixture f = await Fixture.CreateAsync(actualWorker: true);
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(f.Request);
        try
        {
            await f.Kernel.DispatchQueuedJobsAsync(new());
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentRunJobDescriptor before = (await ((IAgentRunJobStore)f.Store).GetAsync(first.Job!.JobId))!;
            f.Kernel.ExecutionStartCoordinator!.Observer = _ => throw new InvalidOperationException("No activation on retry");
            AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Request);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
            Assert.Equal(first.Job.JobId, retry.Job!.JobId);
            Assert.Equal(before.OwnerId, retry.Job.OwnerId);
            Assert.Equal(before.Attempt, retry.Job.Attempt);
            Assert.Equal(AgentRunJobStatus.Running, retry.Job.Status);
            Assert.Equal(1, f.Model.Calls);
            Assert.Single(await f.JobListAsync());
        }
        finally { f.Model.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ActualWorkerInsideTool_DiagnosisAndRetryPreserveLiveDelivery_ThenWaitForApproval()
    {
        await using Fixture f = await Fixture.CreateAsync(actualWorker: true, holdInsideTool: true);
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(f.Request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        try
        {
            await f.Kernel.DispatchQueuedJobsAsync(new());
            await f.Tools.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot before = await f.CurrentAsync();
            AgentRunJobDescriptor beforeJob = Assert.IsType<AgentRunJobDescriptor>(
                await ((IAgentRunJobStore)f.Store).GetAsync(first.Job!.JobId));
            ToolExecutionState effect = Assert.Single(await ((IToolExecutionStateStore)f.Store)
                .QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
            Assert.Equal(ToolExecutionLifecycleState.Started, effect.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
            Assert.Equal(first.Request!.Plan.RunId, effect.Preparation.RunId);
            Assert.Equal(ToolExecutionSourceKind.Direct, effect.Preparation.SourceKind);
            Assert.NotNull(effect.StartClaimId);
            Assert.Null(effect.Result);
            Assert.Equal(AgentRunJobStatus.Running, beforeJob.Status);
            Assert.False(string.IsNullOrWhiteSpace(beforeJob.OwnerId));
            Assert.True(beforeJob.LeaseUntilUtc > DateTimeOffset.UtcNow);
            Assert.True(beforeJob.Attempt > 0);
            Assert.Contains(before.Admission!.Boundary!.WorkItems,
                item => item.Kind == ExecutionWorkKind.Tool && item.Outcome == ExecutionWorkOutcome.InFlight);
            string beforeAuthority = JsonSerializer.Serialize(before);
            string beforeJobAuthority = JsonSerializer.Serialize(beforeJob);
            f.Kernel.ExecutionStartCoordinator!.Observer = _ =>
                throw new InvalidOperationException("A live delivery must not be activated or submitted again.");

            AgentExecutionStartResult diagnosis = await f.Kernel.DiagnoseAgentExecutionStartAsync(Scope, "execution", "start");
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, diagnosis.Disposition);
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(diagnosis.Job));
            AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Request);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
            Assert.Equal(first.Request, retry.Request);
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(retry.Job));
            Assert.Equal(beforeAuthority, JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(beforeJobAuthority, JsonSerializer.Serialize(
                await ((IAgentRunJobStore)f.Store).GetAsync(beforeJob.JobId)));
            Assert.Equal(JsonSerializer.Serialize(effect), JsonSerializer.Serialize(
                await ((IToolExecutionStateStore)f.Store).GetToolExecutionStateAsync(effect.ExecutionId)));
            Assert.Single(await f.JobListAsync());
            Assert.Equal(1, f.Model.Calls);
            Assert.Equal(1, f.Tools.Calls);
        }
        finally { f.Tools.Release.TrySetResult(); }

        await f.WaitForJobAsync(first.Job!.JobId, AgentRunJobStatus.WaitingForApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.WaitingForApproval, waiting.Record.LifecycleState);
        Assert.Equal(ExecutionAdmissionPhase.Yielded, waiting.Admission!.Phase);
        Assert.Equal(ExecutionExitClassification.WaitingForApproval, waiting.AcceptedExitReceipt!.Classification);
        ToolExecutionState completed = Assert.Single(await ((IToolExecutionStateStore)f.Store)
            .QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, completed.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, completed.EffectKnowledge);
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(1, f.Tools.Calls);
    }

    [Fact]
    public async Task BoundStart_OtherRequestCannotTakeItsCrashWindow()
    {
        await using Fixture f = await Fixture.CreateAsync();
        TaskCompletionSource bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionStartCoordinator!.Observer = async stage =>
        {
            if (stage == ExecutionContinuationStage.Bound) { bound.TrySetResult(); await release.Task; }
        };
        Task<AgentExecutionStartResult> owner = f.Kernel.StartAgentExecutionAsync(f.Request);
        await bound.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            AgentExecutionStartResult loser = await f.Kernel.StartAgentExecutionAsync(f.Request with
            { StartRequestId = "other", ExpectedExecutionVersion = (await f.CurrentAsync()).Record.Version });
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, loser.Disposition);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, (await owner).Disposition);
        Assert.Single(await f.JobListAsync());
    }

    [Fact]
    public async Task SeparateJobAuthorityWithoutJointCapability_FailsBeforeRuntimeWork()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Jobs.AllowAcquire = true;
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Request);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition);
        await f.Kernel.DispatchQueuedJobsAsync(new());
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        AgentRunJobDescriptor? job;
        do
        {
            job = await ((IAgentRunJobStore)f.Store).GetAsync(submitted.Job!.JobId, timeout.Token);
            if (job?.Status == AgentRunJobStatus.Failed) break;
            await Task.Delay(10, timeout.Token);
        } while (true);
        Assert.Equal(0, f.Model.Calls);
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.Null(snapshot.AcceptedExitReceipt);
        Assert.Empty(snapshot.Admission!.Boundary?.WorkItems ?? []);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "cannot-resume",
                snapshot.Record.Version, "missing-receipt", ExecutionContinuationIntent.NormalResume,
                f.Agent, f.Request.RunRequest))).Disposition);
    }

    [Fact]
    public async Task SameRequestChangedInputConfigOrVersion_ConflictsWithoutMutation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.StartAgentExecutionAsync(f.Request)).Disposition);
        long version = (await f.CurrentAsync()).Record.Version;
        foreach (AgentExecutionStartRequest changed in new[]
        {
            f.Request with { RunRequest = f.Request.RunRequest with { UserMessage = MultimodalMessageFactory.Text(MessageRole.User, "changed") } },
            f.Request with { Agent = f.Agent with { SystemPrompt = "changed" } },
            f.Request with { ExpectedExecutionVersion = version },
            f.Request with { StartRequestId = "other" }
        })
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, (await f.Kernel.StartAgentExecutionAsync(changed)).Disposition);
        Assert.Equal(version, (await f.CurrentAsync()).Record.Version);
        Assert.Single(await f.JobListAsync());
    }

    [Fact]
    public async Task DiagnosisIsReadOnly_AndOtherScopeCannotStart()
    {
        await using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(AgentExecutionContinuationDisposition.Unknown,
            (await f.Kernel.DiagnoseAgentExecutionStartAsync(Scope, "execution", "absent")).Disposition);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.StartAgentExecutionAsync(f.Request with { Scope = new("other", Scope.AgentId) })).Disposition);
        Assert.Equal(1, (await f.CurrentAsync()).Record.Version);
        Assert.Empty(await f.JobListAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Start", "Test");
        public HoldingModel Model { get; } = new();
        public HoldingTool Tools { get; } = new();
        public HeldJobs Jobs { get; private set; } = null!;
        public AgentExecutionStartRequest Request { get; private set; } = null!;
        public static async Task<Fixture> CreateAsync(bool actualWorker = false, bool holdInsideTool = false)
        {
            Fixture f = new();
            f.Jobs = new(f.Store);
            f.Model.Hold = actualWorker && !holdInsideTool;
            f.Model.ToolThenApproval = holdInsideTool;
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store)
                .WithRunJobStore(actualWorker ? f.Store : f.Jobs)
                .WithModelClient(f.Model).WithToolExecutor(holdInsideTool ? f.Tools : new NeverTool())
                .WithToolCatalog(new StaticToolCatalog(holdInsideTool
                    ? [new ToolDefinition("test.low", "Low", "Synthetic gated effect", ToolRiskLevel.Low),
                       new ToolDefinition("test.approval", "Approval", "Synthetic next approval", ToolRiskLevel.High)]
                    : [])).BuildAsync();
            SessionDescriptor session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Store.GetOrCreateAsync(session, "thread");
            await ((IAgentExecutionStore)f.Store).CreateAsync(new(Scope, "execution", "goal", "thread"));
            f.Request = new(Scope, "execution", "start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial input"), "thread"));
            return f;
        }
        public async Task<AgentExecutionSnapshot> CurrentAsync() => (await ((IAgentExecutionStore)Store).GetAsync(Scope, "execution"))!;
        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobListAsync() => ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId));
        public async Task WaitForJobAsync(string jobId, AgentRunJobStatus expected)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            while (true)
            {
                AgentRunJobDescriptor? job = await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token);
                if (job?.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval)
                {
                    Assert.Equal(expected, job.Status);
                    return;
                }
                await Task.Delay(10, timeout.Token);
            }
        }
        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }

    internal sealed class HeldJobs(IAgentRunJobStore inner) : IAgentRunJobStore
    {
        public bool AllowAcquire { get; set; }
        public Task<bool> CreateAsync(AgentRunJobDescriptor job, AgentRunJobPayload payload, CancellationToken ct = default) => inner.CreateAsync(job, payload, ct);
        public Task<AgentRunJobDescriptor?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(AgentRunJobQuery query, CancellationToken ct = default) => inner.QueryAsync(query, ct);
        public Task<AgentRunJobPayload?> GetPayloadAsync(string id, CancellationToken ct = default) => inner.GetPayloadAsync(id, ct);
        public Task<AgentRunJobDescriptor?> TryAcquireAsync(string id, string owner, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => AllowAcquire ? inner.TryAcquireAsync(id, owner, duration, now, ct) : Task.FromResult<AgentRunJobDescriptor?>(null);
        public Task<AgentRunJobDescriptor> RenewLeaseAsync(AgentRunJobLeaseIdentity lease, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => inner.RenewLeaseAsync(lease, duration, now, ct);
        public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor job, AgentRunResult? result, DateTimeOffset now, CancellationToken ct = default) => inner.TryFinalizeAttemptAsync(lease, job, result, now, ct);
        public Task<AgentRunJobDescriptor?> TryRecoverAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor recovered, DateTimeOffset now, CancellationToken ct = default) => inner.TryRecoverAsync(observed, recovered, now, ct);
        public Task<AgentRunJobDescriptor?> TryRequestControlAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor requested, CancellationToken ct = default) => inner.TryRequestControlAsync(observed, requested, ct);
        public Task<AgentRunResult?> GetResultAsync(string id, CancellationToken ct = default) => inner.GetResultAsync(id, ct);
    }

    private sealed class HoldingModel : IModelClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool Hold { get; set; }
        public bool ToolThenApproval { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            if (Hold) await Release.Task.WaitAsync(cancellationToken);
            if (ToolThenApproval && Calls <= 2)
            {
                ToolCall call = new(Calls == 1 ? "low-call" : "approval-call",
                    Calls == 1 ? "test.low" : "test.approval", "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [call]), [call]);
            }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []);
        }
    }

    private sealed class HoldingTool : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(call.CallId, call.ToolId, true, "done");
        }
    }

    internal sealed class NeverTool : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Start must not execute a Tool in this test");
    }
}
