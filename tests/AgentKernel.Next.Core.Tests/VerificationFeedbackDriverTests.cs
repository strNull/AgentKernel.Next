using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationFeedbackDriverTests
{
    [Fact]
    public async Task DriveProjectionIncludesExactFeedbackOrigin_WithoutVerificationOrDispatch()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        AgentExecutionSnapshot before = await f.StartAsync();
        ExecutionVerificationAdvanceResult next = await f.AdvanceAsync(before);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.JobSubmitted, next.Disposition);
        await f.WaitAsync(next.Job!.JobId);
        AgentExecutionSnapshot settled = await f.CurrentAsync();
        int evaluations = f.Host.Evaluations;
        int modelCalls = f.Model.Calls;
        int toolCalls = f.Tool.Calls;
        AgentExecutionDriveSnapshot projection = Assert.IsType<AgentExecutionDriveSnapshot>(
            await f.Kernel.GetAgentExecutionDriveSnapshotAsync(VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId));
        Assert.Equal(ExecutionBudgetActivationOrigin.VerificationFeedback, projection.Origin);
        VerificationFeedbackActivationProof proof = Assert.IsType<VerificationFeedbackActivationProof>(projection.VerificationFeedback);
        Assert.Equal(settled.Admission!.AdmissionId, proof.CurrentAdmissionId);
        Assert.Equal(settled.Admission.ActivationReceipt!.ActivationId, proof.CurrentActivationId);
        Assert.Equal(next.Job.JobId, projection.CurrentJob!.JobId);
        Assert.Equal(JsonSerializer.Serialize(settled), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(evaluations, f.Host.Evaluations);
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
    }

    [Fact]
    public async Task ReadsNeverVerify_ExplicitStartupDiscoversStoredCandidate()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        await f.ReopenAsync();
        await f.Kernel.GetAgentExecutionDriveSnapshotAsync(VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId);
        await f.Kernel.GetAgentExecutionVerificationFeedbackAsync(VerificationFeedbackFixture.Scope,
            VerificationFeedbackFixture.ExecutionId, "absent");
        await f.Kernel.DiagnoseAgentExecutionTerminalizationAsync(VerificationFeedbackFixture.Scope,
            VerificationFeedbackFixture.ExecutionId, "absent");
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));

        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        Assert.Equal(ExecutionBudgetDriverStartDisposition.Started, started.Disposition);
        await using IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        await WaitUntilAsync(async () => (await f.CurrentAsync()).Terminalization is not null && f.Host.Confirms == 1);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
    }

    [Fact]
    public async Task ExistingCompletionWake_VerifiesWithoutAnotherDriverOrRun()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 8);
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        await using IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        await f.StartAsync();
        await WaitUntilAsync(async () => (await f.CurrentAsync()).Terminalization is not null && f.Host.Confirms == 1);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots((await f.CurrentAsync()).IterationBudget!));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task DriverBoundFeedbackRunsOnce_ThenSemanticNoProgressStops()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        await f.StartAsync();
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        try
        {
            await WaitUntilAsync(async () => (await f.JobsAsync()).Count == 2 &&
                (await f.CurrentAsync()).Admission?.Phase == ExecutionAdmissionPhase.Closed && f.Host.Evaluations == 2);
        }
        finally { await handle.DisposeAsync(); }
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget!));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Null(after.Terminalization);
        Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100)), m => m.Role == MessageRole.User);
        await f.Kernel.GetAgentExecutionDriveSnapshotAsync(VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId);
        Assert.Equal(2, f.Host.Evaluations);
    }

    [Fact]
    public async Task StartupFindsPreparedOriginalBeforePendingTerminationGate()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionTerminalizationRequest original = f.Host.Prepared!.Request;
        await f.ReopenAsync();
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        await using IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        await WaitUntilAsync(async () => (await f.CurrentAsync()).Terminalization is not null && f.Host.Confirms == 1);
        Assert.Equal(original, (await f.CurrentAsync()).Terminalization!.Request);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Single(await f.JobsAsync());
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        while (!await predicate()) await Task.Delay(25, timeout.Token);
    }
}
