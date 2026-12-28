using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using static AgentKernel.Next.Core.Tests.ManagedExternalInputTestFixture;

namespace AgentKernel.Next.Core.Tests;

public sealed class ManagedExternalInputObservationTests
{
    [Fact]
    public async Task DriveObservesWaitingAndResumedDeliveries_WithoutChangingAuthority()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        string before = JsonSerializer.Serialize(waiting);
        AgentExecutionDriveSnapshot waitingView = Assert.IsType<AgentExecutionDriveSnapshot>(
            await f.Kernel.GetAgentExecutionDriveSnapshotAsync(Scope, ExecutionId));
        Assert.Equal(AgentExecutionDriveObservationState.Submitted, waitingView.ObservationState);
        Assert.Equal(AgentRunJobStatus.WaitingForExternalInput, waitingView.CurrentJob!.Status);
        Assert.NotNull(waitingView.CurrentRunResult!.PendingExternalInput);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));

        AgentExecutionContinuationResult continuation = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
        AssertSubmitted(continuation.Disposition, continuation.Issues);
        await f.WaitForExitAsync(continuation.Job!.JobId);
        string after = JsonSerializer.Serialize(await f.CurrentAsync());
        AgentExecutionDriveSnapshot resumedView = Assert.IsType<AgentExecutionDriveSnapshot>(
            await f.Kernel.GetAgentExecutionDriveSnapshotAsync(Scope, ExecutionId));
        Assert.Equal(AgentExecutionDriveObservationState.Submitted, resumedView.ObservationState);
        Assert.Equal(ExecutionBudgetActivationOrigin.ExternalInputContinuation, resumedView.Origin);
        Assert.Equal(continuation.Request!.RequestId, resumedView.SourceRequestId);
        Assert.Equal(continuation.Job.JobId, resumedView.CurrentJob!.JobId);
        Assert.NotEqual(waitingView.CurrentJob.JobId, resumedView.CurrentJob.JobId);
        Assert.Equal(waitingView.RunId, resumedView.RunId);
        Assert.Equal(after, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ReturnedInputContinuation_CanUseOriginalTerminalization_WithConsumedWaitingJobRetained()
    {
        await using ManagedExternalInputTestFixture f = await CompletedAsync();
        AgentExecutionSnapshot current = await f.CurrentAsync();
        IReadOnlyList<AgentRunJobDescriptor> jobs = await f.JobsAsync();
        Assert.Contains(jobs, job => job.Status == AgentRunJobStatus.WaitingForExternalInput);
        AgentRunJobDescriptor resumed = Assert.Single(jobs, job => job.Kind == AgentRunJobKind.ResumeExternalInput);
        Assert.True(AgentExecutionAbandonRules.HasJobExit(current, resumed));
        Assert.False(AgentExecutionAbandonRules.HasJobExit(current, resumed with { JobId = current.Admission!.RunId }));
        Assert.False(AgentExecutionAbandonRules.HasJobExit(current, resumed with { Kind = AgentRunJobKind.ResumeApproval }));
        AgentExecutionTerminalizationRequest request = TerminalRequest(current);
        AgentExecutionTerminalizationResult committed = await f.Kernel.TerminalizeAgentExecutionAsync(request);
        Assert.True(committed.Disposition == AgentExecutionTerminalizationDisposition.Committed,
            committed.Disposition + ": " + string.Join(",", committed.Issues));
        Assert.Equal(AgentExecutionLifecycleState.Completed, committed.Snapshot!.Record.LifecycleState);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Idempotent,
            (await f.Kernel.TerminalizeAgentExecutionAsync(request)).Disposition);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData("not-applied")]
    [InlineData("changed-result-call")]
    [InlineData("missing-result")]
    [InlineData("unconsumed")]
    public async Task HistoricalWaitingJobCannotPassTerminalizationWithoutExactConsumedInputProof(string defect)
    {
        await using ManagedExternalInputTestFixture f = await CompletedAsync();
        AgentExecutionSnapshot original = await f.CurrentAsync();
        AgentExecutionSnapshot candidate = original;
        ExecutionTerminalizationAuthorityView view = await ReadAuthoritiesAsync(f, original);
        AgentRunJobDescriptor waiting = Assert.Single(view.Jobs, job => job.Status == AgentRunJobStatus.WaitingForExternalInput);
        ManagedExternalInputRecord input = Assert.Single(original.ManagedExternalInputs!.Requests);
        if (defect is "not-applied" or "unconsumed")
            candidate = original with { ManagedExternalInputs = original.ManagedExternalInputs with
            {
                Requests = [input with { Response = defect == "unconsumed" ? null : input.Response! with { InputApplied = false } }]
            } };
        else
        {
            Dictionary<string, AgentRunResult?> results = new(view.JobResults);
            AgentRunResult existing = Assert.IsType<AgentRunResult>(results[waiting.JobId]);
            results[waiting.JobId] = defect == "missing-result" ? null : existing with
            {
                PendingExternalInput = existing.PendingExternalInput! with { SourceToolCallId = "different-call" }
            };
            view = view with { JobResults = results };
        }
        AgentExecutionTerminalizationResult rejected = await ExecutionTerminalizationValidator.EvaluateAsync(
            candidate, TerminalRequest(original), view, CancellationToken.None);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown, rejected.Disposition);
        Assert.Contains(defect == "unconsumed" ? "terminalization.input_state_unproven" :
            "terminalization.job_input_authority_unproven", rejected.Issues);
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    private static async Task<ManagedExternalInputTestFixture> CompletedAsync()
    {
        ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        try
        {
            await f.RunToWaitAsync();
            AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
            AssertSubmitted(result.Disposition, result.Issues);
            Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(result.Job!.JobId)).Status);
            return f;
        }
        catch
        {
            await f.DisposeAsync();
            throw;
        }
    }

    private static AgentExecutionTerminalizationRequest TerminalRequest(AgentExecutionSnapshot current) =>
        new(Scope, ExecutionId, "terminalize-input-run", current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
            new(AgentExecutionTerminalOutcome.Succeeded, current.Record.GoalAnchorRef,
                new("isolated-host", "verification", "revision-1", "sha256:" + new string('a', 64)), "host.verified"));

    private static async Task<ExecutionTerminalizationAuthorityView> ReadAuthoritiesAsync(
        ManagedExternalInputTestFixture f, AgentExecutionSnapshot current)
    {
        IReadOnlyList<AgentRunJobDescriptor> jobs = await f.JobsAsync();
        Dictionary<string, AgentRunResult?> results = [];
        foreach (AgentRunJobDescriptor job in jobs) results[job.JobId] = await f.Jobs.GetResultAsync(job.JobId);
        return new(await f.Kernel.ThreadStateStore.GetCheckpointAsync(current.References.WorkflowCheckpointId!),
            jobs, results, [],
            await f.Effects.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
    }
}
