using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class BudgetCoordinatorBindingTests
{
    private static readonly AgentExecutionScope Scope = new("budget-entry-session", "budget-entry-agent");
    private static readonly ExecutionIterationBudgetPolicy Policy = new(24, "initial-authorization", "revision-1");

    [Fact]
    public async Task PublicContinuation_CannotForgeAutomaticOrigin_AndDoesNotReadOrWriteAuthorities()
    {
        // A forged public origin is refused even before any backing authority can be accessed.
        var coordinator = new AgentExecutionContinuationCoordinator(null!, null!, null!, null!, null!, null!, null);
        var request = new AgentExecutionContinuationRequest(Scope, "execution", "forged-segment", 1, "exit",
            ExecutionContinuationIntent.BudgetSegment, Agent(), Run());
        AgentExecutionContinuationResult result = await coordinator.ContinueAsync(request, default);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
        Assert.Contains("continuation.automatic_origin_requires_budget_entry", result.Issues);
        Assert.Null(result.Request);
        Assert.Null(result.Job);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptedInStart_WithoutFreshAuthorizationCannotBindOrSubmit(bool includeGoalPolicy)
    {
        await using Fixture f = await Fixture.OpenAsync();
        AgentExecutionStartRequest request = f.Start with
        {
            RunRequest = f.Start.RunRequest with { Options = new AgentRunOptions
            {
                ExecutionIterationBudget = Policy,
                GoalContinuity = includeGoalPolicy ? new() : null
            } }
        };
        string before = JsonSerializer.Serialize(await f.SnapshotAsync());
        AgentExecutionStartResult result = await f.Kernel.StartAgentExecutionAsync(request);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Null(result.Request);
        Assert.Null(result.Job);
        Assert.Equal(before, JsonSerializer.Serialize(await f.SnapshotAsync()));
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task ExistingLegacyStart_CannotAcquireBudgetThroughRetryOrLaterNormalResume()
    {
        await using Fixture f = await Fixture.OpenAsync();
        AgentExecutionStartResult first = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, first.Disposition);
        AgentExecutionSnapshot snapshot = await f.SnapshotAsync();
        Assert.Null(snapshot.IterationBudget);
        string before = JsonSerializer.Serialize(snapshot);
        AgentRunRequest injected = f.Start.RunRequest with { Options = new AgentRunOptions { ExecutionIterationBudget = Policy } };
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Start with { RunRequest = injected });
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, retry.Disposition);
        AgentExecutionContinuationResult normal = await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "normal",
            snapshot.Record.Version, "not-an-exit", ExecutionContinuationIntent.NormalResume, f.Start.Agent, injected));
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, normal.Disposition);
        Assert.Contains("continuation.iteration_budget_policy_conflict", normal.Issues);
        Assert.Equal(before, JsonSerializer.Serialize(await f.SnapshotAsync()));
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public void ActivationIdentity_SealsBudgetFields_AndAbsentPolicyPreservesLegacyIdentityAndPayload()
    {
        AgentProfile agent = Agent();
        AgentRunRequest legacy = Run() with { Options = new AgentRunOptions { RunId = "run" } };
        AgentRunRequest explicitNull = legacy with { Options = legacy.Options! with { ExecutionIterationBudget = null } };
        Assert.Equal(AgentExecutionActivationPayloadIdentity.ForRun(agent, legacy),
            AgentExecutionActivationPayloadIdentity.ForRun(agent, explicitNull));
        Assert.Equal(JsonSerializer.Serialize(legacy.Options), JsonSerializer.Serialize(explicitNull.Options));
        Assert.DoesNotContain("ExecutionIterationBudget", JsonSerializer.Serialize(legacy.Options));
        AgentRunRequest optedIn = legacy with { Options = legacy.Options! with { ExecutionIterationBudget = Policy } };
        string identity = AgentExecutionActivationPayloadIdentity.ForRun(agent, optedIn);
        Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(agent, legacy), identity);
        foreach (ExecutionIterationBudgetPolicy changed in new[]
        {
            Policy with { MaxTotalIterationSlots = 32 },
            Policy with { AuthorizationSourceRef = "different-source" },
            Policy with { AuthorizationRevision = "different-revision" }
        })
            Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(agent,
                optedIn with { Options = optedIn.Options! with { ExecutionIterationBudget = changed } }));
    }

    private static AgentProfile Agent() => AgentProfile.CreateBasic(Scope.AgentId, "Budget binding", "Synthetic test");
    private static AgentRunRequest Run() => new(Scope.SessionId,
        MultimodalMessageFactory.Text(MessageRole.User, "Synthetic initial goal"), "thread");

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public NeverModel Model { get; } = new();
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentExecutionStartRequest Start { get; } = new(Scope, "execution", "start", 1, Agent(), Run());
        public static async Task<Fixture> OpenAsync()
        {
            Fixture f = new();
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store)
                .WithRunJobStore(new AgentExecutionStartCoordinatorTests.HeldJobs(f.Store))
                .WithModelClient(f.Model).WithToolExecutor(new AgentExecutionStartCoordinatorTests.NeverTool())
                .WithToolCatalog(new StaticToolCatalog([])).BuildAsync();
            SessionDescriptor session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Start.Agent);
            await f.Store.GetOrCreateAsync(session, "thread");
            await ((IAgentExecutionStore)f.Store).CreateAsync(new(Scope, "execution", "goal", "thread"));
            return f;
        }
        public async Task<AgentExecutionSnapshot> SnapshotAsync() =>
            (await ((IAgentExecutionStore)Store).GetAsync(Scope, "execution"))!;
        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }

    private sealed class NeverModel : IModelClient
    {
        public int Calls { get; private set; }
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("This test must not invoke a model.");
        }
    }
}
