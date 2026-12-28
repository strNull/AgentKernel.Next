using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolExecutionStateStoreTests
{
    private static readonly DateTimeOffset FixedNow =
        new(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task InMemoryStore_ProvidesAtomicToolExecutionStateSemantics()
    {
        InMemoryToolExecutionStateStore store = new();
        return AssertAtomicStateSemanticsAsync(store, store);
    }

    [Fact]
    public async Task FileSystemStore_TwoInstancesProvideAtomicToolExecutionStateSemanticsAndReopenPersistence()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore firstStore = new(root);
            FileSystemAgentStore secondStore = new(root);
            await AssertAtomicStateSemanticsAsync(firstStore, secondStore);

            ToolExecutionState expected = await PersistTimeoutOutcomeAsync(
                firstStore,
                "filesystem-reopen");
            FileSystemAgentStore reopenedStore = new(root);
            ToolExecutionState? reopened = await reopenedStore.GetToolExecutionStateAsync(
                expected.ExecutionId);

            AssertStateEqual(expected, reopened);
            Assert.Equal(ToolExecutionLifecycleState.Terminal, reopened?.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.Unknown, reopened?.EffectKnowledge);
            Assert.Equal(ToolExecutionFailureKind.Timeout, reopened?.Result?.FailureKind);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task SqliteStore_TwoInstancesProvideAtomicToolExecutionStateSemanticsAndReopenPersistence()
    {
        string root = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(root, "tool-execution-state.db");
            SqliteAgentStore firstStore = new(databasePath);
            SqliteAgentStore secondStore = new(databasePath);
            await AssertAtomicStateSemanticsAsync(firstStore, secondStore);

            ToolExecutionState expected = await PersistTimeoutOutcomeAsync(
                firstStore,
                "sqlite-reopen");
            SqliteAgentStore reopenedStore = new(databasePath);
            ToolExecutionState? reopened = await reopenedStore.GetToolExecutionStateAsync(
                expected.ExecutionId);

            AssertStateEqual(expected, reopened);
            Assert.Equal(ToolExecutionLifecycleState.Terminal, reopened?.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.Unknown, reopened?.EffectKnowledge);
            Assert.Equal(ToolExecutionFailureKind.Timeout, reopened?.Result?.FailureKind);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static async Task AssertAtomicStateSemanticsAsync(
        IToolExecutionStateStore firstStore,
        IToolExecutionStateStore secondStore)
    {
        ToolExecutionPreparation preparation = CreatePreparation("state-contract");
        ToolExecutionPrepareResult created = await firstStore.TryPrepareAsync(preparation);
        Assert.Equal(ToolExecutionPrepareOutcome.Created, created.Outcome);
        Assert.Equal(ToolExecutionLifecycleState.Prepared, created.State?.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.KnownNotExecuted, created.State?.EffectKnowledge);

        ToolExecutionPrepareResult idempotent = await secondStore.TryPrepareAsync(
            preparation with { PreparedAtUtc = FixedNow.AddSeconds(1) });
        Assert.Equal(ToolExecutionPrepareOutcome.Idempotent, idempotent.Outcome);
        Assert.NotNull(idempotent.State);
        Assert.Equal(preparation.PreparedAtUtc, idempotent.State.Preparation.PreparedAtUtc);
        Assert.True(ToolExecutionStateRules.SamePreparation(
            preparation,
            idempotent.State.Preparation));

        ToolExecutionPrepareResult conflict = await secondStore.TryPrepareAsync(
            preparation with { ArgumentsJson = "{\"value\":2}" });
        Assert.Equal(ToolExecutionPrepareOutcome.Conflict, conflict.Outcome);
        Assert.Equal(preparation.ArgumentsJson, conflict.State?.Preparation.ArgumentsJson);

        ToolExecutionStartRequest firstStart = new(
            preparation.ExecutionId,
            "start-claim-a",
            FixedNow.AddSeconds(2));
        ToolExecutionStartRequest secondStart = new(
            preparation.ExecutionId,
            "start-claim-b",
            FixedNow.AddSeconds(3));
        (ToolExecutionStartResult startA, ToolExecutionStartResult startB) = await RaceAsync(
            () => firstStore.TryStartAsync(firstStart),
            () => secondStore.TryStartAsync(secondStart));
        Assert.Equal(
            new[] { ToolExecutionStartOutcome.Started, ToolExecutionStartOutcome.AlreadyStarted },
            new[] { startA.Outcome, startB.Outcome }.Order().ToArray());

        ToolExecutionStartResult startWinner = startA.Outcome == ToolExecutionStartOutcome.Started
            ? startA
            : startB;
        ToolExecutionStartRequest winningRequest = startA.Outcome == ToolExecutionStartOutcome.Started
            ? firstStart
            : secondStart;
        ToolExecutionStartRequest losingRequest = startA.Outcome == ToolExecutionStartOutcome.Started
            ? secondStart
            : firstStart;
        Assert.Equal(ToolExecutionLifecycleState.Started, startWinner.State?.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, startWinner.State?.EffectKnowledge);
        Assert.Equal(winningRequest.StartClaimId, startWinner.State?.StartClaimId);

        ToolResult successfulResult = new(
            preparation.CallId,
            preparation.ToolId,
            true,
            "completed",
            Code: ToolExecutionResultCodes.Succeeded);
        ToolExecutionCompletion staleCompletion = new(
            preparation.ExecutionId,
            losingRequest.StartClaimId,
            FixedNow.AddSeconds(4),
            ToolEffectKnowledge.OutcomeObserved,
            successfulResult);
        ToolExecutionCompleteResult stale = await secondStore.TryCompleteAsync(staleCompletion);
        Assert.Equal(ToolExecutionCompleteOutcome.StaleStartClaim, stale.Outcome);
        Assert.Equal(ToolExecutionLifecycleState.Started, stale.State?.Lifecycle);
        Assert.Null(stale.State?.Result);

        ToolExecutionCompletion completion = staleCompletion with
        {
            StartClaimId = winningRequest.StartClaimId
        };
        ToolExecutionCompleteResult completed = await firstStore.TryCompleteAsync(completion);
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, completed.State?.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, completed.State?.EffectKnowledge);
        Assert.Equal(successfulResult, completed.State?.Result);

        ToolExecutionCompleteResult repeated = await secondStore.TryCompleteAsync(completion);
        Assert.Equal(ToolExecutionCompleteOutcome.Idempotent, repeated.Outcome);
        AssertStateEqual(completed.State, repeated.State);

        ApprovalContinuationClaimIdentity approvalClaim = new(
            "approval-shared-claim",
            "continuation-shared-claim");
        ToolExecutionPreparation approvalA = CreatePreparation(
            "approval-execution-a",
            ToolExecutionSourceKind.ApprovedContinuation,
            approvalClaim);
        ToolExecutionPreparation approvalB = CreatePreparation(
            "approval-execution-b",
            ToolExecutionSourceKind.ApprovedContinuation,
            approvalClaim);
        (ToolExecutionPrepareResult approvalResultA, ToolExecutionPrepareResult approvalResultB) =
            await RaceAsync(
                () => firstStore.TryPrepareAsync(approvalA),
                () => secondStore.TryPrepareAsync(approvalB));
        Assert.Equal(
            new[] { ToolExecutionPrepareOutcome.Created, ToolExecutionPrepareOutcome.Conflict },
            new[] { approvalResultA.Outcome, approvalResultB.Outcome }.Order().ToArray());

        ToolExecutionState approvalWinner = Assert.IsType<ToolExecutionState>(
            approvalResultA.Outcome == ToolExecutionPrepareOutcome.Created
                ? approvalResultA.State
                : approvalResultB.State);
        IReadOnlyList<ToolExecutionState> linkedExecutions =
            await firstStore.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(
                ApprovalId: approvalClaim.ApprovalId,
                ApprovalClaimId: approvalClaim.ClaimId));
        ToolExecutionState linkedExecution = Assert.Single(linkedExecutions);
        Assert.Equal(approvalWinner.ExecutionId, linkedExecution.ExecutionId);
        Assert.Equal(approvalClaim, linkedExecution.Preparation.ApprovalClaim);

        ToolExecutionState timeoutState = await PersistTimeoutOutcomeAsync(
            firstStore,
            "timeout-contract");
        Assert.Equal(ToolExecutionLifecycleState.Terminal, timeoutState.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, timeoutState.EffectKnowledge);
        Assert.False(timeoutState.Result?.Success);
        Assert.Equal(ToolExecutionFailureKind.Timeout, timeoutState.Result?.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.Timeout, timeoutState.Result?.Code);
    }

    private static async Task<ToolExecutionState> PersistTimeoutOutcomeAsync(
        IToolExecutionStateStore store,
        string suffix)
    {
        ToolExecutionPreparation preparation = CreatePreparation(suffix);
        ToolExecutionPrepareResult prepared = await store.TryPrepareAsync(preparation);
        Assert.Equal(ToolExecutionPrepareOutcome.Created, prepared.Outcome);

        string startClaimId = $"start-{suffix}";
        ToolExecutionStartResult started = await store.TryStartAsync(new ToolExecutionStartRequest(
            preparation.ExecutionId,
            startClaimId,
            FixedNow.AddMinutes(1)));
        Assert.Equal(ToolExecutionStartOutcome.Started, started.Outcome);

        ToolResult timeoutResult = new(
            preparation.CallId,
            preparation.ToolId,
            false,
            string.Empty,
            "Tool execution timed out.",
            FailureKind: ToolExecutionFailureKind.Timeout,
            Code: ToolExecutionResultCodes.Timeout);
        ToolExecutionCompleteResult completed = await store.TryCompleteAsync(new ToolExecutionCompletion(
            preparation.ExecutionId,
            startClaimId,
            FixedNow.AddMinutes(2),
            ToolEffectKnowledge.Unknown,
            timeoutResult));
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        return Assert.IsType<ToolExecutionState>(completed.State);
    }

    private static ToolExecutionPreparation CreatePreparation(
        string suffix,
        ToolExecutionSourceKind sourceKind = ToolExecutionSourceKind.Direct,
        ApprovalContinuationClaimIdentity? approvalClaim = null) =>
        new(
            $"execution-{suffix}",
            sourceKind,
            $"session-{suffix}",
            $"thread-{suffix}",
            "agent-tool-execution-state",
            $"run-{suffix}",
            1,
            0,
            "test.tool",
            $"call-{suffix}",
            "{\"value\":1}",
            FixedNow,
            approvalClaim,
            new Dictionary<string, string>
            {
                ["source"] = "tool-execution-state-tests"
            });

    private static async Task<(T First, T Second)> RaceAsync<T>(
        Func<Task<T>> first,
        Func<Task<T>> second)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int ready = 0;

        async Task<T> StartAsync(Func<Task<T>> operation)
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                start.SetResult();
            }

            await start.Task;
            return await operation();
        }

        Task<T> firstTask = StartAsync(first);
        Task<T> secondTask = StartAsync(second);
        await Task.WhenAll(firstTask, secondTask);
        return (await firstTask, await secondTask);
    }

    private static void AssertStateEqual(
        ToolExecutionState? expected,
        ToolExecutionState? actual)
    {
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "agentkernel-next-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
