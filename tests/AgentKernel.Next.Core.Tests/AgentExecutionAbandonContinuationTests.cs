using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionAbandonContinuationTests
{
    private static readonly AgentExecutionScope Scope = new("abandon-continuation-session", "abandon-continuation-agent");
    private const string ThreadId = "thread";
    private const string ExecutionId = "execution";
    private const string HighToolId = "test.change";
    private const string LowToolId = "test.observe";

    [Theory]
    [InlineData("memory", false)]
    [InlineData("sqlite", false)]
    [InlineData("file", false)]
    [InlineData("memory", true)]
    [InlineData("sqlite", true)]
    [InlineData("file", true)]
    public async Task MultipleNormalDeliveries_CanBeAbandoned_WithoutRewritingHistory(string backend, bool unknown)
    {
        await using Fixture f = await Fixture.CreateAsync(backend,
            unknown ? [null, null, LowToolId, null] : [null, null, null], unknown);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        for (int index = 0; index < 2; index++)
        {
            AgentExecutionContinuationRequest request = f.Continue(await f.CurrentAsync(), "normal-request-" + index);
            AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(request);
            AssertSubmitted(next.Disposition, next.Issues);
            Assert.NotEqual(request.ContinuationRequestId, next.Job!.JobId);
            await f.WaitForExitAsync(next.Job.JobId);
        }
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(3, before.ExitReceipts.Count);
        Assert.Equal(2, before.Continuations.Count);
        foreach (ExecutionContinuationRecord record in before.Continuations)
        {
            ExecutionContinuationPayload payload = Assert.Single(before.ContinuationPayloads, p => p.RequestId == record.RequestId);
            Assert.Equal(record.RequestId, payload.Payload.JobId);
            Assert.NotEqual(record.RequestId, record.Plan.RunId);
        }
        if (unknown)
        {
            Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, before.Record.LifecycleState);
            Assert.Equal(ExecutionExitClassification.UnsettledEffect, before.AcceptedExitReceipt!.Classification);
            ToolExecutionState effect = Assert.Single(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            Assert.Equal(ToolExecutionLifecycleState.Terminal, effect.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
        }
        await AssertAbandonPreservesHistoryAsync(f, unknown);
    }

    [Theory]
    [InlineData("memory", ApprovalDecisionKind.Approved, false)]
    [InlineData("sqlite", ApprovalDecisionKind.Approved, false)]
    [InlineData("file", ApprovalDecisionKind.Approved, false)]
    [InlineData("memory", ApprovalDecisionKind.Rejected, false)]
    [InlineData("sqlite", ApprovalDecisionKind.Rejected, false)]
    [InlineData("file", ApprovalDecisionKind.Rejected, false)]
    [InlineData("memory", ApprovalDecisionKind.Cancelled, false)]
    [InlineData("sqlite", ApprovalDecisionKind.Cancelled, false)]
    [InlineData("file", ApprovalDecisionKind.Cancelled, false)]
    [InlineData("memory", ApprovalDecisionKind.Approved, true)]
    [InlineData("sqlite", ApprovalDecisionKind.Approved, true)]
    [InlineData("file", ApprovalDecisionKind.Approved, true)]
    public async Task ApprovalDelivery_CanBeAbandoned_WithOriginalDecisionAndDeliveryHistory(
        string backend, ApprovalDecisionKind decision, bool laterNormalDelivery)
    {
        await using Fixture f = await Fixture.CreateAsync(backend, laterNormalDelivery ? [HighToolId, null, null] : [HighToolId, null]);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.WaitingForApproval, waiting.AcceptedExitReceipt!.Classification);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.Kernel.GetJobResultAsync(start.Job.JobId))!.PendingApproval);
        string code = ApprovalResolutionCodes.FromDecision(decision);
        Dictionary<string, string> metadata = new(approval.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        await f.Kernel.ApprovalStore.TryRecordDecisionAsync(approval,
            new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
        AgentExecutionContinuationRequest request = f.Continue(waiting, "approval-request-not-a-job") with
        {
            Intent = ExecutionContinuationIntent.ApprovalContinuation, RunRequest = null,
            ApprovalRequest = new(Scope.SessionId, ThreadId, approval.ApprovalId, decision)
        };
        await f.ReopenAsync();
        AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(next.Disposition, next.Issues);
        Assert.NotEqual(request.ContinuationRequestId, next.Job!.JobId);
        Assert.NotEqual(waiting.AcceptedExitReceipt.RunId, next.Job.JobId);
        await f.WaitForExitAsync(next.Job.JobId);
        AgentExecutionSnapshot completed = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.Returned, completed.AcceptedExitReceipt!.Classification);
        Assert.Equal(waiting.AcceptedExitReceipt.RunId, completed.AcceptedExitReceipt.RunId);
        Assert.Equal(request.ContinuationRequestId, Assert.Single(completed.ContinuationPayloads).Payload.JobId);
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tool.Calls);
        if (decision != ApprovalDecisionKind.Approved)
        {
            Assert.Empty(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
            Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(ThreadId, 100), message => message.Role == MessageRole.Tool);
        }
        else Assert.Equal(ApprovalContinuationState.Applied, (await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId))!.State);
        if (laterNormalDelivery)
        {
            AgentExecutionContinuationResult last = await f.Kernel.ContinueAgentExecutionAsync(f.Continue(completed, "after-approval-request"));
            AssertSubmitted(last.Disposition, last.Issues);
            await f.WaitForExitAsync(last.Job!.JobId);
            Assert.NotEqual(completed.AcceptedExitReceipt.RunId, (await f.CurrentAsync()).AcceptedExitReceipt!.RunId);
        }
        Assert.Equal(laterNormalDelivery ? 3 : 2, (await f.CurrentAsync()).ExitReceipts.Count);
        await AssertAbandonPreservesHistoryAsync(f, unknown: false);
    }

    [Theory]
    [InlineData("owner-scope")]
    [InlineData("owner-execution")]
    [InlineData("plan-admission")]
    [InlineData("plan-run")]
    [InlineData("plan-activation")]
    [InlineData("exit-generation")]
    [InlineData("exit-entry-version")]
    [InlineData("exit-execution")]
    [InlineData("exit-run")]
    [InlineData("exit-activation")]
    [InlineData("missing-payload")]
    [InlineData("payload-request-id")]
    [InlineData("payload-job-id")]
    [InlineData("payload-kind")]
    [InlineData("missing-exit")]
    [InlineData("missing-exit-job-reference")]
    [InlineData("job-kind")]
    [InlineData("job-session")]
    [InlineData("job-agent")]
    [InlineData("job-thread")]
    [InlineData("job-live-lease")]
    [InlineData("job-expired-lease")]
    [InlineData("job-next-attempt")]
    [InlineData("job-owner")]
    [InlineData("job-attempt")]
    [InlineData("job-completed-at")]
    [InlineData("duplicate-owner")]
    [InlineData("duplicate-exit")]
    [InlineData("duplicate-payload")]
    public async Task HistoricalContinuationProof_SingleMismatchFailsClosed_WithoutChangingStore(string mismatch)
    {
        await using Fixture f = await Fixture.CreateAsync("memory", [null, null, null]);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        for (int index = 0; index < 2; index++)
        {
            AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(
                f.Continue(await f.CurrentAsync(), "proof-request-" + index));
            AssertSubmitted(next.Disposition, next.Issues);
            await f.WaitForExitAsync(next.Job!.JobId);
        }
        AgentExecutionSnapshot before = await f.CurrentAsync();
        ExecutionContinuationRecord owner = before.Continuations[0];
        RunExitReceipt exit = Assert.Single(before.ExitReceipts, e => e.AdmissionId == owner.Plan.AdmissionId);
        Assert.NotEqual(before.AcceptedExitReceipt!.ExitReceiptId, exit.ExitReceiptId);
        ExecutionContinuationPayload payload = Assert.Single(before.ContinuationPayloads, p => p.RequestId == owner.RequestId);
        AgentRunJobDescriptor[] jobs = (await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId))).ToArray();
        AgentRunJobDescriptor job = Assert.Single(jobs, j => j.JobId == owner.Plan.RunId);
        string originalAuthorities = await f.AuthoritiesAsync();
        AgentExecutionSnapshot candidate = before;

        void ReplaceOwner(ExecutionContinuationRecord replacement) => candidate = before with
        { Continuations = before.Continuations.Select(c => c.RequestId == owner.RequestId ? replacement : c).ToArray() };
        void ReplaceExit(RunExitReceipt replacement) => candidate = before with
        { ExitReceipts = before.ExitReceipts.Select(e => e.ExitReceiptId == exit.ExitReceiptId ? replacement : e).ToArray() };
        void ReplacePayload(ExecutionContinuationPayload replacement) => candidate = before with
        { ContinuationPayloads = before.ContinuationPayloads.Select(p => p.RequestId == owner.RequestId ? replacement : p).ToArray() };
        void ReplaceJob(AgentRunJobDescriptor replacement) => jobs = jobs.Select(j => j.JobId == job.JobId ? replacement : j).ToArray();

        // Corrupt one historical link at a time in detached copies; never rewrite the trusted store.
        switch (mismatch)
        {
            case "owner-scope": ReplaceOwner(owner with { Scope = new("other-session", Scope.AgentId) }); break;
            case "owner-execution": ReplaceOwner(owner with { AgentExecutionId = "other-execution" }); break;
            case "plan-admission": ReplaceOwner(owner with { Plan = owner.Plan with { AdmissionId = "other-admission" } }); break;
            case "plan-run": ReplaceOwner(owner with { Plan = owner.Plan with { RunId = "other-run" } }); break;
            case "plan-activation": ReplaceOwner(owner with { Plan = owner.Plan with { ActivationId = "other-activation" } }); break;
            case "exit-generation": ReplaceExit(exit with { AdmissionGeneration = exit.AdmissionGeneration + 1 }); break;
            case "exit-entry-version": ReplaceExit(exit with { EntryVersion = exit.EntryVersion + 1 }); break;
            case "exit-execution": ReplaceExit(exit with { AgentExecutionId = "other-execution" }); break;
            case "exit-run": ReplaceExit(exit with { RunId = "other-run" }); break;
            case "exit-activation": ReplaceExit(exit with { ActivationId = "other-activation" }); break;
            case "missing-payload": candidate = before with { ContinuationPayloads = before.ContinuationPayloads.Where(p => p.RequestId != owner.RequestId).ToArray() }; break;
            case "payload-request-id": ReplacePayload(payload with { RequestId = "other-request" }); break;
            case "payload-job-id": ReplacePayload(payload with { Payload = payload.Payload with { JobId = job.JobId } }); break;
            case "payload-kind": ReplacePayload(payload with { Payload = payload.Payload with { Kind = AgentRunJobKind.ResumeApproval } }); break;
            case "missing-exit": candidate = before with { ExitReceipts = before.ExitReceipts.Where(e => e.ExitReceiptId != exit.ExitReceiptId).ToArray() }; break;
            case "missing-exit-job-reference": ReplaceExit(exit with { AuthoritySeal = exit.AuthoritySeal with
                { References = exit.AuthoritySeal.References with { JobIds = exit.AuthoritySeal.References.JobIds.Where(id => id != job.JobId).ToArray() } } }); break;
            case "job-kind": ReplaceJob(job with { Kind = AgentRunJobKind.ResumeApproval }); break;
            case "job-session": ReplaceJob(job with { SessionId = "other-session" }); break;
            case "job-agent": ReplaceJob(job with { AgentId = "other-agent" }); break;
            case "job-thread": ReplaceJob(job with { ThreadId = "other-thread" }); break;
            case "job-live-lease": ReplaceJob(job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(1) }); break;
            case "job-expired-lease": ReplaceJob(job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }); break;
            case "job-next-attempt": ReplaceJob(job with { NextAttemptAtUtc = DateTimeOffset.UtcNow.AddMinutes(1) }); break;
            case "job-owner": ReplaceJob(job with { OwnerId = null }); break;
            case "job-attempt": ReplaceJob(job with { Attempt = 0 }); break;
            case "job-completed-at": ReplaceJob(job with { CompletedAtUtc = null }); break;
            case "duplicate-owner": candidate = before with { Continuations = [.. before.Continuations, owner] }; break;
            case "duplicate-exit": candidate = before with { ExitReceipts = [.. before.ExitReceipts, exit] }; break;
            case "duplicate-payload": candidate = before with { ContinuationPayloads = [.. before.ContinuationPayloads, payload] }; break;
            default: throw new InvalidOperationException("Unrecognized mismatch");
        }
        AgentExecutionAbandonRequest request = new(Scope, ExecutionId, "abandon-proof-test", before.Record.Version, "host.stop");
        AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(candidate, request, jobs);
        Assert.True(result.Disposition is AgentExecutionAbandonDisposition.Unknown or AgentExecutionAbandonDisposition.NeedStop,
            mismatch + ": " + result.Disposition);
        Assert.Null(result.Snapshot!.Abandon);
        Assert.Equal(JsonSerializer.Serialize(candidate), JsonSerializer.Serialize(result.Snapshot));
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(originalAuthorities, await f.AuthoritiesAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    private static async Task AssertAbandonPreservesHistoryAsync(Fixture f, bool unknown)
    {
        AgentExecutionSnapshot before = await f.CurrentAsync();
        string authorities = await f.AuthoritiesAsync();
        int modelCalls = f.Model.Calls;
        int toolCalls = f.Tool.Calls;
        await f.ReopenAsync();
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AgentExecutionAbandonRequest request = new(Scope, ExecutionId, "explicit-abandon-request", before.Record.Version,
            "host.stop", "Explicit isolated test request");
        Assert.Equal(AgentExecutionAbandonDisposition.Conflict,
            (await f.Kernel.AbandonAgentExecutionAsync(request with { ExpectedExecutionVersion = before.Record.Version - 1 })).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AgentExecutionAbandonResult result = await f.Kernel.AbandonAgentExecutionAsync(request);
        Assert.True(result.Disposition == AgentExecutionAbandonDisposition.Abandoned,
            result.Disposition + ": " + string.Join(",", result.Issues));
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.Abandoned, after.Record.LifecycleState);
        Assert.Equal(before.Record.Version + 1, after.Record.Version);
        Assert.Equal(request, after.Abandon!.Request);
        Assert.Equal(after.Record.Version, after.Abandon.CommittedExecutionVersion);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after with { Record = before.Record, Abandon = before.Abandon }));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        if (unknown) Assert.NotEmpty(result.UnresolvedToolExecutionIds!);
        else Assert.Empty(result.UnresolvedToolExecutionIds!);

        await f.ReopenAsync();
        Assert.Equal(AgentExecutionAbandonDisposition.Idempotent, (await f.Kernel.AbandonAgentExecutionAsync(request)).Disposition);
        Assert.Equal(AgentExecutionAbandonDisposition.Abandoned,
            (await f.Kernel.DiagnoseAgentExecutionAbandonAsync(Scope, ExecutionId, request.RequestId)).Disposition);
        Assert.Equal(AgentExecutionAbandonDisposition.Conflict,
            (await f.Kernel.AbandonAgentExecutionAsync(request with { RequestId = "different-request" })).Disposition);
        Assert.Equal(AgentExecutionAbandonDisposition.Conflict,
            (await f.Kernel.AbandonAgentExecutionAsync(request with { ExpectedExecutionVersion = after.Record.Version })).Disposition);
        Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
    }

    private static void AssertSubmitted(AgentExecutionContinuationDisposition disposition, IReadOnlyList<string> issues) =>
        Assert.True(disposition == AgentExecutionContinuationDisposition.JobSubmitted, disposition + ": " + string.Join(",", issues));

    private sealed class Fixture(string backend, string?[] sequence, bool unknown) : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "abandon-continuation-" + Guid.NewGuid().ToString("N"));
        private IAgentRuntimeStore? _runtime;
        public AgentKernel Kernel { get; private set; } = null!;
        public IAgentRunJobStore Jobs => (IAgentRunJobStore)_runtime!;
        public IToolExecutionStateStore Tools => (IToolExecutionStateStore)_runtime!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Test agent", "Test");
        public ScriptedModel Model { get; } = new(sequence);
        public CountingTool Tool { get; } = new(unknown);
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public static async Task<Fixture> CreateAsync(string backend, string?[] sequence, bool unknown = false)
        {
            Fixture f = new(backend, sequence, unknown);
            Directory.CreateDirectory(f._root);
            await f.OpenAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "goal", ThreadId))).Outcome);
            f.Start = new(Scope, ExecutionId, "start-request", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial"), ThreadId));
            return f;
        }
        private async Task OpenAsync()
        {
            _runtime = backend switch
            {
                "memory" => _runtime ?? new InMemoryAgentRuntimeStore(),
                "sqlite" => new SqliteAgentStore(Path.Combine(_root, "store.db")),
                _ => new FileSystemAgentStore(Path.Combine(_root, "files"))
            };
            Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(_runtime).WithModelClient(Model).WithToolExecutor(Tool)
                .WithToolCatalog(new StaticToolCatalog([
                    new(HighToolId, "Change", "Fake high risk", ToolRiskLevel.High),
                    new(LowToolId, "Observe", "Fake low risk", ToolRiskLevel.Low)])).BuildAsync();
        }
        public async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
        public async Task<AgentExecutionSnapshot> CurrentAsync() => (await Kernel.GetAgentExecutionAsync(Scope, ExecutionId))!;
        public AgentExecutionContinuationRequest Continue(AgentExecutionSnapshot current, string requestId) => new(Scope, ExecutionId, requestId,
            current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), ThreadId));
        public async Task WaitForExitAsync(string jobId)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Jobs.GetAsync(jobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.WaitingForApproval) return;
                Assert.False(job.Status is AgentRunJobStatus.Failed or AgentRunJobStatus.Cancelled, job.Error);
                await Task.Delay(10, timeout.Token);
            }
        }
        public async Task<string> AuthoritiesAsync()
        {
            AgentExecutionSnapshot current = await CurrentAsync();
            IReadOnlyList<AgentRunJobDescriptor> jobs = await Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
            List<ExecutionContinuationPayload> payloads = [];
            foreach (AgentRunJobDescriptor job in jobs.OrderBy(j => j.JobId, StringComparer.Ordinal))
                payloads.Add(new(job.JobId, (await Jobs.GetPayloadAsync(job.JobId))!));
            List<object> approvals = [];
            foreach (string approvalId in current.References.ApprovalIds.Order(StringComparer.Ordinal))
                approvals.Add(new { Request = await Kernel.ApprovalStore.GetAsync(approvalId),
                    Resolution = await Kernel.ApprovalStore.GetResolutionAsync(approvalId),
                    Continuation = await Kernel.ApprovalStore.GetContinuationAsync(approvalId) });
            return JsonSerializer.Serialize(new
            {
                History = await Kernel.ConversationStore.GetMessagesAsync(ThreadId, 100),
                Effects = await Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)),
                Jobs = jobs.OrderBy(j => j.JobId, StringComparer.Ordinal).ToArray(), Payloads = payloads, Approvals = approvals
            });
        }
        public async ValueTask DisposeAsync()
        {
            await Kernel.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_root, true);
        }
    }

    private sealed class ScriptedModel(string?[] sequence) : IModelClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int index = Interlocked.Increment(ref _calls) - 1;
            Assert.InRange(index, 0, sequence.Length - 1);
            if (sequence[index] is { } toolId)
            {
                ToolCall tool = new("call-" + index, toolId, "{}");
                return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [tool]), [tool]));
            }
            return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []));
        }
    }
    private sealed class CountingTool(bool unknown) : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !unknown, "fake result"));
        }
    }
}
