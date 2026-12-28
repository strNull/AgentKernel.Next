using System.Reflection;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationFeedbackGateTests
{
    [Fact]
    public async Task PublicContinuationRejectsForgedVerificationOriginBeforeReadingAuthorities()
    {
        AgentExecutionContinuationCoordinator coordinator = new(null!, null!, null!, null!, null!, null!, null!);
        AgentExecutionContinuationResult result = await coordinator.ContinueAsync(new(new("session", "agent"),
            "execution", "forged", 1, "exit", ExecutionContinuationIntent.VerificationFeedback,
            AgentProfile.CreateBasic("agent", "Agent", "System")), default);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
        Assert.Contains("continuation.automatic_origin_requires_budget_entry", result.Issues);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("outcome")]
    [InlineData("joint")]
    [InlineData("old-host")]
    [InlineData("backend")]
    public async Task InitialOptInRequiresFeatureBackendJointAuthorityAndExactHostBinding(string missing)
    {
        await using Fixture f = await Fixture.CreateAsync();
        IAgentExecutionIterationBudgetStore store = missing == "backend" ? new InMemoryAgentExecutionStore() : f.Store;
        AgentExecutionSnapshot current = missing == "backend"
            ? (await store.CreateAsync(new(Fixture.Scope, "execution", "goal", "thread"))).Snapshot!
            : await f.CurrentAsync();
        ExecutionBudgetStorageReadiness readiness = f.Readiness with { StorageIdentity = store.BudgetStoreDescriptor.StorageIdentity };
        f.Host.SupplyVerificationBinding = missing != "old-host";
        ExecutionBudgetAuthority authority = new(store, f.Store, f.Store, f.Host, f.Host, f.Model,
            f.Runtime, readiness, missing == "provider" ? null : f.Host,
            missing == "outcome" ? null : f.Host, missing != "joint");
        AgentExecutionStartRequest request = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { ExecutionIterationBudget = f.Policy } } };

        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.BindStartAsync(current, request,
            new("admission", "activation", "run"), "fingerprint", default));

        Assert.Null((await store.GetAsync(Fixture.Scope, "execution"))!.Start);
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Host.VerificationCalls);
    }

    [Fact]
    public async Task InitialOptInAcceptsExactFreshBindingWithoutCallingVerifier()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Host.ResolvedControlSources = [new(f.Start.StartRequestId, "run", f.Start.RunRequest.UserMessage)];
        ExecutionBudgetAuthority authority = new(f.Store, f.Store, f.Store, f.Host, f.Host, f.Model,
            f.Runtime, f.Readiness, f.Host, f.Host, true);
        AgentExecutionStartRequest request = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { ExecutionIterationBudget = f.Policy } } };

        Assert.NotNull(await authority.BindStartAsync(await f.CurrentAsync(), request,
            new("admission", "activation", "run"), "fingerprint", default));

        Assert.Null((await f.CurrentAsync()).Start);
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Host.VerificationCalls);
    }

    [Fact]
    public async Task InitialOptInRejectsDifferentIndependentlyResolvedHostControlContent()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Host.ResolvedControlSources = [new(f.Start.StartRequestId, "run",
            f.Start.RunRequest.UserMessage with { Parts = [new TextMessagePart("Different authoritative control")] })];
        ExecutionBudgetAuthority authority = new(f.Store, f.Store, f.Store, f.Host, f.Host, f.Model,
            f.Runtime, f.Readiness, f.Host, f.Host, true);
        AgentExecutionStartRequest request = f.Start with { RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { ExecutionIterationBudget = f.Policy } } };

        AgentExecutionSnapshot current = await f.CurrentAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.BindStartAsync(current, request,
            new("admission", "activation", "run"), "fingerprint", default));

        Assert.Null((await f.CurrentAsync()).Start);
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Host.VerificationCalls);
    }

    [Fact]
    public async Task NeedVerificationRequiresActualSettledJobAndNeverQualifiesAsBudgetExhaustion()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await f.RunCandidateAsync();
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.True(await f.Kernel.ExecutionContinuationCoordinator!.IsVerificationBoundaryAsync(snapshot, default));
        Assert.False(await f.Kernel.ExecutionContinuationCoordinator.IsBudgetBoundaryAsync(snapshot, default));
        Assert.Equal(2, f.Model.Calls);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("checkpoint")]
    [InlineData("stop-reason")]
    [InlineData("payload")]
    [InlineData("fence")]
    [InlineData("lease")]
    public async Task ContradictoryJobEvidenceCannotAuthorizeVerification(string mutation)
    {
        await using Fixture f = await Fixture.CreateAsync();
        await f.RunCandidateAsync();
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        IAgentRunJobStore jobs = DispatchProxy.Create<IAgentRunJobStore, MutatingJobs>();
        MutatingJobs proxy = (MutatingJobs)jobs;
        proxy.Inner = f.Store;
        proxy.Mutation = mutation;
        AgentExecutionContinuationCoordinator coordinator = new(f.Store, f.Kernel.ExecutionBoundaryCoordinator!,
            f.Kernel.ExecutionAdmissionCoordinator!, jobs, null!, f.Store, f.Store);

        Assert.False(await coordinator.IsVerificationBoundaryAsync(snapshot, default));
        Assert.Single(snapshot.IterationBudget!.Reservations);
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(0, f.Host.VerificationCalls);
    }

    public class MutatingJobs : DispatchProxy
    {
        internal IAgentRunJobStore Inner { get; set; } = null!;
        internal string Mutation { get; set; } = "";
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name == nameof(IAgentRunJobStore.GetResultAsync)) return ResultAsync((Task<AgentRunResult?>)result!);
            if (targetMethod.Name == nameof(IAgentRunJobStore.GetPayloadAsync)) return PayloadAsync((Task<AgentRunJobPayload?>)result!);
            if (targetMethod.Name == nameof(IAgentRunJobStore.GetAsync)) return JobAsync((Task<AgentRunJobDescriptor?>)result!);
            return result;
        }
        private async Task<AgentRunResult?> ResultAsync(Task<AgentRunResult?> task)
        {
            AgentRunResult? result = await task;
            return result is null ? null : Mutation switch
            {
                "completed" => result with { IsCompleted = true },
                "checkpoint" => result with { Checkpoint = null },
                "stop-reason" => result with { GoalContinuity = result.GoalContinuity! with { StopReason = GoalContinuityStopReason.BudgetExhausted } },
                _ => result
            };
        }
        private async Task<AgentRunJobPayload?> PayloadAsync(Task<AgentRunJobPayload?> task)
        {
            AgentRunJobPayload? payload = await task;
            if (payload?.RunRequest is not { } run) return payload;
            return Mutation switch
            {
                "payload" => payload with { RunRequest = run with { UserMessage = MultimodalMessageFactory.Text(MessageRole.User, "forged control") } },
                "fence" => payload with { RunRequest = run with { Options = run.Options! with
                    { ExecutionAdmission = run.Options!.ExecutionAdmission! with { StartRequestId = "forged-owner" } } } },
                _ => payload
            };
        }
        private async Task<AgentRunJobDescriptor?> JobAsync(Task<AgentRunJobDescriptor?> task)
        {
            AgentRunJobDescriptor? job = await task;
            return Mutation == "lease" && job is not null ? job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(1) } : job;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("verification-gate-session", "verification-gate-agent");
        private readonly string _root = Path.Combine(Path.GetTempPath(), "verification-gates-" + Guid.NewGuid().ToString("N"));
        internal FileSystemAgentStore Store { get; private set; } = null!;
        internal AgentKernel Kernel { get; private set; } = null!;
        internal CandidateModel Model { get; } = new();
        internal Host Host { get; } = new();
        internal ExecutionBudgetRuntimeBinding Runtime { get; private set; } = null!;
        internal ExecutionBudgetStorageReadiness Readiness { get; private set; } = null!;
        internal AgentExecutionStartRequest Start { get; private set; } = null!;
        internal ExecutionIterationBudgetPolicy Policy { get; } = new(24, "budget-authorization", "v1")
        { VerificationFeedbackPolicy = new("verification-authorization", "v1", "host", "criteria", "v1", "criteria-hash", "verifier", "v1", "grant", "v1") };

        internal static async Task<Fixture> CreateAsync()
        {
            Fixture f = new();
            f.Store = new(f._root);
            f.Runtime = new("test", "candidate", ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "model-v1", "runtime-v1");
            f.Readiness = new(((IAgentExecutionIterationBudgetStore)f.Store).BudgetStoreDescriptor.StorageIdentity,
                "isolated-tests", "test-only", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
            f.Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(f.Store).WithModelClient(f.Model)
                .WithToolExecutor(new UnexpectedExecutor()).WithToolCatalog(new StaticToolCatalog([]))
                .WithGoalContinuityContextProvider(f.Host).WithExecutionContinuationAuthorizationProvider(f.Host)
                .WithExecutionBudgetRuntimeBinding(f.Runtime).WithExecutionBudgetStorageReadiness(f.Readiness).BuildAsync();
            AgentProfile agent = AgentProfile.CreateBasic(Scope.AgentId, "Agent", "Keep the original goal.", new(MaxToolIterations: 8));
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, "thread");
            await f.Kernel.CreateAgentExecutionAsync(new(Scope, "execution", "goal", "thread"));
            f.Start = new(Scope, "execution", "start", 1, agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Produce the requested candidate."), "thread",
                    Options: new() { GoalContinuity = new(), ExecutionIterationBudget = f.Policy with { VerificationFeedbackPolicy = null } }));
            return f;
        }
        internal async Task<AgentExecutionSnapshot> CurrentAsync() => (await ((IAgentExecutionStore)Store).GetAsync(Scope, "execution"))!;
        internal async Task RunCandidateAsync()
        {
            AgentExecutionStartResult started = await Kernel.StartAgentExecutionAsync(Start);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, started.Disposition);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            while (true)
            {
                AgentRunJobDescriptor? job = await Kernel.GetJobAsync(started.Job!.JobId, timeout.Token);
                if (job?.CompletedAtUtc is not null && job.LeaseUntilUtc is null)
                {
                    Assert.Null(job.Error);
                    AgentRunResult? result = await Kernel.GetJobResultAsync(job.JobId, timeout.Token);
                    Assert.Equal(GoalContinuityStopReason.NeedVerification, result!.GoalContinuity!.StopReason);
                    return;
                }
                await Task.Delay(10, timeout.Token);
            }
        }
        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private sealed class CandidateModel : IModelClient, IModelClientCapabilityProvider
    {
        internal int Calls;
        public ModelClientCapabilities Capabilities { get; } = new("test", "candidate");
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            string text = request.ResponseFormat?.Name == "goal_continuity_assessment_v1"
                ? "{\"recommendation\":\"return\",\"toolExecutionIds\":[],\"nextStep\":\"\",\"reasonCode\":\"candidate.ready\"}"
                : "Candidate result.";
            return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, text), []));
        }
    }

    private sealed class UnexpectedExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Gate verification must never dispatch a Tool.");
    }

    private sealed class Host : IGoalContinuityContextProvider, IExecutionContinuationAuthorizationProvider,
        IExecutionOutcomeVerificationProvider, IExecutionVerifiedOutcomeHost
    {
        internal bool SupplyVerificationBinding { get; set; } = true;
        internal IReadOnlyList<GoalContinuityControlSource>? ResolvedControlSources { get; set; }
        internal int VerificationCalls;
        public Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoalContinuityContext?>(new(request.AgentExecutionId, request.GoalAnchorRef, "goal", "v1", "control", "v1", "Original goal", []));
        public Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(ExecutionContinuationAuthorizationRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult<ExecutionContinuationAuthorizationSnapshot?>(
                new(request.Scope, request.AgentExecutionId, request.StartRequestId, request.Policy.AuthorizationSourceRef,
                    request.Policy.AuthorizationRevision, request.PolicyFingerprint, ExecutionContinuationAuthorizationDisposition.Allowed,
                    "goal", "v1", "control", "v1", "permission-v1", "environment-v1", "model-v1", "runtime-v1")
                { VerificationFeedbackBinding = SupplyVerificationBinding && request.Policy.VerificationFeedbackPolicy is { } policy
                    ? new(ExecutionVerificationFeedbackRules.PolicyIdentity(policy),
                        ExecutionVerificationFeedbackRules.ControlChainIdentity(ResolvedControlSources ?? request.GoalContext.ControlSources)) : null });
        public Task<ExecutionVerificationEvaluationResult> GetOrEvaluateStoredEvidenceAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default)
        { VerificationCalls++; throw new InvalidOperationException("These gate tests must not evaluate evidence."); }
        public Task<ExecutionVerificationPreparedOutcomeResult> GetPreparedOutcomeAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ExecutionVerificationPreparedOutcomeResult> PrepareAsync(ExecutionVerificationFeedback feedback,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PreparedTerminalizationAuthorizationResult> AuthorizePreparedSubmissionAsync(PreparedTerminalizationAuthorizationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ConfirmCommittedAsync(ExecutionVerificationPreparedOutcome outcome, AgentExecutionTerminalizationRecord receipt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
