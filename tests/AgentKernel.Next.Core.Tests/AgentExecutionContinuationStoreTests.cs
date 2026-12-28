using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionContinuationStoreTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task BindingIsDurableImmutableAndSameRequestRetryDoesNotAdvanceVersion(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionContinuationBindRequest request = await f.RequestAsync();
        ExecutionContinuationWriteResult bound = await f.Store.TryBindContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        Assert.Equal(request.ExpectedExecutionVersion + 1, bound.Snapshot!.Record.Version);
        IAgentExecutionContinuationStore reopened = f.Reopen();
        ExecutionContinuationRecord record = (await reopened.GetContinuationAsync(Scope, "execution", "request"))!;
        Assert.Equal(bound.Continuation, record);
        AgentExecutionSnapshot snapshot = (await reopened.GetAsync(Scope, "execution"))!;
        Assert.Equal(JsonSerializer.Serialize(request.Payload), JsonSerializer.Serialize(Assert.Single(snapshot.ContinuationPayloads).Payload));
        MultimodalMessage message = snapshot.ContinuationPayloads[0].Payload.RunRequest!.UserMessage;
        Assert.Equal("retained input", Assert.IsType<TextMessagePart>(message.Parts[0]).Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<ImageMessagePart>(message.Parts[1]).Data);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await reopened.TryBindContinuationAsync(request)).Outcome);
        ExecutionContinuationWriteResult sameIntent = await reopened.TryBindContinuationAsync(request with { Plan = new("losing-admission", "losing-activation", "losing-run") { ActivationPayloadIdentity = "payload" } });
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, sameIntent.Outcome);
        Assert.Equal(record.Plan, sameIntent.Continuation!.Plan);
        Assert.Equal(snapshot.Record.Version, (await reopened.GetAsync(Scope, "execution"))!.Record.Version);
        foreach (ExecutionContinuationBindRequest changed in new[]
        {
            request with { Fingerprint = "changed" }, request with { Schema = "changed" },
            request with { ExpectedExecutionVersion = request.ExpectedExecutionVersion + 1 },
            request with { PredecessorExitReceiptId = "different" },
            request with { Intent = ExecutionContinuationIntent.ApprovalContinuation },
            request with { Payload = request.Payload with { Agent = request.Payload.Agent with { SystemPrompt = "changed" } } },
            request with { Payload = request.Payload with { RunRequest = request.Payload.RunRequest! with { UserMessage = request.Payload.RunRequest.UserMessage with { Parts = [new TextMessagePart("different content")] } } } },
            request with { Payload = request.Payload with { RunRequest = request.Payload.RunRequest! with { UserMessage = request.Payload.RunRequest.UserMessage with { Parts = [new TextMessagePart("retained input"), new ImageMessagePart("image/png", [4, 5, 6])] } } } }
        })
            Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await reopened.TryBindContinuationAsync(changed)).Outcome);
        Assert.Equal(record, await reopened.GetContinuationAsync(Scope, "execution", "request"));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task CompetingRequestsHaveOneOwnerAndScopeCannotObserveOrMutateIt(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionContinuationBindRequest request = await f.RequestAsync();
        ExecutionContinuationWriteResult[] results = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindContinuationAsync(request)),
            Task.Run(() => f.Reopen().TryBindContinuationAsync(request with { RequestId = "competitor", Plan = new("other-admission", "other-activation", "other-run") { ActivationPayloadIdentity = "payload" } })));
        Assert.Single(results, r => r.Outcome == ExecutionContinuationWriteOutcome.Bound);
        Assert.Single(results, r => r.Outcome == ExecutionContinuationWriteOutcome.Conflict);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Single(snapshot.Continuations);
        AgentExecutionScope other = new("different-session", Scope.AgentId);
        Assert.Null(await f.Store.GetContinuationAsync(other, "execution", snapshot.Continuations[0].RequestId));
        Assert.Equal(ExecutionContinuationWriteOutcome.NotFound, (await f.Store.TryBindContinuationAsync(request with { Scope = other })).Outcome);
        Assert.Equal(snapshot.Record.Version, (await f.Store.GetAsync(Scope, "execution"))!.Record.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task SameRequestConcurrentRetryConvergesAndStaleNewRequestFails(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionContinuationBindRequest request = await f.RequestAsync();
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Store.TryBindContinuationAsync(request with { ExpectedExecutionVersion = request.ExpectedExecutionVersion - 1 })).Outcome);
        ExecutionContinuationWriteResult[] results = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindContinuationAsync(request)),
            Task.Run(() => f.Reopen().TryBindContinuationAsync(request)));
        Assert.Single(results, r => r.Outcome == ExecutionContinuationWriteOutcome.Bound);
        Assert.Single(results, r => r.Outcome == ExecutionContinuationWriteOutcome.Idempotent);
        Assert.Equal(results[0].Continuation, results[1].Continuation);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task BoundRequestBlocksUnownedLowLevelReservationReadyActivationAndEntry(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionContinuationBindRequest request = await f.RequestAsync();
        await f.Store.TryBindContinuationAsync(request);
        AgentExecutionSnapshot snapshot = (await f.Store.GetAsync(Scope, "execution"))!;
        ExecutionAdmissionReserveRequest reserve = new(Scope, "execution", snapshot.Record.Version, "next-admission", "next-run") { PredecessorExitReceiptId = "exit" };
        foreach (string? owner in new string?[] { null, "intruder" })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve with { ContinuationRequestId = owner })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve with { ContinuationRequestId = "request", RunId = "different-run" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryReserveAdmissionAsync(reserve with { ContinuationRequestId = "request", AdmissionId = "different-admission" })).Outcome);
        ExecutionAdmissionWriteResult reserved = await f.Store.TryReserveAdmissionAsync(reserve with { ContinuationRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        long generation = reserved.Claim!.ExecutionVersion;
        ExecutionAdmissionReadyRequest ready = new(Scope, "execution", reserved.Snapshot!.Record.Version, "next-admission", generation, "next-run", "thread");
        foreach (string? owner in new string?[] { null, "intruder" })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryMarkAdmissionReadyAsync(ready with { ContinuationRequestId = owner })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryMarkAdmissionReadyAsync(ready with { ContinuationRequestId = "request", Kind = ExecutionActivationKind.ApprovalResume, ApprovalId = "unrelated-approval" })).Outcome);
        ExecutionAdmissionWriteResult readied = await f.Store.TryMarkAdmissionReadyAsync(ready with { ContinuationRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, readied.Outcome);
        ExecutionAdmissionActivationRequest activate = new(Scope, "execution", readied.Snapshot!.Record.Version, "next-admission", generation, "next-run", ExecutionAdmissionPhase.Ready, "next-activation", "payload", "thread");
        foreach (string? owner in new string?[] { null, "intruder" })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activate with { ContinuationRequestId = owner })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activate with { ContinuationRequestId = "request", ActivationId = "different-activation" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryActivateAdmissionAsync(activate with { ContinuationRequestId = "request", PayloadIdentity = "different-payload" })).Outcome);
        ExecutionAdmissionWriteResult activated = await f.Store.TryActivateAdmissionAsync(activate with { ContinuationRequestId = "request" });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, activated.Outcome);
        ExecutionActivationEntryRequest enter = new(Scope, "execution", activated.Snapshot!.Record.Version, "next-admission", generation, "next-run", "next-activation", "payload", ExecutionActivationDeliveryKind.Job, "next-run");
        foreach (string? owner in new string?[] { null, "intruder" })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryEnterActivatedAdmissionAsync(enter with { ContinuationRequestId = owner })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.TryEnterActivatedAdmissionAsync(enter with { ContinuationRequestId = "request", DeliveryKind = ExecutionActivationDeliveryKind.Direct })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.TryEnterActivatedAdmissionAsync(enter with { ContinuationRequestId = "request" })).Outcome);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(request)).Outcome);
        Assert.Equal("next-admission", (await f.Store.GetAsync(Scope, "execution"))!.Admission!.AdmissionId);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task WaitingApprovalAcceptanceRequiresBoundRequestOwner(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend, approval: true);
        ExecutionContinuationBindRequest request = await f.RequestAsync(approval: true);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(request)).Outcome);
        ExecutionHandoffAcceptRequest accept = new(ExecutionBoundaryRules.CreateFence((await f.Store.GetAsync(Scope, "execution"))!), "exit", new(ExecutionControlReferenceKind.Approval, "approval"));
        foreach (string? owner in new string?[] { null, "intruder" })
            Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.AcceptHandoffAsync(accept with { ContinuationRequestId = owner })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.AcceptHandoffAsync(accept with { ContinuationRequestId = "request" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, (await f.Reopen().AcceptHandoffAsync(accept with { ContinuationRequestId = "request" })).Outcome);
    }

    [Fact]
    public async Task FileSystem_TwoRealProcessesBindOnlyOneContinuationOwner()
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
            ExecutionContinuationRecord owner = Assert.Single((await f.Reopen().GetAsync(Scope, "execution"))!.Continuations);
            Assert.Contains(owner.RequestId, new[] { "request-a", "request-b" });
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }
    }

    private static Process Start(string helper, string path, string request)
    {
        ProcessStartInfo start = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { helper, path, request, "continuation" }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "continuation-store-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _backend;
        public IAgentExecutionContinuationStore Store { get; }
        private Fixture(string backend) { _backend = backend; Directory.CreateDirectory(Path); Store = Reopen(); }
        public IAgentExecutionContinuationStore Reopen() => _backend switch
        { "memory" => Store ?? new InMemoryAgentExecutionStore(), "sqlite" => new SqliteAgentStore(System.IO.Path.Combine(Path, "store.db")), _ => new FileSystemAgentStore(Path) };
        public static async Task<Fixture> CreateAsync(string backend, bool approval = false)
        {
            Fixture f = new(backend);
            await f.Store.CreateAsync(new(Scope, "execution", "goal", "thread"));
            await f.Store.TryReserveAdmissionAsync(new(Scope, "execution", 1, "admission", "run"));
            await f.Store.TryMarkAdmissionReadyAsync(new(Scope, "execution", 2, "admission", 2, "run", "thread"));
            await f.Store.TryActivateAdmissionAsync(new(Scope, "execution", 3, "admission", 2, "run", ExecutionAdmissionPhase.Ready, "activation", "payload", "thread"));
            await f.Store.TryEnterActivatedAdmissionAsync(new(Scope, "execution", 4, "admission", 2, "run", "activation", "payload", ExecutionActivationDeliveryKind.Direct, "delivery"));
            ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence((await f.Store.GetAsync(Scope, "execution"))!);
            await f.Store.TryDispatchWorkAsync(new(fence, "runtime", ExecutionWorkKind.Runtime), () => { });
            AgentExecutionReferences refs = new(["run"], "checkpoint", [], approval ? ["approval"] : [], [], [], true);
            ExecutionCheckpointBinding binding = new("checkpoint", "digest", "schema", "run", "activation", "thread");
            await f.Store.RegisterAuthorityReferencesAsync(new(fence, "runtime", refs, binding));
            await f.Store.SettleWorkAsync(new(fence, "runtime", ExecutionWorkOutcome.Settled));
            await f.Store.BeginHandoffAsync(new(ExecutionBoundaryRules.CreateFence((await f.Store.GetAsync(Scope, "execution"))!), "exit"));
            ExecutionBoundaryCommitRequest commit = new(ExecutionBoundaryRules.CreateFence((await f.Store.GetAsync(Scope, "execution"))!), "exit",
                approval ? ExecutionExitClassification.WaitingForApproval : ExecutionExitClassification.Returned, binding, new(refs, []),
                approval ? new(ExecutionControlReferenceKind.Approval, "approval") : null);
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await f.Store.CommitBoundaryAsync(commit)).Outcome);
            return f;
        }
        public async Task<ExecutionContinuationBindRequest> RequestAsync(bool approval = false) => new("request", Scope, "execution",
            (await Store.GetAsync(Scope, "execution"))!.Record.Version, "exit", "fingerprint", "schema", approval ? ExecutionContinuationIntent.ApprovalContinuation : ExecutionContinuationIntent.NormalResume,
            new("next-admission", "next-activation", approval ? "run" : "next-run") { ActivationPayloadIdentity = "payload" }, approval
                ? new("approval-job", AgentRunJobKind.ResumeApproval, AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System"), ApprovalResumeRequest: new(Scope.SessionId, "thread", "approval", ApprovalDecisionKind.Rejected))
                : new("next-run", AgentRunJobKind.Run, AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System"),
                    new(Scope.SessionId, new("message", MessageRole.User, [new TextMessagePart("retained input"), new ImageMessagePart("image/png", [1, 2, 3])], DateTimeOffset.UnixEpoch), "thread")));
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(Path, true); }
    }
}
