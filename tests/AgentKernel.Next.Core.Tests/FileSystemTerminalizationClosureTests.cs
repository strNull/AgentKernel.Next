using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

public sealed class FileSystemTerminalizationClosureTests
{
    [Theory]
    [InlineData("execution")]
    [InlineData("admission")]
    [InlineData("boundary")]
    [InlineData("checkpoint")]
    [InlineData("job-create")]
    [InlineData("job-acquire")]
    [InlineData("job-finalize")]
    [InlineData("tool-prepare")]
    [InlineData("tool-start")]
    [InlineData("tool-complete")]
    [InlineData("abandon")]
    [InlineData("terminalize")]
    public async Task Authority_writers_wait_for_same_root_guard(string operation)
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync("file", [TerminalizationFixture.LowToolId]);
        await fixture.RunToExitAsync();
        AgentExecutionSnapshot current = await fixture.CurrentAsync();
        AgentRunJobDescriptor job = (await fixture.Jobs.GetAsync(fixture.JobId!))!;
        AgentRunJobPayload payload = (await fixture.Jobs.GetPayloadAsync(job.JobId))!;
        ToolExecutionState tool = Assert.Single(await fixture.Tools.QueryToolExecutionStatesAsync(new(TerminalizationFixture.Scope.SessionId)));
        WorkflowCheckpoint checkpoint = (await fixture.Kernel.ThreadStateStore.GetCheckpointAsync(current.AcceptedExitReceipt!.CheckpointBinding!.CheckpointId))!;
        FileSystemAgentStore other = new(fixture.Root);
        TaskCompletionSource attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        other.ClosureGuardAcquiring = () => attempted.TrySetResult();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        FileStream held = new(Path.Combine(fixture.Root, ".authority-closure.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        Task mutation = operation switch
        {
            "execution" => other.CreateAsync(new(TerminalizationFixture.Scope, "other-execution", "goal", "other-thread"), timeout.Token),
            "admission" => other.TryReserveAdmissionAsync(new(TerminalizationFixture.Scope, TerminalizationFixture.ExecutionId,
                current.Record.Version, "other-admission", "other-run"), timeout.Token),
            "boundary" => other.SettleWorkAsync(new(ExecutionBoundaryRules.CreateFence(current), "missing", ExecutionWorkOutcome.Settled), timeout.Token),
            "checkpoint" => other.SaveCheckpointAsync(checkpoint, timeout.Token),
            "job-create" => other.CreateAsync(job, payload, timeout.Token),
            "job-acquire" => other.TryAcquireAsync(job.JobId, "other-owner", TimeSpan.FromSeconds(30), DateTimeOffset.UtcNow, timeout.Token),
            "job-finalize" => other.TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity.FromDescriptor(job), job, null, DateTimeOffset.UtcNow, timeout.Token),
            "tool-prepare" => other.TryPrepareAsync(tool.Preparation, timeout.Token),
            "tool-start" => other.TryStartAsync(new(tool.ExecutionId, "stale-claim", DateTimeOffset.UtcNow), timeout.Token),
            "tool-complete" => other.TryCompleteAsync(new(tool.ExecutionId, tool.StartClaimId, tool.CompletedAtUtc!.Value,
                tool.EffectKnowledge, tool.Result!), timeout.Token),
            "abandon" => other.TryAbandonAsync(new(TerminalizationFixture.Scope, TerminalizationFixture.ExecutionId,
                "abandon", current.Record.Version, "test.stop"), timeout.Token),
            _ => other.TryTerminalizeAsync(fixture.Request(current), timeout.Token)
        };
        try
        {
            await attempted.Task.WaitAsync(timeout.Token);
            Assert.False(mutation.IsCompleted);
        }
        finally { await held.DisposeAsync(); }
        await mutation.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData("BeforeCommit", false)]
    [InlineData("Committed", true)]
    public async Task Lost_acknowledgement_is_diagnosed_without_replay(string faultStage, bool committed)
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = fixture.Request(await fixture.CurrentAsync());
        string before = await fixture.AuthoritiesAsync();
        ((FileSystemAgentStore)fixture.Runtime).TerminalizationStageObserver = stage =>
            stage == faultStage ? Task.FromException(new IOException("secret-output C:/private/token")) : Task.CompletedTask;
        AgentExecutionTerminalizationResult response = await fixture.Kernel.TerminalizeAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown, response.Disposition);
        Assert.All(response.Issues, issue => { Assert.DoesNotContain("secret", issue); Assert.DoesNotContain("private", issue); });
        Assert.Equal(committed, (await fixture.CurrentAsync()).Terminalization is not null);
        await fixture.ReopenAsync();
        AgentExecutionTerminalizationResult diagnosis = await fixture.Kernel.DiagnoseAgentExecutionTerminalizationAsync(
            request.Scope, request.AgentExecutionId, request.RequestId);
        Assert.Equal(committed ? AgentExecutionTerminalizationDisposition.Committed : AgentExecutionTerminalizationDisposition.NotFound,
            diagnosis.Disposition);
        Assert.Equal(committed ? AgentExecutionTerminalizationDisposition.Idempotent : AgentExecutionTerminalizationDisposition.Committed,
            (await fixture.Kernel.TerminalizeAgentExecutionAsync(request)).Disposition);
        Assert.Equal(before, await fixture.AuthoritiesAsync());
        Assert.Equal(1, fixture.Model.Calls);
        Assert.Equal(0, fixture.Tool.Calls);
    }

    [Fact]
    public async Task New_tool_identity_cannot_cross_authority_read_to_commit()
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionSnapshot current = await fixture.CurrentAsync();
        FileSystemAgentStore store = (FileSystemAgentStore)fixture.Runtime;
        FileSystemAgentStore other = new(fixture.Root);
        TaskCompletionSource read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.TerminalizationStageObserver = stage =>
        {
            if (stage != "AuthoritiesRead") return Task.CompletedTask;
            read.TrySetResult();
            return release.Task;
        };
        other.ClosureGuardAcquiring = () => attempted.TrySetResult();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        Task<AgentExecutionTerminalizationResult> terminal = store.TryTerminalizeAsync(fixture.Request(current), timeout.Token);
        await read.Task.WaitAsync(timeout.Token);
        Task<ToolExecutionPrepareResult> prepared = other.TryPrepareAsync(new("new-id", ToolExecutionSourceKind.Direct,
            current.Scope.SessionId, current.Record.PrimaryThreadId, current.Scope.AgentId, current.Admission!.RunId,
            1, 0, "test.no-execution", "new-call", "{}", DateTimeOffset.UtcNow), timeout.Token);
        try
        {
            await attempted.Task.WaitAsync(timeout.Token);
            Assert.False(prepared.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentExecutionTerminalizationDisposition.Committed, (await terminal).Disposition);
        Assert.Equal(ToolExecutionPrepareOutcome.Created, (await prepared).Outcome);
        // The guard serializes raw storage writes. It is NOT a new execution permission;
        // production callers still need the original dispatch fence after a terminal CAS.
        Assert.Equal(0, fixture.Tool.Calls);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await other.TryDispatchWorkAsync(
            new(ExecutionBoundaryRules.CreateFence(current), "forbidden", ExecutionWorkKind.Tool),
            () => throw new InvalidOperationException("must not execute"))).Outcome);
    }

    [Fact]
    public async Task Artifact_stream_wait_does_not_capture_root_guard()
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = fixture.Request(await fixture.CurrentAsync());
        FileSystemAgentStore store = (FileSystemAgentStore)fixture.Runtime;
        FileSystemAgentStore other = new(fixture.Root);
        using BlockingReadStream stream = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        Task artifact = store.SaveAsync(new AgentArtifactWriteRequest("test"), stream, timeout.Token);
        await stream.Entered.Task.WaitAsync(timeout.Token);
        Task<AgentExecutionTerminalizationResult> terminal = store.TryTerminalizeAsync(request, timeout.Token);
        try
        {
            Assert.False(terminal.IsCompleted);
            AgentExecutionWriteResult unrelated = await other.CreateAsync(new(TerminalizationFixture.Scope,
                "unrelated", "goal", "unrelated-thread"), timeout.Token);
            Assert.Equal(AgentExecutionWriteOutcome.Created, unrelated.Outcome);
        }
        finally { stream.Release.TrySetResult(); }
        await artifact;
        Assert.Equal(AgentExecutionTerminalizationDisposition.Committed, (await terminal).Disposition);
    }

    [Fact]
    public async Task Dispatch_callback_keeps_original_fence_but_not_root_guard()
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        fixture.Model.Hold = true;
        AgentExecutionStartResult start = await fixture.Kernel.StartAgentExecutionAsync(fixture.Start);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await fixture.Model.Entered.Task.WaitAsync(timeout.Token);
        AgentExecutionSnapshot current = await fixture.CurrentAsync();
        FileSystemAgentStore other = new(fixture.Root);
        FileSystemAgentStore independent = new(fixture.Root);
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(current);
        Task<ExecutionAdmissionWriteResult> dispatch = Task.Run(() => other.TryDispatchWorkAsync(
            new(fence, "callback-test", ExecutionWorkKind.Tool), () =>
            {
                entered.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            }, timeout.Token));
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            // No Execution lock needed for a different Tool identity. This would block
            // if root closure were incorrectly held over the callback synchronous prefix.
            Assert.Equal(ToolExecutionPrepareOutcome.Created, (await independent.TryPrepareAsync(new("other-tool",
                ToolExecutionSourceKind.Direct, "other-session", "other-thread", "other-agent", "other-run",
                0, 0, "test.no-execution", "call", "{}", DateTimeOffset.UtcNow), timeout.Token)).Outcome);
            Assert.False(dispatch.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await dispatch).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await other.SettleWorkAsync(
            new(fence, "callback-test", ExecutionWorkOutcome.Settled), timeout.Token)).Outcome);
        fixture.Model.Release.TrySetResult();
        await fixture.WaitForExitAsync(start.Job!.JobId);
    }

    [Fact]
    public async Task Malformed_authority_is_unknown_and_diagnostics_do_not_expose_content()
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionSnapshot before = await fixture.CurrentAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "tool-execution-states", "broken.json"), "private-user-output");
        AgentExecutionTerminalizationResult result = await fixture.Kernel.TerminalizeAgentExecutionAsync(fixture.Request(before));
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown, result.Disposition);
        Assert.Equal(new[] { "terminalization.authority_unavailable" }, result.Issues);
        Assert.Equal(before.Record, (await fixture.CurrentAsync()).Record);
        Assert.Null((await fixture.CurrentAsync()).Terminalization);
    }

    [Theory]
    [InlineData(1, 1_050_000)]
    [InlineData(20, 900_000)]
    public async Task Authority_byte_budget_fails_closed_without_reading_unbounded_history(int records, int padding)
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionSnapshot before = await fixture.CurrentAsync();
        FileSystemAgentStore store = (FileSystemAgentStore)fixture.Runtime;
        string arguments = "{\"padding\":\"" + new string('a', padding) + "\"}";
        for (int i = 0; i < records; i++)
            Assert.Equal(ToolExecutionPrepareOutcome.Created, (await store.TryPrepareAsync(new("large-" + i,
                ToolExecutionSourceKind.Direct, "other-session", "other-thread", "other-agent", "other-run",
                0, i, "test.no-execution", "call-" + i, arguments, DateTimeOffset.UtcNow))).Outcome);
        AgentExecutionTerminalizationResult result = await fixture.Kernel.TerminalizeAgentExecutionAsync(fixture.Request(before));
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown, result.Disposition);
        Assert.Equal(new[] { "terminalization.authority_unavailable" }, result.Issues);
        Assert.Null((await fixture.CurrentAsync()).Terminalization);
        Assert.Equal(before.Record, (await fixture.CurrentAsync()).Record);
        Assert.Equal(0, fixture.Tool.Calls);
    }

    private sealed class BlockingReadStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }
}
