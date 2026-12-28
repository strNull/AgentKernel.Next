using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionBoundaryStoreTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ExpiredDeliveryLeaseCannotPublishNewBoundaryButHistoricalRetryRemainsReadOnly(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest request = await f.CommitRequestAsync();
        AgentExecutionSnapshot before = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.NotNull(before.Admission!.Boundary!.HandoffIntent);
        // Model a delivery whose observed lease expired after BeginHandoff, before CAS.
        ExecutionBoundaryCommitRequest expired = request with { JobLeaseNotAfterUtc = DateTimeOffset.UtcNow.AddTicks(-1) };
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.CommitBoundaryAsync(expired)).Outcome);
        AgentExecutionSnapshot blocked = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(before.Record.Version, blocked.Record.Version);
        Assert.Null(blocked.AcceptedExitReceipt);
        Assert.Equal(ExecutionAdmissionPhase.Activated, blocked.Admission!.Phase);
        Assert.NotNull(blocked.Admission.Boundary!.HandoffIntent);

        // A valid owner can finish; replay of an already committed identity is not a new write.
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.CommitBoundaryAsync(request with { JobLeaseNotAfterUtc = DateTimeOffset.UtcNow.AddMinutes(1) })).Outcome);
        AgentExecutionSnapshot committed = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Store.CommitBoundaryAsync(expired)).Outcome);
        Assert.Equal(committed.Record.Version, (await f.Reopen().GetAsync(Scope, "execution"))!.Record.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task BoundaryAtomicallyPublishesReceiptReferencesCheckpointPhaseAndLifecycle(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest request = await f.CommitRequestAsync();
        ExecutionAdmissionWriteResult result = await f.Store.CommitBoundaryAsync(request);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, result.Outcome);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
        Assert.Equal("checkpoint", snapshot.References.WorkflowCheckpointId);
        Assert.Contains("tool-history", snapshot.References.ToolExecutionIds);
        RunExitReceipt receipt = snapshot.AcceptedExitReceipt!;
        Assert.Equal("exit", receipt.ExitReceiptId);
        Assert.Equal(JsonSerializer.Serialize(receipt), JsonSerializer.Serialize(snapshot.Admission.Boundary!.ExitReceipt));
        Assert.Equal(request.Fence.ExecutionVersion + 1, receipt.CommittedExecutionVersion);
        Assert.Equal(snapshot.Record.Version, receipt.CommittedExecutionVersion);
        Assert.Null(snapshot.Admission.Boundary.HandoffIntent);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Store.CommitBoundaryAsync(request)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Store.CommitBoundaryAsync(request with { Classification = ExecutionExitClassification.Paused })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Store.CommitBoundaryAsync(request with { CheckpointBinding = request.CheckpointBinding! with { CanonicalDigest = "changed" } })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Store.TryReserveAdmissionAsync(new(Scope, "execution", snapshot.Record.Version, "next", "next-run"))).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved,
            (await f.Store.TryReserveAdmissionAsync(new(Scope, "execution", snapshot.Record.Version, "next", "next-run")
            { PredecessorExitReceiptId = "exit" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Store.CommitBoundaryAsync(request)).Outcome);
        Assert.Equal("exit", (await f.Store.GetAsync(Scope, "execution"))!.AcceptedExitReceipt!.ExitReceiptId);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task BeginFencesNewDispatchButAllowsAlreadyStartedCompletion(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.DispatchAsync("runtime", ExecutionWorkKind.Runtime);
        await f.DispatchAsync("tool", ExecutionWorkKind.Tool);
        ExecutionHandoffBeginRequest begin = new(await f.FenceAsync(), "exit");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.BeginHandoffAsync(begin)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Store.BeginHandoffAsync(begin)).Outcome);
        foreach (ExecutionWorkKind kind in Enum.GetValues<ExecutionWorkKind>())
        {
            bool dispatched = false;
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
                (await f.Store.TryDispatchWorkAsync(new(await f.FenceAsync(), "late-" + kind, kind), () => dispatched = true)).Outcome);
            Assert.False(dispatched);
        }
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.SettleWorkAsync(new(f.EntryFence, "tool", ExecutionWorkOutcome.Settled))).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.SettleWorkAsync(new(f.EntryFence, "runtime", ExecutionWorkOutcome.Settled))).Outcome);
        Assert.All((await f.Store.GetAsync(Scope, "execution"))!.Admission!.Boundary!.WorkItems,
            work => Assert.Equal(ExecutionWorkOutcome.Settled, work.Outcome));
        long latestVersion = (await f.Store.GetAsync(Scope, "execution"))!.Record.Version;
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.UpdateCasAsync(new(Scope, "execution",
            latestVersion,
            AgentExecutionLifecycleState.Completed, AgentExecutionReferences.Empty)));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task UnknownWorkCannotBeClosedOrErasedFromSeal(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.PrepareAsync(unknown: true);
        ExecutionBoundaryCommitRequest request = await f.CommitRequestAsync();
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.CommitBoundaryAsync(request)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.CommitBoundaryAsync(request with
        { Classification = ExecutionExitClassification.UnsettledEffect,
          AuthoritySeal = new(AgentExecutionReferences.Empty, []) })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.CommitBoundaryAsync(request with
        { Classification = ExecutionExitClassification.UnsettledEffect })).Outcome);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.NeedsReconciliation, snapshot.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, snapshot.Record.LifecycleState);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(
            new(Scope, "execution", snapshot.Record.Version, "next", "next-run") { PredecessorExitReceiptId = "exit" })).Outcome);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task YieldRequiresExplicitAcceptanceBeforeSuccessor(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest request = (await f.CommitRequestAsync()) with
        { Classification = ExecutionExitClassification.Paused, ControlReference = new(ExecutionControlReferenceKind.RunControl, "pause") };
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.CommitBoundaryAsync(request)).Outcome);
        AgentExecutionSnapshot snapshot = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.Yielded, snapshot.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Paused, snapshot.Record.LifecycleState);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(
            new(Scope, "execution", snapshot.Record.Version, "next", "next-run") { PredecessorExitReceiptId = "exit" })).Outcome);
        ExecutionHandoffAcceptRequest accept = new(await f.FenceAsync(), "exit", new(ExecutionControlReferenceKind.RunControl, "resume"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.AcceptHandoffAsync(accept)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Store.AcceptHandoffAsync(accept)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.AcceptHandoffAsync(accept with
        { AcceptanceReference = new(ExecutionControlReferenceKind.RunControl, "different") })).Outcome);
        Assert.Equal(AgentExecutionLifecycleState.Active, (await f.Reopen().GetAsync(Scope, "execution"))!.Record.LifecycleState);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task GenericPhaseCannotBypassSafeHandoffAndIdentityIsScoped(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        foreach ((ExecutionAdmissionPhase from, ExecutionAdmissionPhase to) in new[]
        {
            (ExecutionAdmissionPhase.Activated, ExecutionAdmissionPhase.Yielded),
            (ExecutionAdmissionPhase.Activated, ExecutionAdmissionPhase.Closed),
            (ExecutionAdmissionPhase.Activated, ExecutionAdmissionPhase.NeedsReconciliation),
            (ExecutionAdmissionPhase.Yielded, ExecutionAdmissionPhase.Closed),
            (ExecutionAdmissionPhase.NeedsReconciliation, ExecutionAdmissionPhase.Closed)
        })
            await Assert.ThrowsAsync<ArgumentException>(() => f.Store.UpdateAdmissionPhaseAsync(
                new(Scope, "execution", f.EntryFence.ExecutionVersion, "admission", from, to)));
        Assert.Equal(ExecutionAdmissionWriteOutcome.NotFound, (await f.Store.BeginHandoffAsync(
            new(f.EntryFence with { Scope = new("other", Scope.AgentId) }, "exit"))).Outcome);
        foreach (ExecutionBoundaryFence stale in new[]
        { f.EntryFence with { ActivationId = "other" }, f.EntryFence with { AdmissionGeneration = 999 },
          f.EntryFence with { EntryFingerprint = "other" }, f.EntryFence with { ExecutionVersion = 999 } })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.BeginHandoffAsync(new(stale, "exit"))).Outcome);
        Assert.Null((await f.Store.GetAsync(Scope, "execution"))!.Admission!.Boundary?.ExitReceipt);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task MissingCheckpointOrCandidateAloneDoesNotRelease(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.DispatchAsync("runtime", ExecutionWorkKind.Runtime);
        await f.Store.SettleWorkAsync(new(f.EntryFence, "runtime", ExecutionWorkOutcome.Settled));
        await f.Store.BeginHandoffAsync(new(await f.FenceAsync(), "exit"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.CommitBoundaryAsync(
            new(await f.FenceAsync(), "exit", ExecutionExitClassification.Returned, null,
                new(new(["run"], null, [], [], [], [], true), [])))).Outcome);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.Activated, snapshot.Admission!.Phase);
        Assert.Null(snapshot.AcceptedExitReceipt);
        Assert.NotNull(snapshot.Admission.Boundary!.HandoffIntent);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task WorkerPausedBeforeDispatchCannotUseRefreshedVersionAfterHandoff(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.DispatchAsync("runtime", ExecutionWorkKind.Runtime);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int actualDispatches = 0;
        Task<ExecutionAdmissionWriteResult> worker = Task.Run(async () =>
        {
            ready.SetResult();
            await resume.Task;
            // A stopped owner cannot regain permission by obtaining the latest CAS version.
            ExecutionBoundaryFence refreshed = await f.FenceAsync();
            return await f.Store.TryDispatchWorkAsync(new(refreshed, "late-tool", ExecutionWorkKind.Tool),
                () => Interlocked.Increment(ref actualDispatches));
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.BeginHandoffAsync(new(await f.FenceAsync(), "exit"))).Outcome);
        resume.SetResult();
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await worker.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        Assert.Equal(0, actualDispatches);
        Assert.DoesNotContain((await f.Reopen().GetAsync(Scope, "execution"))!.Admission!.Boundary!.WorkItems,
            work => work.WorkId == "late-tool");
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task DispatchCallbackRunsOnlyOnceAndEntryEpochCannotBeForged(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.DispatchAsync("runtime", ExecutionWorkKind.Runtime);
        int callbacks = 0;
        ExecutionWorkDispatchRequest request = new(f.EntryFence, "tool", ExecutionWorkKind.Tool);
        ExecutionAdmissionWriteResult[] results = await Task.WhenAll(
            Task.Run(() => f.Store.TryDispatchWorkAsync(request, () => Interlocked.Increment(ref callbacks))),
            Task.Run(() => f.Store.TryDispatchWorkAsync(request, () => Interlocked.Increment(ref callbacks))));
        Assert.Single(results, r => r.Outcome == ExecutionAdmissionWriteOutcome.Updated);
        Assert.Single(results, r => r.Outcome == ExecutionAdmissionWriteOutcome.Conflict);
        Assert.Equal(1, callbacks);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryDispatchWorkAsync(
            new(f.EntryFence with { EntryVersion = f.EntryFence.EntryVersion + 1 }, "forged", ExecutionWorkKind.Model),
            () => Interlocked.Increment(ref callbacks))).Outcome);
        Assert.Equal(1, callbacks);
    }

    [Fact]
    public async Task LegacyClosedEnumWithoutReceiptCannotAuthorizeSuccessor()
    {
        using Fixture f = await Fixture.CreateAsync("memory");
        AgentExecutionSnapshot snapshot = (await f.Store.GetAsync(Scope, "execution"))!;
        AgentExecutionSnapshot legacy = snapshot with
        { Admission = snapshot.Admission! with { Phase = ExecutionAdmissionPhase.Closed } };
        Assert.False(ExecutionBoundaryRules.CanReserve(legacy,
            new(Scope, "execution", legacy.Record.Version, "next", "next-run")));
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest candidate = await f.CommitRequestAsync();
        AgentExecutionSnapshot beforeCommit = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.NotNull(candidate.CheckpointBinding);
        Assert.Null(beforeCommit.AcceptedExitReceipt);
        Assert.Equal(ExecutionAdmissionPhase.Activated, beforeCommit.Admission!.Phase);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(
            new(Scope, "execution", beforeCommit.Record.Version, "next", "next-run")
            { PredecessorExitReceiptId = candidate.ExitReceiptId })).Outcome);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task CheckpointIdentityCannotBeOverwrittenAfterAnInterveningCheckpoint(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.DispatchAsync("runtime", ExecutionWorkKind.Runtime);
        ExecutionCheckpointBinding first = new("cp-1", "digest-1", "schema", "run", "activation", "thread");
        ExecutionAuthorityRegistrationRequest request = new(f.EntryFence, "runtime",
            new(["run"], "cp-1", [], [], [], [], false), first);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.RegisterAuthorityReferencesAsync(request)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.RegisterAuthorityReferencesAsync(request with
            { References = request.References with { WorkflowCheckpointId = "cp-2" },
              CheckpointBinding = first with { CheckpointId = "cp-2", CanonicalDigest = "digest-2" } })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Reopen().RegisterAuthorityReferencesAsync(request with
            { CheckpointBinding = first with { CanonicalDigest = "tampered" } })).Outcome);
        Assert.Equal("cp-2", (await f.Store.GetAsync(Scope, "execution"))!.Admission!.Boundary!.ObservedCheckpoint!.CheckpointId);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ClearedControlRetainsExactAuthorityAndConflictingIdentityFailsClosed(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        IAgentRunControlStore controls = backend == "memory" ? new InMemoryAgentRunControlStore() : (IAgentRunControlStore)f.Store;
        AgentRunControlSignal signal = new("pause-signal", "thread", AgentRunControlSignalKind.Suspend,
            DateTimeOffset.UtcNow, Scope.SessionId, Scope.AgentId, "pause") { ExecutionExitReceiptId = "exit" };
        await controls.SignalAsync(signal);
        await controls.ClearAsync("thread", signal.SignalId);
        IAgentRunControlStore reopened = backend == "memory" ? controls : (IAgentRunControlStore)f.Reopen();
        Assert.Null(await reopened.GetLatestAsync("thread"));
        Assert.Equal(signal, await reopened.GetSignalAsync("thread", signal.SignalId));
        Assert.Null(await reopened.GetSignalAsync("other-thread", signal.SignalId));
        await reopened.SignalAsync(signal);
        Assert.Equal(signal, await reopened.GetSignalAsync("thread", signal.SignalId));
        await reopened.SignalAsync(signal with { ExecutionExitReceiptId = "different-exit" });
        await reopened.ClearAsync("thread");
        reopened = backend == "memory" ? controls : (IAgentRunControlStore)f.Reopen();
        Assert.Null(await reopened.GetLatestAsync("thread"));
        Assert.Null(await reopened.GetSignalAsync("thread", signal.SignalId));
    }

    [Fact]
    public async Task InconsistentYieldedLifecycleCannotAcceptOrReserve()
    {
        using Fixture f = await Fixture.CreateAsync("memory");
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest request = (await f.CommitRequestAsync()) with
        { Classification = ExecutionExitClassification.Paused, ControlReference = new(ExecutionControlReferenceKind.RunControl, "pause") };
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.CommitBoundaryAsync(request)).Outcome);
        AgentExecutionSnapshot durable = (await f.Store.GetAsync(Scope, "execution"))!;
        AgentExecutionSnapshot malformed = durable with { Record = durable.Record with { LifecycleState = AgentExecutionLifecycleState.Active } };
        ExecutionHandoffAcceptRequest accept = new(ExecutionBoundaryRules.CreateFence(malformed), "exit",
            new(ExecutionControlReferenceKind.RunControl, "resume"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, ExecutionBoundaryRules.Accept(malformed, accept).Outcome);
        Assert.False(ExecutionBoundaryRules.CanReserve(malformed,
            new(Scope, "execution", malformed.Record.Version, "next", "next-run") { PredecessorExitReceiptId = "exit" }));
        Assert.Equal(ExecutionAdmissionPhase.Yielded, durable.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Paused, durable.Record.LifecycleState);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task HistoricalReceiptRetryCannotReuseAdmissionActivationOrExitIdentity(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.PrepareAsync();
        ExecutionBoundaryCommitRequest original = await f.CommitRequestAsync();
        await f.Store.CommitBoundaryAsync(original);
        AgentExecutionSnapshot closed = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(
            new(Scope, "execution", closed.Record.Version, "admission", "different-run") { PredecessorExitReceiptId = "exit" })).Outcome);
        ExecutionAdmissionWriteResult reserve = await f.Store.TryReserveAdmissionAsync(
            new(Scope, "execution", closed.Record.Version, "next-admission", "next-run") { PredecessorExitReceiptId = "exit" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserve.Outcome);
        long generation = reserve.Claim!.ExecutionVersion;
        ExecutionAdmissionWriteResult ready = await f.Store.TryMarkAdmissionReadyAsync(
            new(Scope, "execution", reserve.Snapshot!.Record.Version, "next-admission", generation, "next-run", "thread"));
        ExecutionAdmissionActivationRequest activation = new(Scope, "execution", ready.Snapshot!.Record.Version,
            "next-admission", generation, "next-run", ExecutionAdmissionPhase.Ready, "activation", "new-payload", "thread");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activation)).Outcome);
        ExecutionAdmissionWriteResult activated = await f.Store.TryActivateAdmissionAsync(activation with { ActivationId = "next-activation" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, activated.Outcome);
        await f.Store.TryEnterActivatedAdmissionAsync(new(Scope, "execution", activated.Snapshot!.Record.Version,
            "next-admission", generation, "next-run", "next-activation", "new-payload", ExecutionActivationDeliveryKind.Direct, "next-delivery"));
        ExecutionBoundaryFence nextFence = await f.FenceAsync();
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.BeginHandoffAsync(new(nextFence, "exit"))).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Reopen().CommitBoundaryAsync(original)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.CommitBoundaryAsync(original with
            { Classification = ExecutionExitClassification.UnsettledEffect })).Outcome);
        AgentExecutionSnapshot current = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.Equal("next-admission", current.Admission!.AdmissionId);
        Assert.Equal(ExecutionAdmissionPhase.Activated, current.Admission.Phase);
        Assert.Single(current.ExitReceipts);
    }

    [Fact]
    public async Task FileSystem_TwoRealProcessesCompeteForOneHandoff()
    {
        using Fixture f = await Fixture.CreateAsync("file");
        string root = FindRepositoryRoot();
        string helper = ProcessProbePath.Resolve(root);
        Assert.True(File.Exists(helper), helper);
        using Process a = Start(helper, f.Path, "exit-a");
        using Process b = Start(helper, f.Path, "exit-b");
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, a.ExitCode);
            Assert.Equal(0, b.ExitCode);
            string[] results = [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(results, r => r == "Updated");
            Assert.Single(results, r => r == "Conflict");
            Assert.Contains((await f.Reopen().GetAsync(Scope, "execution"))!.Admission!.Boundary!.HandoffIntent!.ExitReceiptId,
                new[] { "exit-a", "exit-b" });
        }
        finally
        {
            if (!a.HasExited) a.Kill(entireProcessTree: true);
            if (!b.HasExited) b.Kill(entireProcessTree: true);
        }
    }

    private static Process Start(string helper, string path, string exit)
    {
        ProcessStartInfo start = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(helper); start.ArgumentList.Add(path); start.ArgumentList.Add(exit);
        return Process.Start(start)!;
    }
    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "AgentKernel.Next.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "execution-boundary-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _backend;
        public IAgentExecutionBoundaryStore Store { get; }
        public ExecutionBoundaryFence EntryFence { get; private set; } = null!;
        private Fixture(string backend) { _backend = backend; Directory.CreateDirectory(Path); Store = Reopen(); }
        public IAgentExecutionBoundaryStore Reopen() => _backend switch
        { "memory" => Store ?? new InMemoryAgentExecutionStore(), "sqlite" => new SqliteAgentStore(System.IO.Path.Combine(Path, "store.db")), _ => new FileSystemAgentStore(Path) };
        public static async Task<Fixture> CreateAsync(string backend)
        {
            Fixture f = new(backend);
            await f.Store.CreateAsync(new(Scope, "execution", "goal", "thread"));
            await f.Store.TryReserveAdmissionAsync(new(Scope, "execution", 1, "admission", "run"));
            await f.Store.TryMarkAdmissionReadyAsync(new(Scope, "execution", 2, "admission", 2, "run", "thread"));
            await f.Store.TryActivateAdmissionAsync(new(Scope, "execution", 3, "admission", 2, "run", ExecutionAdmissionPhase.Ready, "activation", "payload", "thread"));
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.TryEnterActivatedAdmissionAsync(
                new(Scope, "execution", 4, "admission", 2, "run", "activation", "payload", ExecutionActivationDeliveryKind.Direct, "delivery"))).Outcome);
            f.EntryFence = await f.FenceAsync();
            return f;
        }
        public async Task<ExecutionBoundaryFence> FenceAsync() => ExecutionBoundaryRules.CreateFence((await Store.GetAsync(Scope, "execution"))!);
        public async Task DispatchAsync(string id, ExecutionWorkKind kind) => Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await Store.TryDispatchWorkAsync(new(EntryFence, id, kind), () => { })).Outcome);
        public async Task PrepareAsync(bool unknown = false)
        {
            await DispatchAsync("runtime", ExecutionWorkKind.Runtime);
            await DispatchAsync("tool", ExecutionWorkKind.Tool);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await Store.RegisterAuthorityReferencesAsync(new(EntryFence, "runtime",
                new(["run"], "checkpoint", [], [], ["tool-history"], [], false), new("checkpoint", "digest", "schema", "run", "activation", "thread")))).Outcome);
            await Store.BeginHandoffAsync(new(await FenceAsync(), "exit"));
            await Store.SettleWorkAsync(new(EntryFence, "tool", unknown ? ExecutionWorkOutcome.Unknown : ExecutionWorkOutcome.Settled));
            await Store.SettleWorkAsync(new(EntryFence, "runtime", ExecutionWorkOutcome.Settled));
        }
        public async Task<ExecutionBoundaryCommitRequest> CommitRequestAsync() => new(await FenceAsync(), "exit", ExecutionExitClassification.Returned,
            new("checkpoint", "digest", "schema", "run", "activation", "thread"), new(new(["run"], "checkpoint", [], [], ["tool-history"], [], true), []));
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(Path, recursive: true); }
    }
}
