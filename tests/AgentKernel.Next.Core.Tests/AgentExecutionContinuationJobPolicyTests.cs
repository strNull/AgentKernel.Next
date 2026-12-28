using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionContinuationJobPolicyTests
{
    [Fact]
    public async Task ContinuationDeliveryFailure_DoesNotScheduleRetryEvenWhenLegacyPolicyAllowsIt()
    {
        IAgentRunJobStore store = new InMemoryAgentRuntimeStore();
        var payload = Payload();
        Assert.True(await store.CreateAsync(Descriptor(), payload));
        await using var runner = new DefaultAgentRunJobRunner(new NeverExecute(), store,
            retryPolicy: new AgentRunJobRetryPolicy(MaxAttempts: 3));
        await runner.DispatchQueuedAsync(new());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        AgentRunJobDescriptor current;
        do
        {
            await Task.Delay(10, timeout.Token);
            current = (await store.GetAsync("job", timeout.Token))!;
        } while (current.Status is AgentRunJobStatus.Queued or AgentRunJobStatus.Running);
        Assert.Equal(AgentRunJobStatus.Failed, current.Status);
        Assert.Equal(1, current.Attempt);
        Assert.Null(current.NextAttemptAtUtc);
        Assert.Empty(await runner.DispatchQueuedAsync(new()));
    }

    [Theory]
    [InlineData(AgentRunJobRecoveryAction.Requeue)]
    [InlineData(AgentRunJobRecoveryAction.MarkFailed)]
    public async Task ExpiredContinuationLease_IsNotChangedByGenericRecovery(AgentRunJobRecoveryAction action)
    {
        IAgentRunJobStore store = new InMemoryAgentRuntimeStore();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(await store.CreateAsync(Descriptor(), Payload()));
        AgentRunJobDescriptor acquired = (await store.TryAcquireAsync("job", "old-owner",
            TimeSpan.FromSeconds(1), now.AddMinutes(-1)))!;
        await using var runner = new DefaultAgentRunJobRunner(new NeverExecute(), store);
        Assert.Empty(await runner.RecoverAsync(new(action, now)));
        Assert.Equal(acquired, await store.GetAsync("job"));
    }

    private static AgentRunJobDescriptor Descriptor() => new("job", AgentRunJobKind.Run,
        AgentRunJobStatus.Queued, "agent", "session", "thread", DateTimeOffset.UtcNow);

    private static AgentRunJobPayload Payload()
    {
        var fence = new AgentExecutionActivationFence("execution", "admission", 3, 5, "job",
            "activation", "identity", "thread", ExecutionActivationKind.Run)
            { ContinuationRequestId = "request" };
        return new("job", AgentRunJobKind.Run, AgentProfile.CreateBasic("agent", "Agent", "Test"),
            new AgentRunRequest("session", MultimodalMessageFactory.Text(MessageRole.User, "continue"),
                "thread", Options: new AgentRunOptions("job") { ExecutionAdmission = fence }));
    }

    private sealed class NeverExecute : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(AgentProfile agent, AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No activation coordinator is configured; dispatch must fail before Run.");
        public Task<AgentRunResult> ResumeApprovalAsync(AgentProfile agent, ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected approval execution.");
    }
}
