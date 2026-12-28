using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionAdmissionTests
{
    private static readonly AgentExecutionScope Scope = new("admission-session", "admission-agent");

    [Fact]
    public Task InMemory_ReservationIsVersionedIdempotentScopedAndFenced()
    {
        InMemoryAgentExecutionStore store = new();
        return AssertAdmissionContractAsync(store, store);
    }

    [Fact]
    public Task InMemory_ConcurrentReservationsHaveExactlyOneWinner()
    {
        InMemoryAgentExecutionStore store = new();
        return AssertConcurrentReservationAsync(store, store);
    }

    [Fact]
    public async Task Sqlite_ReservationPersistsAcrossReopen()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "admissions.db");
            SqliteAgentStore first = new(path);
            SqliteAgentStore second = new(path);
            await AssertAdmissionContractAsync(first, second);

            SqliteAgentStore reopened = new(path);
            await AssertReopenedClaimAsync(reopened, "execution-contract", "admission-new", "run-new", 4);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task Sqlite_ConcurrentReservationsHaveExactlyOneWinner()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "race.db");
            await AssertConcurrentReservationAsync(
                new SqliteAgentStore(path), new SqliteAgentStore(path));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystem_ReservationPersistsAcrossReopen()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore first = new(root);
            FileSystemAgentStore second = new(root);
            await AssertAdmissionContractAsync(first, second);

            FileSystemAgentStore reopened = new(root);
            await AssertReopenedClaimAsync(reopened, "execution-contract", "admission-new", "run-new", 4);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystem_ConcurrentReservationsAcrossInstancesHaveExactlyOneWinner()
    {
        string root = CreateTempDirectory();
        try
        {
            // Separate instances have separate in-process gates. Correctness therefore
            // depends on the store's cross-process-compatible file lock.
            await AssertConcurrentReservationAsync(
                new FileSystemAgentStore(root), new FileSystemAgentStore(root));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static async Task AssertAdmissionContractAsync(
        IAgentExecutionAdmissionStore first,
        IAgentExecutionAdmissionStore second)
    {
        const string executionId = "execution-contract";
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await first.CreateAsync(new(
                Scope, executionId, "goal-contract", "thread-contract"))).Outcome);

        AgentExecutionScope otherScope = new("other-session", Scope.AgentId);
        ExecutionAdmissionReserveRequest reserve = new(
            Scope, executionId, 1, "admission-original", "run-original");
        Assert.Equal(ExecutionAdmissionWriteOutcome.NotFound,
            (await second.TryReserveAdmissionAsync(reserve with { Scope = otherScope })).Outcome);
        Assert.Null(await second.GetAdmissionAsync(otherScope, executionId));

        ExecutionAdmissionWriteResult reserved = await first.TryReserveAdmissionAsync(reserve);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        Assert.Equal(2, reserved.Snapshot?.Record.Version);
        Assert.Equal(2, reserved.Claim?.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionPhase.Reserved, reserved.Claim?.Phase);
        Assert.Equal("run-original", reserved.Claim?.RunId);

        ExecutionAdmissionWriteResult retry = await second.TryReserveAdmissionAsync(reserve);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, retry.Outcome);
        Assert.Equal(reserved.Claim, retry.Claim);
        Assert.Equal(2, retry.Snapshot?.Record.Version);

        await Assert.ThrowsAsync<ArgumentException>(() => first.UpdateCasAsync(new(
            Scope, executionId, 2, AgentExecutionLifecycleState.Active,
            AgentExecutionReferences.Empty)));

        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await second.TryReserveAdmissionAsync(
                reserve with { AdmissionId = "admission-other" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await second.TryReserveAdmissionAsync(
                reserve with { RunId = "run-other" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await second.TryReserveAdmissionAsync(
                reserve with
                {
                    ExpectedExecutionVersion = 2,
                    AdmissionId = "admission-other",
                    RunId = "run-other"
                })).Outcome);

        ExecutionAdmissionWriteResult closed = await first.UpdateAdmissionPhaseAsync(new(
            Scope, executionId, 2, reserve.AdmissionId,
            ExecutionAdmissionPhase.Reserved, ExecutionAdmissionPhase.Closed));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, closed.Outcome);
        // The winning admission generation is immutable across phase transitions.
        Assert.Equal(2, closed.Claim?.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionPhase.Closed, closed.Claim?.Phase);

        ExecutionAdmissionReserveRequest next = new(
            Scope, executionId, 3, "admission-new", "run-new");
        ExecutionAdmissionWriteResult nextReserved = await second.TryReserveAdmissionAsync(next);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, nextReserved.Outcome);
        Assert.Equal(4, nextReserved.Claim?.ExecutionVersion);

        ExecutionAdmissionWriteResult staleUpdate = await first.UpdateAdmissionPhaseAsync(new(
            Scope, executionId, 3, reserve.AdmissionId,
            ExecutionAdmissionPhase.Closed, ExecutionAdmissionPhase.Closed));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, staleUpdate.Outcome);
        Assert.Equal("admission-new", staleUpdate.Claim?.AdmissionId);
        Assert.Equal(4, (await first.GetAsync(Scope, executionId))?.Record.Version);

        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await first.CreateAsync(new(
                Scope, "execution-run-owner", "goal-run-owner", "thread-run-owner"))).Outcome);
        ExecutionAdmissionWriteResult duplicateRun = await first.TryReserveAdmissionAsync(new(
            Scope, "execution-run-owner", 1, "admission-run-owner", "run-new"));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, duplicateRun.Outcome);
    }

    private static async Task AssertConcurrentReservationAsync(
        IAgentExecutionAdmissionStore first,
        IAgentExecutionAdmissionStore second)
    {
        const string executionId = "execution-race";
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await first.CreateAsync(new(
                Scope, executionId, "goal-race", "thread-race"))).Outcome);

        ExecutionAdmissionWriteResult[] results = await Task.WhenAll(
            first.TryReserveAdmissionAsync(new(
                Scope, executionId, 1, "admission-a", "run-a")),
            second.TryReserveAdmissionAsync(new(
                Scope, executionId, 1, "admission-b", "run-b")));

        ExecutionAdmissionWriteResult winner = Assert.Single(
            results, result => result.Outcome == ExecutionAdmissionWriteOutcome.Reserved);
        Assert.Single(results, result => result.Outcome == ExecutionAdmissionWriteOutcome.Conflict);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await first.GetAsync(Scope, executionId));
        Assert.Equal(2, snapshot.Record.Version);
        Assert.Equal(winner.Claim, snapshot.Admission);
        Assert.Equal(winner.Claim, await second.GetAdmissionAsync(Scope, executionId));
    }

    private static async Task AssertReopenedClaimAsync(
        IAgentExecutionAdmissionStore reopened,
        string executionId,
        string admissionId,
        string runId,
        long version)
    {
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await reopened.GetAsync(Scope, executionId));
        ExecutionAdmissionClaim claim = Assert.IsType<ExecutionAdmissionClaim>(
            await reopened.GetAdmissionAsync(Scope, executionId));
        Assert.Equal(version, snapshot.Record.Version);
        Assert.Equal(admissionId, claim.AdmissionId);
        Assert.Equal(runId, claim.RunId);
        Assert.Equal(version, claim.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionPhase.Reserved, claim.Phase);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agent-execution-admission-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
