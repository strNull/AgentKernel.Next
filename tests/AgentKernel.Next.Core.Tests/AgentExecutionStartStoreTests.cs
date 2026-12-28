using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionStartStoreTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task StartBinding_ReopensImmutablePayload_AndExactRetryDoesNotAdvanceVersion(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest request = Request();
        ExecutionStartWriteResult bound = await f.Store.TryBindStartAsync(request);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, bound.Outcome);
        Assert.Equal(2, bound.Snapshot!.Record.Version);
        IAgentExecutionStartStore reopened = f.Reopen();
        Assert.Equal(bound.Start, await reopened.GetStartAsync(Scope, "execution", "request"));
        AgentExecutionSnapshot snapshot = (await reopened.GetAsync(Scope, "execution"))!;
        Assert.Equal(JsonSerializer.Serialize(request.Payload), JsonSerializer.Serialize(snapshot.StartPayload!.Payload));
        MultimodalMessage message = snapshot.StartPayload.Payload.RunRequest!.UserMessage;
        Assert.Equal("retained input", Assert.IsType<TextMessagePart>(message.Parts[0]).Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<ImageMessagePart>(message.Parts[1]).Data);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await reopened.TryBindStartAsync(request)).Outcome);
        ExecutionStartWriteResult same = await reopened.TryBindStartAsync(request with
        { Plan = new("losing-admission", "losing-activation", "losing-run") { ActivationPayloadIdentity = "payload" } });
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, same.Outcome);
        Assert.Equal(bound.Start!.Plan, same.Start!.Plan);
        foreach (ExecutionStartBindRequest changed in new[]
        {
            request with { Fingerprint = "changed" }, request with { Schema = "changed" },
            request with { ExpectedExecutionVersion = 2 }, request with { RequestId = "other" },
            request with { Payload = request.Payload with { Agent = request.Payload.Agent with { SystemPrompt = "changed" } } },
            request with { Payload = request.Payload with { RunRequest = request.Payload.RunRequest! with
                { UserMessage = request.Payload.RunRequest.UserMessage with { Parts = [new TextMessagePart("changed")] } } } }
        })
            Assert.Equal(ExecutionStartWriteOutcome.Conflict, (await reopened.TryBindStartAsync(changed)).Outcome);
        Assert.Equal(2, (await reopened.GetAsync(Scope, "execution"))!.Record.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task CompetingRequests_OneOwner_AndScopeIsolation(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest request = Request();
        Assert.Equal(ExecutionStartWriteOutcome.Conflict,
            (await f.Store.TryBindStartAsync(request with { ExpectedExecutionVersion = 2 })).Outcome);
        ExecutionStartWriteResult[] results = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindStartAsync(request)),
            Task.Run(() => f.Reopen().TryBindStartAsync(request with { RequestId = "competitor" })));
        Assert.Single(results, r => r.Outcome == ExecutionStartWriteOutcome.Bound);
        Assert.Single(results, r => r.Outcome == ExecutionStartWriteOutcome.Conflict);
        AgentExecutionScope other = new("other", Scope.AgentId);
        Assert.Null(await f.Store.GetStartAsync(other, "execution", "request"));
        Assert.Equal(ExecutionStartWriteOutcome.NotFound, (await f.Store.TryBindStartAsync(request with { Scope = other })).Outcome);
        Assert.Equal(2, (await f.Reopen().GetAsync(Scope, "execution"))!.Record.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ConcurrentSameRequest_ConvergesOnOnePlan(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartWriteResult[] results = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindStartAsync(Request())),
            Task.Run(() => f.Reopen().TryBindStartAsync(Request())));
        Assert.Single(results, r => r.Outcome == ExecutionStartWriteOutcome.Bound);
        Assert.Single(results, r => r.Outcome == ExecutionStartWriteOutcome.Idempotent);
        Assert.Equal(results[0].Start, results[1].Start);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task BoundStart_FencesEveryLowLevelActivationTransition(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        await f.Store.TryBindStartAsync(Request());
        ExecutionAdmissionReserveRequest reserve = new(Scope, "execution", 2, "admission", "run");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve with { StartRequestId = "other" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve with { StartRequestId = "request", RunId = "other" })).Outcome);
        ExecutionAdmissionWriteResult reserved = await f.Store.TryReserveAdmissionAsync(reserve with { StartRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        long generation = reserved.Claim!.ExecutionVersion;
        ExecutionAdmissionReadyRequest ready = new(Scope, "execution", reserved.Snapshot!.Record.Version, "admission", generation, "run", "thread");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryMarkAdmissionReadyAsync(ready)).Outcome);
        ExecutionAdmissionWriteResult readied = await f.Store.TryMarkAdmissionReadyAsync(ready with { StartRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, readied.Outcome);
        ExecutionAdmissionActivationRequest activate = new(Scope, "execution", readied.Snapshot!.Record.Version, "admission", generation, "run", ExecutionAdmissionPhase.Ready, "activation", "payload", "thread");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activate)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activate with { StartRequestId = "request", PayloadIdentity = "different" })).Outcome);
        ExecutionAdmissionWriteResult activated = await f.Store.TryActivateAdmissionAsync(activate with { StartRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, activated.Outcome);
        ExecutionActivationEntryRequest enter = new(Scope, "execution", activated.Snapshot!.Record.Version, "admission", generation, "run", "activation", "payload", ExecutionActivationDeliveryKind.Job, "run");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryEnterActivatedAdmissionAsync(enter)).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryEnterActivatedAdmissionAsync(enter with { StartRequestId = "request", DeliveryKind = ExecutionActivationDeliveryKind.Direct })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.TryEnterActivatedAdmissionAsync(enter with { StartRequestId = "request" })).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await f.Reopen().TryBindStartAsync(Request())).Outcome);
    }

    [Fact]
    public async Task FileSystem_RealCrossProcessStartRace_HasOneOwner()
    {
        using Fixture f = await Fixture.CreateAsync("file");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        using Process a = Start(helper, f.Path, "request-a");
        using Process b = Start(helper, f.Path, "request-b");
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, a.ExitCode); Assert.Equal(0, b.ExitCode);
            string[] results = [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(results, r => r == "Bound"); Assert.Single(results, r => r == "Conflict");
            ExecutionStartRecord owner = Assert.IsType<ExecutionStartRecord>((await f.Reopen().GetAsync(Scope, "execution"))!.Start);
            Assert.Contains(owner.RequestId, new[] { "request-a", "request-b" });
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }
    }

    private static Process Start(string helper, string path, string request)
    {
        ProcessStartInfo start = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { helper, path, request, "start" }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private static ExecutionStartBindRequest Request() => new("request", Scope, "execution", 1, "fingerprint", "schema",
        new("admission", "activation", "run") { ActivationPayloadIdentity = "payload" },
        new("run", AgentRunJobKind.Run, AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System"),
            new(Scope.SessionId, new("message", MessageRole.User, [new TextMessagePart("retained input"), new ImageMessagePart("image/png", [1, 2, 3])], DateTimeOffset.UnixEpoch), "thread")));

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "start-store-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _backend;
        public IAgentExecutionStartStore Store { get; }
        private Fixture(string backend) { _backend = backend; Directory.CreateDirectory(Path); Store = Reopen(); }
        public IAgentExecutionStartStore Reopen() => _backend switch
        { "memory" => Store ?? new InMemoryAgentExecutionStore(), "sqlite" => new SqliteAgentStore(System.IO.Path.Combine(Path, "store.db")), _ => new FileSystemAgentStore(Path) };
        public static async Task<Fixture> CreateAsync(string backend)
        {
            Fixture f = new(backend);
            await f.Store.CreateAsync(new(Scope, "execution", "goal", "thread"));
            return f;
        }
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(Path, true); }
    }
}
