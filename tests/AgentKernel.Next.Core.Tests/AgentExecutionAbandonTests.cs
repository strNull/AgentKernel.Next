using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionAbandonTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");

    [Theory]
    [InlineData("memory", false)]
    [InlineData("file", false)]
    [InlineData("sqlite", false)]
    [InlineData("memory", true)]
    [InlineData("file", true)]
    [InlineData("sqlite", true)]
    public async Task ExplicitAbandon_PreservesHistoricalAuthority_AndBlocksAllNewExecution(string backend, bool unknown)
    {
        await using Fixture f = await Fixture.CreateAsync(backend);
        await f.RunToExitAsync(unknown);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        string history = JsonSerializer.Serialize(await f.Kernel.ConversationStore.GetMessagesAsync("thread", 100));
        string effects = JsonSerializer.Serialize(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        string jobs = JsonSerializer.Serialize(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        AgentExecutionAbandonRequest request = f.Request(before);
        if (unknown)
        {
            Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, before.Record.LifecycleState);
            Assert.Equal(ExecutionExitClassification.UnsettledEffect, before.AcceptedExitReceipt!.Classification);
            Assert.Equal(ToolEffectKnowledge.Unknown, (await f.Tools.GetToolExecutionStateAsync("unknown-effect"))!.EffectKnowledge);
        }
        AgentExecutionAbandonResult result = await f.Kernel.AbandonAgentExecutionAsync(request);
        Assert.True(result.Disposition == AgentExecutionAbandonDisposition.Abandoned, string.Join(",", result.Issues));
        if (unknown) Assert.Contains("unknown-effect", result.UnresolvedToolExecutionIds!);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.Abandoned, after.Record.LifecycleState);
        Assert.True(AgentExecutionStoreRules.IsTerminal(after.Record.LifecycleState));
        Assert.Equal(before.Record.Version + 1, after.Record.Version);
        Assert.Equal(request, after.Abandon!.Request);
        Assert.Equal(after.Record.Version, after.Abandon.CommittedExecutionVersion);
        Assert.Equal(JsonSerializer.Serialize(before.AcceptedExitReceipt), JsonSerializer.Serialize(after.AcceptedExitReceipt));
        Assert.Equal(JsonSerializer.Serialize(before.ExitReceipts), JsonSerializer.Serialize(after.ExitReceipts));
        Assert.Equal(JsonSerializer.Serialize(before.Admission), JsonSerializer.Serialize(after.Admission));
        Assert.Equal(history, JsonSerializer.Serialize(await f.Kernel.ConversationStore.GetMessagesAsync("thread", 100)));
        Assert.Equal(effects, JsonSerializer.Serialize(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId))));
        Assert.Equal(jobs, JsonSerializer.Serialize(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId))));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync("thread", 100), x => x.Role == MessageRole.Tool);
        Assert.Equal(0, f.Tool.Calls);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.StartAgentExecutionAsync(f.Start with { StartRequestId = "new-start", ExpectedExecutionVersion = after.Record.Version })).Disposition);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.StartAgentExecutionAsync(f.Start)).Disposition);
        IAgentExecutionAdmissionStore admissions = (IAgentExecutionAdmissionStore)f.Runtime;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryReserveAdmissionAsync(
            new(Scope, "execution", after.Record.Version, "new-admission", "new-run"))).Outcome);
        ExecutionAdmissionClaim claim = before.Admission!;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryMarkAdmissionReadyAsync(
            new(Scope, "execution", after.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId, "thread") { StartRequestId = "start" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryActivateAdmissionAsync(
            new(Scope, "execution", after.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId, ExecutionAdmissionPhase.Ready,
                claim.ActivationReceipt!.ActivationId, claim.ActivationReceipt.PayloadIdentity, "thread") { StartRequestId = "start" })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryEnterActivatedAdmissionAsync(
            new(Scope, "execution", after.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId,
                claim.ActivationReceipt.ActivationId, claim.ActivationReceipt.PayloadIdentity, ExecutionActivationDeliveryKind.Job,
                claim.EntryReceipt!.DeliveryId) { StartRequestId = "start" })).Outcome);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(f.Continue(after, "normal"))).Disposition);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(f.Continue(after, "approval") with
            { Intent = ExecutionContinuationIntent.ApprovalContinuation, RunRequest = null,
                ApprovalRequest = new(Scope.SessionId, "thread", "absent", ApprovalDecisionKind.Approved) })).Disposition);
        Assert.Equal(1, f.Model.Calls);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task DurableLostResponse_ReopenRetryAndDiagnose_KeepSameOwnerAndVersion(string backend)
    {
        await using Fixture f = await Fixture.CreateAsync(backend);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionAbandonRequest request = f.Request(before);
        // Commit is delivered to storage, but the caller loses its response.
        _ = await f.Kernel.AbandonAgentExecutionAsync(request);
        await f.ReopenAsync();
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        AgentExecutionAbandonResult retried = await f.Kernel.AbandonAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionAbandonDisposition.Idempotent, retried.Disposition);
        AgentExecutionAbandonResult diagnosed = await f.Kernel.DiagnoseAgentExecutionAbandonAsync(Scope, "execution", request.RequestId);
        Assert.Equal(AgentExecutionAbandonDisposition.Abandoned, diagnosed.Disposition);
        Assert.Equal(committed.Abandon, retried.Snapshot!.Abandon);
        Assert.Equal(committed.Abandon, diagnosed.Snapshot!.Abandon);
        Assert.Equal(committed.Record.Version, (await f.CurrentAsync()).Record.Version);
        foreach (AgentExecutionAbandonRequest changed in new[]
        {
            request with { RequestId = "different" }, request with { ReasonCode = "changed" },
            request with { SanitizedReason = "changed" }, request with { ExpectedExecutionVersion = before.Record.Version + 1 }
        }) Assert.Equal(AgentExecutionAbandonDisposition.Conflict, (await f.Kernel.AbandonAgentExecutionAsync(changed)).Disposition);
        Assert.Equal(AgentExecutionAbandonDisposition.NotFound,
            (await f.Kernel.AbandonAgentExecutionAsync(request with { Scope = new("other", Scope.AgentId) })).Disposition);
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task DifferentRequestsRace_ExactlyOneDurableAbandonOwner(string backend)
    {
        await using Fixture f = await Fixture.CreateAsync(backend);
        await f.RunToExitAsync();
        AgentExecutionAbandonRequest request = f.Request(await f.CurrentAsync());
        using Barrier barrier = new(2);
        Task<AgentExecutionAbandonResult> Invoke(string id) => Task.Run(async () =>
        { barrier.SignalAndWait(); return await f.Kernel.AbandonAgentExecutionAsync(request with { RequestId = id }); });
        AgentExecutionAbandonResult[] results = await Task.WhenAll(Invoke("a"), Invoke("b"));
        Assert.Single(results, x => x.Disposition == AgentExecutionAbandonDisposition.Abandoned);
        Assert.Single(results, x => x.Disposition == AgentExecutionAbandonDisposition.Conflict);
        await f.ReopenAsync();
        Assert.Contains((await f.CurrentAsync()).Abandon!.Request.RequestId, new[] { "a", "b" });
    }

    [Theory]
    [InlineData("memory", false)]
    [InlineData("file", false)]
    [InlineData("sqlite", false)]
    [InlineData("memory", true)]
    [InlineData("file", true)]
    [InlineData("sqlite", true)]
    public async Task ResumeOrApprovalContinuationRace_OneExecutionAuthorityPathWins(string backend, bool approval)
    {
        await using Fixture f = await Fixture.CreateAsync(backend, approval);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationRequest next = f.Continue(before, "next");
        if (approval)
        {
            ApprovalRequest pending = (await f.Kernel.GetJobResultAsync(f.JobId!))!.PendingApproval!;
            string code = ApprovalResolutionCodes.FromDecision(ApprovalDecisionKind.Rejected);
            Dictionary<string, string> metadata = new(pending.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = ApprovalDecisionKind.Rejected.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            await ((IApprovalStore)f.Runtime).TryRecordDecisionAsync(pending,
                new(pending.ApprovalId, ApprovalDecisionKind.Rejected, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
            next = next with { Intent = ExecutionContinuationIntent.ApprovalContinuation, RunRequest = null,
                ApprovalRequest = new(Scope.SessionId, "thread", pending.ApprovalId, ApprovalDecisionKind.Rejected) };
        }
        using Barrier barrier = new(2);
        Task<AgentExecutionAbandonResult> abandon = Task.Run(async () => { barrier.SignalAndWait(); return await f.Kernel.AbandonAgentExecutionAsync(f.Request(before)); });
        Task<AgentExecutionContinuationResult> resume = Task.Run(async () => { barrier.SignalAndWait(); return await f.Kernel.ContinueAgentExecutionAsync(next); });
        await Task.WhenAll(abandon, resume);
        AgentExecutionAbandonResult abandonResult = await abandon;
        AgentExecutionContinuationResult resumeResult = await resume;
        bool abandoned = abandonResult.Disposition == AgentExecutionAbandonDisposition.Abandoned;
        bool submitted = resumeResult.Disposition == AgentExecutionContinuationDisposition.JobSubmitted;
        Assert.True(abandoned ^ submitted, $"abandon={abandonResult.Disposition}:{string.Join(',', abandonResult.Issues)} resume={resumeResult.Disposition}:{string.Join(',', resumeResult.Issues)}");
        if (submitted) await f.WaitForExitAsync(resumeResult.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(abandoned, after.Record.LifecycleState == AgentExecutionLifecycleState.Abandoned);
        Assert.Equal(abandoned ? 1 : 2, (await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId))).Count);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync("thread", 100), x => x.Role == MessageRole.Tool);
    }

    [Theory]
    [InlineData("file", ApprovalDecisionKind.Approved)]
    [InlineData("sqlite", ApprovalDecisionKind.Approved)]
    [InlineData("file", ApprovalDecisionKind.Rejected)]
    [InlineData("sqlite", ApprovalDecisionKind.Rejected)]
    [InlineData("file", ApprovalDecisionKind.Cancelled)]
    [InlineData("sqlite", ApprovalDecisionKind.Cancelled)]
    public async Task PendingApproval_AbandonPreservesApproval_AndLaterDecisionNeverDispatches(string backend, ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync(backend, approval: true);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        ApprovalRequest pending = (await f.Kernel.GetJobResultAsync(f.JobId!))!.PendingApproval!;
        IApprovalStore approvals = (IApprovalStore)f.Runtime;
        string persisted = JsonSerializer.Serialize(await approvals.GetAsync(pending.ApprovalId));
        Assert.Equal(AgentExecutionAbandonDisposition.Abandoned,
            (await f.Kernel.AbandonAgentExecutionAsync(f.Request(before))).Disposition);
        Assert.Equal(persisted, JsonSerializer.Serialize(await approvals.GetAsync(pending.ApprovalId)));
        Assert.Null(await approvals.GetContinuationAsync(pending.ApprovalId));
        string code = ApprovalResolutionCodes.FromDecision(decision);
        Dictionary<string, string> metadata = new(pending.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        await approvals.TryRecordDecisionAsync(pending,
            new(pending.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
        await f.ReopenAsync();
        AgentExecutionContinuationRequest next = f.Continue(await f.CurrentAsync(), "late-decision") with
        {
            Intent = ExecutionContinuationIntent.ApprovalContinuation, RunRequest = null,
            ApprovalRequest = new(Scope.SessionId, "thread", pending.ApprovalId, decision)
        };
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.ContinueAgentExecutionAsync(next)).Disposition);
        Assert.Null(await ((IApprovalStore)f.Runtime).GetContinuationAsync(pending.ApprovalId));
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync("thread", 100), x => x.Role == MessageRole.Tool);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(JsonSerializer.Serialize(before.AcceptedExitReceipt), JsonSerializer.Serialize((await f.CurrentAsync()).AcceptedExitReceipt));
    }

    [Theory]
    [InlineData(ExecutionWorkOutcome.InFlight)]
    [InlineData(ExecutionWorkOutcome.Unknown)]
    public async Task UnsettledWorkerRegistration_IsNotConfusedWithUnknownToolEffect(ExecutionWorkOutcome outcome)
    {
        await using Fixture f = await Fixture.CreateAsync("memory");
        await f.RunToExitAsync();
        AgentExecutionSnapshot current = await f.CurrentAsync();
        ExecutionAdmissionClaim claim = current.Admission!;
        AgentExecutionSnapshot uncertain = current with { Admission = claim with
        { Boundary = claim.Boundary! with { WorkItems = claim.Boundary!.WorkItems.Select(w => w with { Outcome = outcome }).ToArray() } } };
        AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(uncertain, f.Request(current),
            await f.Jobs.QueryAsync(new(Scope.SessionId, "thread", Scope.AgentId)));
        Assert.Equal(AgentExecutionAbandonDisposition.NeedStop, result.Disposition);
        Assert.Null((await f.CurrentAsync()).Abandon);
    }

    [Fact]
    public async Task UnattributedToolAuthorityOnSameThread_RemainsFailClosed()
    {
        await using Fixture f = await Fixture.CreateAsync("memory");
        await f.RunToExitAsync();
        AgentExecutionSnapshot current = await f.CurrentAsync();
        await f.Tools.TryPrepareAsync(new("foreign-effect", ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId,
            "foreign-run", 1, 0, "test.tool", "foreign-call", "{}", DateTimeOffset.UtcNow));
        AgentExecutionAbandonResult result = await f.Kernel.AbandonAgentExecutionAsync(f.Request(current));
        Assert.Equal(AgentExecutionAbandonDisposition.Unknown, result.Disposition);
        Assert.Contains("abandon.tool_scope_unproven", result.Issues);
        Assert.Null((await f.CurrentAsync()).Abandon);
        Assert.Equal(current.Record.Version, (await f.CurrentAsync()).Record.Version);
        Assert.Equal(ToolEffectKnowledge.KnownNotExecuted, (await f.Tools.GetToolExecutionStateAsync("foreign-effect"))!.EffectKnowledge);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task ActiveWorkerCannotBeAbandoned_AndCallerCannotCertifyItStopped(string backend)
    {
        await using Fixture f = await Fixture.CreateAsync(backend);
        f.Model.Hold = true;
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        try
        {
            AgentExecutionSnapshot before = await f.CurrentAsync();
            AgentExecutionAbandonResult blocked = await f.Kernel.AbandonAgentExecutionAsync(f.Request(before));
            Assert.Contains(blocked.Disposition, new[] { AgentExecutionAbandonDisposition.NeedStop, AgentExecutionAbandonDisposition.Unknown, AgentExecutionAbandonDisposition.Conflict });
            Assert.Null((await f.CurrentAsync()).Abandon);
            Assert.Equal(before.Record.Version, (await f.CurrentAsync()).Record.Version);
            Assert.Equal(AgentRunJobStatus.Running, (await f.Jobs.GetAsync(start.Job!.JobId))!.Status);
        }
        finally { f.Model.Release.TrySetResult(); }
        await f.WaitForExitAsync(start.Job!.JobId);
    }

    [Theory]
    [InlineData("Queued")]
    [InlineData("Running")]
    [InlineData("ExpiredLease")]
    [InlineData("BareFailed")]
    [InlineData("Missing")]
    public async Task JobFlagsAndLeaseExpiryAloneNeverProveQuiescence(string state)
    {
        await using Fixture f = await Fixture.CreateAsync("memory");
        await f.RunToExitAsync();
        AgentExecutionSnapshot current = await f.CurrentAsync();
        AgentRunJobDescriptor job = (await f.Jobs.GetAsync(f.JobId!))!;
        AgentRunJobDescriptor changed = state switch
        {
            "Queued" => job with { Status = AgentRunJobStatus.Queued },
            "Running" => job with { Status = AgentRunJobStatus.Running },
            "ExpiredLease" => job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddHours(-1) },
            "BareFailed" => job with { Status = AgentRunJobStatus.Failed, CompletedAtUtc = null },
            _ => job
        };
        AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(current, f.Request(current), state == "Missing" ? [] : [changed]);
        Assert.Contains(result.Disposition, new[] { AgentExecutionAbandonDisposition.NeedStop, AgentExecutionAbandonDisposition.Unknown });
        Assert.Null((await f.CurrentAsync()).Abandon);
    }

    [Theory]
    [InlineData("file", "unreadable")]
    [InlineData("sqlite", "unreadable")]
    [InlineData("file", "queued")]
    [InlineData("sqlite", "queued")]
    [InlineData("file", "expired-lease")]
    [InlineData("sqlite", "expired-lease")]
    public async Task DurableJobAuthorityUnavailableOrUnsafe_AbandonFailsClosed(string backend, string fault)
    {
        await using Fixture f = await Fixture.CreateAsync(backend);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentRunJobDescriptor original = (await f.Jobs.GetAsync(f.JobId!))!;
        string replacement = fault switch
        {
            "unreadable" => "not-json",
            "queued" => JsonSerializer.Serialize(original with { Status = AgentRunJobStatus.Queued }),
            _ => JsonSerializer.Serialize(original with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddDays(-1) })
        };
        // Deliberately corrupt only a disposable fixture, after its real managed worker exits.
        if (backend == "file")
        {
            string jobFile = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-jobs"), "*.json"));
            await File.WriteAllTextAsync(jobFile, replacement);
        }
        else
        {
            await using Microsoft.Data.Sqlite.SqliteConnection connection = new($"Data Source={Path.Combine(f.Root, "store.db")}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE run_jobs SET json=$json WHERE job_id=$id";
            command.Parameters.AddWithValue("$json", replacement);
            command.Parameters.AddWithValue("$id", original.JobId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        AgentExecutionAbandonResult result = await f.Kernel.AbandonAgentExecutionAsync(f.Request(before));
        Assert.Contains(result.Disposition, new[] { AgentExecutionAbandonDisposition.Unknown, AgentExecutionAbandonDisposition.NeedStop });
        Assert.Null((await f.CurrentAsync()).Abandon);
        Assert.Equal(before.Record.Version, (await f.CurrentAsync()).Record.Version);
    }

    [Fact]
    public async Task FileSystem_RealTwoProcessAbandonRace_HasOneDurableWinner()
    {
        await using Fixture f = await Fixture.CreateAsync("file");
        await f.RunToExitAsync();
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        using Process a = Spawn("a");
        using Process b = Spawn("b");
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(a.ExitCode == 0, await a.StandardError.ReadToEndAsync());
            Assert.True(b.ExitCode == 0, await b.StandardError.ReadToEndAsync());
            string[] results = [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(results, x => x == "Abandoned");
            Assert.Single(results, x => x == "Conflict");
            await f.ReopenAsync();
            Assert.Equal(AgentExecutionLifecycleState.Abandoned, (await f.CurrentAsync()).Record.LifecycleState);
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }
        Process Spawn(string id)
        {
            ProcessStartInfo info = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { helper, f.Root, id, "abandon" }) info.ArgumentList.Add(arg);
            return Process.Start(info)!;
        }
    }

    private sealed class Fixture(string backend) : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "abandon-" + Guid.NewGuid().ToString("N"));
        public IAgentRuntimeStore Runtime { get; private set; } = null!;
        public IAgentRunJobStore Jobs => (IAgentRunJobStore)Runtime;
        public IToolExecutionStateStore Tools => (IToolExecutionStateStore)Runtime;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Agent", "Test");
        public Model Model { get; } = new();
        public Tool Tool { get; } = new();
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public string? JobId { get; private set; }
        public static async Task<Fixture> CreateAsync(string backend, bool approval = false)
        {
            Fixture f = new(backend);
            Directory.CreateDirectory(f.Root);
            f.Model.Approval = approval;
            await f.OpenAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, "thread");
            await f.Kernel.CreateAgentExecutionAsync(new(Scope, "execution", "goal", "thread"));
            f.Start = new(Scope, "execution", "start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial"), "thread"));
            return f;
        }
        private async Task OpenAsync()
        {
            Runtime = backend switch
            { "memory" => Runtime ?? new InMemoryAgentRuntimeStore(), "sqlite" => new SqliteAgentStore(Path.Combine(Root, "store.db")), _ => new FileSystemAgentStore(Root) };
            Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(Runtime).WithModelClient(Model).WithToolExecutor(Tool)
                .WithToolCatalog(new StaticToolCatalog([new ToolDefinition("test.tool", "Tool", "Test", ToolRiskLevel.High)])).BuildAsync();
        }
        public async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
        public async Task<AgentExecutionSnapshot> CurrentAsync() => (await Kernel.GetAgentExecutionAsync(Scope, "execution"))!;
        public AgentExecutionAbandonRequest Request(AgentExecutionSnapshot s) => new(Scope, "execution", "abandon", s.Record.Version, "host.stop", "Explicit host intent");
        public AgentExecutionContinuationRequest Continue(AgentExecutionSnapshot s, string id) => new(Scope, "execution", id,
            s.Record.Version, s.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), "thread"));
        public async Task RunToExitAsync(bool unknown = false)
        {
            Model.Hold = unknown;
            AgentExecutionStartResult result = await Kernel.StartAgentExecutionAsync(Start);
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
            JobId = result.Job!.JobId;
            if (unknown)
            {
                await Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                AgentExecutionSnapshot active = await CurrentAsync();
                await Tools.TryPrepareAsync(new("unknown-effect", ToolExecutionSourceKind.Direct, Scope.SessionId, "thread", Scope.AgentId,
                    active.Admission!.RunId, 1, 0, "test.tool", "unknown-call", "{}", DateTimeOffset.UtcNow));
                await Tools.TryStartAsync(new("unknown-effect", "claim", DateTimeOffset.UtcNow));
                Model.Release.TrySetResult();
            }
            await WaitForExitAsync(JobId);
        }
        public async Task WaitForExitAsync(string id)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                AgentRunJobDescriptor job = (await Jobs.GetAsync(id))!;
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval) return;
                await Task.Delay(10, timeout.Token);
            }
        }
        public async ValueTask DisposeAsync()
        {
            Model.Release.TrySetResult();
            await Kernel.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Root, true);
        }
    }
    private sealed class Model : IModelClient
    {
        public int Calls;
        public bool Hold;
        public bool Approval;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            if (Hold) await Release.Task.WaitAsync(cancellationToken);
            if (Approval && call == 1)
            {
                ToolCall tool = new("call", "test.tool", "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [tool]), [tool]);
            }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []);
        }
    }
    private sealed class Tool : IToolExecutor
    {
        public int Calls;
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Calls); return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "done")); }
    }
}
