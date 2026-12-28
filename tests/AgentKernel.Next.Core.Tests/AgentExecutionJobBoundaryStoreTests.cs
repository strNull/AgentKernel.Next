using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionJobBoundaryStoreTests
{
    private static readonly AgentExecutionScope Scope = new("joint-session", "joint-agent");

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ExactLeaseCommitsAndHistoricalRetryAfterTerminalIsReadOnly(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        AgentRunJobDescriptor job = await f.AcquireAsync();
        AgentRunJobLeaseIdentity lease = AgentRunJobLeaseIdentity.FromDescriptor(job);
        ExecutionBoundaryCommitRequest request = await f.RequestAsync();
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await f.Store.CommitBoundaryWithJobLeaseAsync(request, lease)).Outcome);
        AgentExecutionSnapshot committed = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.Closed, committed.Admission!.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Active, committed.Record.LifecycleState);
        Assert.Equal("exit", committed.AcceptedExitReceipt!.ExitReceiptId);
        Assert.NotNull(await f.Jobs.TryFinalizeAttemptAsync(lease,
            job with { Status = AgentRunJobStatus.Completed, CompletedAtUtc = DateTimeOffset.UtcNow }, null, DateTimeOffset.UtcNow));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent,
            (await f.Reopen().CommitBoundaryWithJobLeaseAsync(request, lease)).Outcome);
        Assert.Equal(committed.Record.Version, (await f.Store.GetAsync(Scope, "execution"))!.Record.Version);
        Assert.Single((await f.Store.GetAsync(Scope, "execution"))!.ExitReceipts);
        Assert.Equal(AgentRunJobStatus.Completed, (await ((IAgentRunJobStore)f.Reopen()).GetAsync("job"))!.Status);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task WrongLeaseAndMissingSealReferenceCannotPublish(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        AgentRunJobLeaseIdentity lease = AgentRunJobLeaseIdentity.FromDescriptor(await f.AcquireAsync());
        ExecutionBoundaryCommitRequest request = await f.RequestAsync();
        foreach (AgentRunJobLeaseIdentity wrong in new[] { lease with { OwnerId = "other" },
            lease with { Attempt = lease.Attempt + 1 }, lease with { JobId = "missing" } })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
                (await f.Store.CommitBoundaryWithJobLeaseAsync(request, wrong)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Store.CommitBoundaryWithJobLeaseAsync(request with
            { AuthoritySeal = request.AuthoritySeal with { References = request.AuthoritySeal.References with { JobIds = [] } } }, lease)).Outcome);
        await f.AssertUncommittedAsync(request.Fence.ExecutionVersion);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ExpiredAndReplacedAttemptCannotPublish(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        AgentRunJobDescriptor expired = await f.AcquireAsync(expired: true);
        AgentRunJobLeaseIdentity old = AgentRunJobLeaseIdentity.FromDescriptor(expired);
        ExecutionBoundaryCommitRequest request = await f.RequestAsync();
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Store.CommitBoundaryWithJobLeaseAsync(request, old)).Outcome);
        Assert.NotNull(await f.Jobs.TryRecoverAsync(expired,
            expired with { Status = AgentRunJobStatus.Queued, OwnerId = null, LeaseUntilUtc = null, HeartbeatAtUtc = null }, DateTimeOffset.UtcNow));
        AgentRunJobDescriptor replacement = (await f.Jobs.TryAcquireAsync("job", "new-owner", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow))!;
        Assert.True(replacement.Attempt > old.Attempt);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
            (await f.Reopen().CommitBoundaryWithJobLeaseAsync(request, old)).Outcome);
        await f.AssertUncommittedAsync(request.Fence.ExecutionVersion);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task MissingJobWrongScopeAndWrongDeliveryCannotPublish(string backend)
    {
        foreach (string mismatch in new[] { "missing", "session", "agent", "thread", "delivery" })
        {
            using Fixture f = await Fixture.CreateAsync(backend, mismatch);
            AgentRunJobLeaseIdentity lease = mismatch == "missing"
                ? new("job", 1, "owner") : AgentRunJobLeaseIdentity.FromDescriptor(await f.AcquireAsync());
            ExecutionBoundaryCommitRequest request = await f.RequestAsync();
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict,
                (await f.Store.CommitBoundaryWithJobLeaseAsync(request, lease)).Outcome);
            await f.AssertUncommittedAsync(request.Fence.ExecutionVersion);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _backend;
        private readonly string _path = Path.Combine(Path.GetTempPath(), "joint-boundary-" + Guid.NewGuid().ToString("N"));
        public IAgentExecutionJobBoundaryStore Store { get; }
        public IAgentRunJobStore Jobs => Store;
        private ExecutionBoundaryFence _entry = null!;
        private Fixture(string backend)
        {
            _backend = backend;
            Directory.CreateDirectory(_path);
            Store = Reopen();
        }
        public IAgentExecutionJobBoundaryStore Reopen() => _backend switch
        {
            "memory" => Store ?? new InMemoryAgentRuntimeStore(),
            "sqlite" => new SqliteAgentStore(Path.Combine(_path, "store.db")),
            _ => new FileSystemAgentStore(_path)
        };
        public static async Task<Fixture> CreateAsync(string backend, string? mismatch = null)
        {
            Fixture f = new(backend);
            IAgentExecutionStore execution = f.Store;
            await execution.CreateAsync(new(Scope, "execution", "goal", "thread"));
            Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved,
                (await f.Store.TryReserveAdmissionAsync(new(Scope, "execution", 1, "admission", "run"))).Outcome);
            await f.Store.TryMarkAdmissionReadyAsync(new(Scope, "execution", 2, "admission", 2, "run", "thread"));
            await f.Store.TryActivateAdmissionAsync(new(Scope, "execution", 3, "admission", 2, "run",
                ExecutionAdmissionPhase.Ready, "activation", "payload", "thread"));
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.TryEnterActivatedAdmissionAsync(
                new(Scope, "execution", 4, "admission", 2, "run", "activation", "payload",
                    ExecutionActivationDeliveryKind.Job, mismatch == "delivery" ? "other-job" : "job"))).Outcome);
            f._entry = await f.FenceAsync();
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
                (await f.Store.TryDispatchWorkAsync(new(f._entry, "runtime", ExecutionWorkKind.Runtime), () => { })).Outcome);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.RegisterAuthorityReferencesAsync(new(
                f._entry, "runtime", new(["run"], "checkpoint", ["job"], [], [], [], false),
                new("checkpoint", "digest", "schema", "run", "activation", "thread")))).Outcome);
            await f.Store.BeginHandoffAsync(new(await f.FenceAsync(), "exit"));
            await f.Store.SettleWorkAsync(new(f._entry, "runtime", ExecutionWorkOutcome.Settled));
            if (mismatch != "missing")
            {
                string session = mismatch == "session" ? "other-session" : Scope.SessionId;
                string agent = mismatch == "agent" ? "other-agent" : Scope.AgentId;
                string thread = mismatch == "thread" ? "other-thread" : "thread";
                Assert.True(await f.Jobs.CreateAsync(new("job", AgentRunJobKind.Run, AgentRunJobStatus.Queued,
                    agent, session, thread, DateTimeOffset.UtcNow),
                    new("job", AgentRunJobKind.Run, AgentProfile.CreateBasic(agent, "Agent", "Test"),
                        new AgentRunRequest(session, MultimodalMessageFactory.Text(MessageRole.User, "initial"), thread))));
            }
            return f;
        }
        public async Task<AgentRunJobDescriptor> AcquireAsync(bool expired = false) =>
            (await Jobs.TryAcquireAsync("job", "owner", TimeSpan.FromMinutes(1),
                expired ? DateTimeOffset.UtcNow.AddMinutes(-5) : DateTimeOffset.UtcNow))!;
        private async Task<ExecutionBoundaryFence> FenceAsync() =>
            ExecutionBoundaryRules.CreateFence((await Store.GetAsync(Scope, "execution"))!);
        public async Task<ExecutionBoundaryCommitRequest> RequestAsync() => new(await FenceAsync(), "exit",
            ExecutionExitClassification.Returned, new("checkpoint", "digest", "schema", "run", "activation", "thread"),
            new(new(["run"], "checkpoint", ["job"], [], [], [], true), []));
        public async Task AssertUncommittedAsync(long version)
        {
            AgentExecutionSnapshot snapshot = (await Reopen().GetAsync(Scope, "execution"))!;
            Assert.Equal(version, snapshot.Record.Version);
            Assert.Null(snapshot.AcceptedExitReceipt);
            Assert.Equal(ExecutionAdmissionPhase.Activated, snapshot.Admission!.Phase);
            Assert.NotNull(snapshot.Admission.Boundary!.HandoffIntent);
        }
        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_path, recursive: true);
        }
    }
}
