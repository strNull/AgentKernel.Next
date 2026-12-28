using System.Diagnostics;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionStoreTests
{
    private static readonly AgentDecisionKey Key = new(new("decision-host", "actor", "conversation", "agent"), "input", 1);

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task Create_Cas_AndExactRetryPreserveTheOriginalWinner(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        Assert.Equal(AgentDecisionOutcome.Created, (await fixture.Store.TryCreateAsync(initial)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Store.TryCreateAsync(initial)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryCreateAsync(initial with { DecisionId = "competitor" })).Outcome);
        AgentDecisionRecord sampled = Next(initial) with { InvocationCount = 1 };
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(sampled, 1)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Store.TryUpdateAsync(sampled, 1)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryUpdateAsync(sampled with { DiagnosticCode = "different" }, 1)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(Next(sampled), 1)).Outcome);
        AgentDecisionStoreResult retry = await fixture.Store.TryCreateAsync(initial);
        Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
        Assert.Equal(2, retry.Record!.Version);
        Assert.Equal(1, retry.Record.InvocationCount);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task ImmutableFieldsAndSnapshotFenceCannotBeOverwritten(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryCreateAsync(initial with { ScopeSnapshotRef = "snapshot-2" })).Outcome);
        AgentDecisionRecord next = Next(initial) with { InvocationCount = 1 };
        foreach (AgentDecisionRecord changed in new[]
        {
            next with { DecisionId = "other" }, next with { RequestFingerprint = "other" },
            next with { ScopeSnapshotRef = "other" }, next with { DecisionSessionId = "other" },
            next with { DecisionThreadId = "other" }, next with { InvocationLimit = 1 },
            next with { CreatedAtUtc = initial.CreatedAtUtc.AddTicks(1) }
        })
            Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(changed, 1)).Outcome);
        Assert.Equal(AgentDecisionOutcome.NotFound,
            (await fixture.Store.TryUpdateAsync(next with { Key = Key with { InputId = "other" } }, 1)).Outcome);
        Assert.Equal(1, (await fixture.Store.GetAsync(Key))!.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task ScopeIsolation_IsOrdinal_AndSnapshotIsNotASecondKey(string backend)
    {
        using Fixture fixture = new(backend);
        await fixture.Store.TryCreateAsync(Record());
        AgentDecisionKey[] isolated =
        [
            Key with { Scope = Key.Scope with { HostId = "other" } },
            Key with { Scope = Key.Scope with { ActorId = "other" } },
            Key with { Scope = Key.Scope with { ConversationId = "other" } },
            Key with { Scope = Key.Scope with { AgentId = "other" } },
            Key with { InputId = "INPUT" }, Key with { Revision = 2 }
        ];
        foreach (AgentDecisionKey key in isolated)
        {
            Assert.Null(await fixture.Store.GetAsync(key));
            Assert.Equal(AgentDecisionOutcome.Created, (await fixture.Store.TryCreateAsync(Record() with { Key = key })).Outcome);
            Assert.NotEqual(AgentDecisionStoreRules.StableKeyHash(Key), AgentDecisionStoreRules.StableKeyHash(key));
        }
        Assert.NotEqual(AgentDecisionStoreRules.StableKeyHash(Key with { InputId = "x|y" }),
            AgentDecisionStoreRules.StableKeyHash(Key with { InputId = "x", Scope = Key.Scope with { AgentId = "agent|y" } }));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task BudgetAndHostHandoffShapeAreValidated(string backend)
    {
        using Fixture fixture = new(backend);
        foreach (AgentDecisionRecord invalid in new[]
        {
            Record() with { Version = 2 }, Record() with { InvocationCount = 1 },
            Record() with { InvocationLimit = 0 }, Record() with { InvocationLimit = 3 },
            Record() with { State = AgentDecisionState.AwaitingHost },
            Record() with { ProtocolStateJson = "{}" }, Record() with { Candidate = Candidate() }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryCreateAsync(invalid));
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryUpdateAsync(Next(initial) with { InvocationCount = 2 }, 1)).Outcome);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryUpdateAsync(
            Next(initial) with { State = AgentDecisionState.AwaitingHost, InvocationCount = 1, Candidate = Candidate() }, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryUpdateAsync(
            Next(initial) with { ProtocolClosed = true }, 1));
        Assert.Equal(1, (await fixture.Store.GetAsync(Key))!.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task HostReceiptsAppendOnly_AndAllResolutionsAreRequired(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord pending = Pending(initial);
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(pending, 1)).Outcome);
        AgentDecisionRecord partial = Next(pending) with
        {
            HostReceipts = [Receipt("host-request-a", "proposal-a", AgentDecisionHostDisposition.Accepted)]
        };
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(partial, 2)).Outcome);
        AgentDecisionRecord resolved = Next(partial) with
        {
            State = AgentDecisionState.Resolved,
            HostReceipts = [.. partial.HostReceipts, Receipt("host-request-b", "proposal-b", AgentDecisionHostDisposition.Rejected)]
        };
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(resolved, 3)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Store.TryUpdateAsync(resolved, 3)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(Next(resolved), 4)).Outcome);
        Assert.Equal(2, (await fixture.Reopen().GetAsync(Key))!.HostReceipts.Count);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task AcceptedCandidateProtocolAndPriorReceiptsCannotChange(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord pending = Pending(initial);
        await fixture.Store.TryUpdateAsync(pending, 1);
        AgentDecisionRecord partial = Next(pending) with { HostReceipts = [Receipt("host-request-a", "proposal-a", AgentDecisionHostDisposition.Accepted)] };
        await fixture.Store.TryUpdateAsync(partial, 2);
        AgentDecisionRecord final = Next(partial) with
        {
            State = AgentDecisionState.Resolved,
            HostReceipts = [.. partial.HostReceipts, Receipt("host-request-b", "proposal-b", AgentDecisionHostDisposition.Accepted)]
        };
        foreach (AgentDecisionRecord changed in new[]
        {
            final with { ProtocolStateJson = "{\"changed\":true}" },
            final with { InvocationCount = 2 },
            final with { Candidate = final.Candidate! with { ReplyDrafts = ["rewritten"] } },
            final with { HostReceipts = [Receipt("host-request-a", "proposal-a", AgentDecisionHostDisposition.Rejected), final.HostReceipts[1]] }
        })
            Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(changed, 3)).Outcome);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryUpdateAsync(final with
        { HostReceipts = [partial.HostReceipts[0], Receipt("duplicate", "proposal-a", AgentDecisionHostDisposition.Accepted)] }, 3));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task ReplyOnlyRequiresExplicitEmptyReceipt_UnknownCannotBeResampled(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord pending = Pending(initial) with { Candidate = new(["reply"], [], []) };
        await fixture.Store.TryUpdateAsync(pending, 1);
        AgentDecisionRecord resolved = Next(pending) with
        {
            State = AgentDecisionState.Resolved,
            HostReceipts = [new("reply-request", "reply-fingerprint", [], DateTimeOffset.UnixEpoch)]
        };
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(resolved, 2)).Outcome);
        AgentDecisionRecord other = Record() with { Key = Key with { InputId = "unknown-input" } };
        await fixture.Store.TryCreateAsync(other);
        AgentDecisionRecord unknown = Next(other) with { InvocationCount = 1, State = AgentDecisionState.Unknown, DiagnosticCode = "decision.result_unconfirmed" };
        await fixture.Store.TryUpdateAsync(unknown, 1);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(Next(unknown) with { State = AgentDecisionState.Sampling }, 2)).Outcome);
        AgentDecisionStoreResult retried = await fixture.Reopen().TryCreateAsync(other);
        Assert.Equal(AgentDecisionOutcome.Idempotent, retried.Outcome);
        Assert.Equal(AgentDecisionState.Unknown, retried.Record!.State);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task ConcurrentHostAcceptReject_OnlyOneCasCanResolveTheProposal(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord pending = Pending(initial);
        await fixture.Store.TryUpdateAsync(pending, 1);
        AgentDecisionRecord accepted = Next(pending) with
        { HostReceipts = [Receipt("accepted-request", "proposal-a", AgentDecisionHostDisposition.Accepted)] };
        AgentDecisionRecord rejected = Next(pending) with
        { HostReceipts = [Receipt("rejected-request", "proposal-a", AgentDecisionHostDisposition.Rejected)] };
        AgentDecisionStoreResult[] outcomes = await Task.WhenAll(
            Task.Run(() => fixture.Reopen().TryUpdateAsync(accepted, 2)),
            Task.Run(() => fixture.Reopen().TryUpdateAsync(rejected, 2)));
        Assert.Single(outcomes, result => result.Outcome == AgentDecisionOutcome.Updated);
        Assert.Single(outcomes, result => result.Outcome == AgentDecisionOutcome.Conflict);
        AgentDecisionRecord winner = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(3, winner.Version);
        Assert.Single(Assert.Single(winner.HostReceipts).Resolutions);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(Next(winner) with { HostReceipts = [] }, 3)).Outcome);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task WritesAndReadsAreDetachedDeepCopies(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        List<string> replies = ["original"];
        List<string> sources = ["part-0"];
        AgentDecisionCandidate candidate = Candidate() with
        {
            ReplyDrafts = replies,
            Proposals = [Candidate().Proposals[0] with { SourcePartIds = sources }, Candidate().Proposals[1]]
        };
        AgentDecisionStoreResult written = await fixture.Store.TryUpdateAsync(Pending(initial) with { Candidate = candidate }, 1);
        replies[0] = "caller mutation";
        sources[0] = "caller mutation";
        IList<string> returnedReplies = Assert.IsAssignableFrom<IList<string>>(written.Record!.Candidate!.ReplyDrafts);
        returnedReplies[0] = "returned mutation";
        AgentDecisionRecord read = (await fixture.Store.GetAsync(Key))!;
        Assert.Equal("original", Assert.Single(read.Candidate!.ReplyDrafts));
        Assert.Equal("part-0", Assert.Single(read.Candidate.Proposals[0].SourcePartIds));
        Assert.IsAssignableFrom<IList<string>>(read.Candidate.Proposals[0].SourcePartIds)[0] = "read mutation";
        Assert.Equal("part-0", Assert.Single((await fixture.Store.GetAsync(Key))!.Candidate!.Proposals[0].SourcePartIds));
    }

    [Fact]
    public async Task FileSystem_ReopensProtocolPrivateStorage_AndRejectsCorruption()
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord initial = Record();
        await fixture.Store.TryCreateAsync(initial);
        const string protocol = "{\"schema\":1,\"private\":\"synthetic-only-continuation\",\"calls\":[\"call-a\"]}";
        await fixture.Store.TryUpdateAsync(Pending(initial) with { ProtocolStateJson = protocol }, 1);
        AgentDecisionRecord reopened = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(protocol, reopened.ProtocolStateJson);
        Assert.True(reopened.ProtocolClosed);
        Assert.DoesNotContain("synthetic-only-continuation", reopened.ToString());
        string path = Directory.GetFiles(System.IO.Path.Combine(fixture.Path, "agent-decisions"), "*.json").Single();
        await File.WriteAllTextAsync(path, "not valid json");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Reopen().GetAsync(Key));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Reopen().TryCreateAsync(initial));
    }

    [Fact]
    public Task FileSystem_RealCrossProcessRaceSelectsOneWinner() => AssertProcessRaceAsync(validation: false);

    [Fact]
    public Task FileSystem_IdenticalValidationRequestsFromTwoProcessesHaveOneOwnerAndOneSeal() =>
        AssertProcessRaceAsync(validation: true);

    private static async Task AssertProcessRaceAsync(bool validation)
    {
        using Fixture fixture = new("file");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(System.IO.Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper), $"Probe is missing: {helper}. Build its project with -c {configuration} before --no-build tests.");
        using Process first = StartProbe(helper, fixture.Path, "winner-a", validation);
        using Process second = StartProbe(helper, fixture.Path, "winner-b", validation);
        try
        {
            Assert.NotEqual(first.Id, second.Id);
            await AssertProbeReadyAsync(first, helper, configuration);
            await AssertProbeReadyAsync(second, helper, configuration);
            await Task.WhenAll(first.StandardInput.WriteLineAsync("GO"), second.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(first.WaitForExitAsync(), second.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(first.ExitCode == 0, $"Probe '{helper}' exited {first.ExitCode}: {await first.StandardError.ReadToEndAsync()}");
            Assert.True(second.ExitCode == 0, $"Probe '{helper}' exited {second.ExitCode}: {await second.StandardError.ReadToEndAsync()}");
            string[] outcomes = [(await first.StandardOutput.ReadToEndAsync()).Trim(), (await second.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(outcomes, value => value == nameof(AgentDecisionOutcome.Created));
            Assert.Single(outcomes, value => value == (validation
                ? nameof(AgentDecisionOutcome.Idempotent) : nameof(AgentDecisionOutcome.Conflict)));
            AgentDecisionRecord owner = (await fixture.Reopen().GetAsync(Key))!;
            if (validation)
            {
                Assert.Equal("shared-decision", owner.DecisionId);
                Assert.Equal(3, owner.Version);
                Assert.Equal(1, owner.InvocationCount);
                Assert.Equal(AgentDecisionState.AwaitingHost, owner.State);
                Assert.Equal(outcomes[0] == nameof(AgentDecisionOutcome.Created) ? "winner-a" : "winner-b",
                    Assert.Single(owner.Candidate!.ReplyDrafts));
                AgentDecisionValidationAttempt attempt = Assert.Single(owner.Validation!.Attempts);
                Assert.Equal(AgentDecisionValidationDisposition.Ready, attempt.Disposition);
                Assert.Equal(AgentDecisionValidationRules.CandidateDigest(owner.Candidate), attempt.CandidateDigest);
                Assert.Empty(owner.HostReceipts);
            }
            else
            {
                Assert.Contains(owner.DecisionId, new[] { "winner-a", "winner-b" });
                Assert.Equal(1, owner.Version);
            }
        }
        finally
        {
            if (!first.HasExited) first.Kill(entireProcessTree: true);
            if (!second.HasExited) second.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task InMemory_ConcurrentCreatesSelectOneWinner_AndNewInstanceIsEmpty()
    {
        IAgentDecisionStore store = new InMemoryAgentDecisionStore();
        AgentDecisionStoreResult[] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(index =>
            Task.Run(() => store.TryCreateAsync(Record() with { DecisionId = "candidate-" + index }))));
        Assert.Single(results, result => result.Outcome == AgentDecisionOutcome.Created);
        Assert.Equal(15, results.Count(result => result.Outcome == AgentDecisionOutcome.Conflict));
        Assert.False(store.IsDurable);
        Assert.Null(await new InMemoryAgentDecisionStore().GetAsync(Key));
    }

    private static Process StartProbe(string helper, string root, string decisionId, bool validation)
    {
        ProcessStartInfo info = new("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string argument in new[] { helper, root, decisionId, "decision" }) info.ArgumentList.Add(argument);
        if (validation) info.ArgumentList.Add("validate");
        return Process.Start(info)!;
    }

    private static async Task AssertProbeReadyAsync(Process process, string helper, string configuration)
    {
        string? ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        if (ready == "READY") return;
        string stderr;
        try { stderr = await process.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { stderr = "Probe did not close stderr before the diagnostic timeout."; }
        string exit = process.HasExited ? process.ExitCode.ToString() : "still running";
        Assert.Fail($"Probe '{helper}' did not enter the decision branch (stdout={ready ?? "<EOF>"}, exit={exit}). " +
            $"Build AgentKernel.Next.BoundaryStore.ProcessProbe.csproj with -c {configuration}; do not reuse a stale DLL. stderr: {stderr}");
    }

    private static AgentDecisionRecord Record() => new(Key, "decision", "fingerprint", "snapshot-1", 1,
        AgentDecisionState.Sampling, 0, 2, "decision-session", "decision-thread", null, [], null, false, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static AgentDecisionRecord Next(AgentDecisionRecord record) => record with
    { Version = record.Version + 1, UpdatedAtUtc = record.UpdatedAtUtc.AddSeconds(1) };

    private static AgentDecisionRecord Pending(AgentDecisionRecord record) => Next(record) with
    { State = AgentDecisionState.AwaitingHost, InvocationCount = 1, Candidate = Candidate(), ProtocolClosed = true, ProtocolStateJson = "{\"closed\":true}" };

    private static AgentDecisionCandidate Candidate() => new(["candidate reply"], [],
    [
        new("proposal-a", "a", "host.action", "1", "{\"value\":1}", ["part-0"], [], ["constraint"]),
        new("proposal-b", "b", "host.other", "1", "{}", ["part-0"], ["proposal-a"], [])
    ]);

    private static AgentDecisionHostReceipt Receipt(string requestId, string proposalId, AgentDecisionHostDisposition disposition) =>
        new(requestId, "fingerprint-" + requestId, [new(proposalId, disposition, "authority-" + requestId)], DateTimeOffset.UnixEpoch);

    private sealed class Fixture : IDisposable
    {
        private readonly string _backend;
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "decision-store-tests-" + Guid.NewGuid().ToString("N"));
        public IAgentDecisionStore Store { get; }
        public Fixture(string backend)
        {
            _backend = backend;
            Store = backend == "file" ? new FileSystemAgentDecisionStore(Path) : new InMemoryAgentDecisionStore();
        }
        public IAgentDecisionStore Reopen() => _backend == "file" ? new FileSystemAgentDecisionStore(Path) : Store;
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
