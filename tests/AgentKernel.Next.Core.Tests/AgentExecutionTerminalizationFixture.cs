using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Disposable original-authority fixture: every safe exit is produced by the real managed runtime.</summary>
internal sealed class TerminalizationFixture(string backend) : IAsyncDisposable
{
    internal static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");
    internal const string ThreadId = "thread";
    internal const string ExecutionId = "execution";
    internal const string HighToolId = "test.change";
    internal const string LowToolId = "test.observe";
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "terminalization-" + Guid.NewGuid().ToString("N"));
    public IAgentRuntimeStore Runtime { get; private set; } = null!;
    public IAgentRunJobStore Jobs => (IAgentRunJobStore)Runtime;
    public IToolExecutionStateStore Tools => (IToolExecutionStateStore)Runtime;
    public AgentKernel Kernel { get; private set; } = null!;
    public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Fake agent", "Isolated test");
    public ScriptedModel Model { get; } = new();
    public CountingTool Tool { get; } = new();
    public AgentExecutionStartRequest Start { get; private set; } = null!;
    public string? JobId { get; private set; }

    public static Task<TerminalizationFixture> CreateAsync(string backend = "file", params string[][] batches) =>
        CreateCoreAsync(backend, "goal", batches);

    public static Task<TerminalizationFixture> CreateForGoalAsync(string goalAnchorRef) =>
        CreateCoreAsync("file", goalAnchorRef, []);

    private static async Task<TerminalizationFixture> CreateCoreAsync(string backend, string goalAnchorRef, string[][] batches)
    {
        TerminalizationFixture fixture = new(backend);
        Directory.CreateDirectory(fixture.Root);
        fixture.Model.Batches = batches;
        await fixture.OpenAsync();
        SessionDescriptor session = await fixture.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, fixture.Agent);
        await fixture.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await fixture.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, goalAnchorRef, ThreadId))).Outcome);
        fixture.Start = new(Scope, ExecutionId, "start", 1, fixture.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "isolated input"), ThreadId));
        return fixture;
    }

    private async Task OpenAsync()
    {
        Runtime = backend switch
        {
            "memory" => Runtime ?? new InMemoryAgentRuntimeStore(),
            "sqlite" => new SqliteAgentStore(Path.Combine(Root, "store.db")),
            _ => new FileSystemAgentStore(Root)
        };
        Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(Runtime).WithModelClient(Model).WithToolExecutor(Tool)
            .WithToolCatalog(new StaticToolCatalog([
                new(HighToolId, "Change", "Fake high risk", ToolRiskLevel.High),
                new(LowToolId, "Observe", "Fake low risk", ToolRiskLevel.Low)])).BuildAsync();
    }

    public async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
    public async Task<AgentExecutionSnapshot> CurrentAsync() =>
        (await Kernel.GetAgentExecutionAsync(Scope, ExecutionId))!;

    public AgentExecutionTerminalizationRequest Request(AgentExecutionSnapshot snapshot,
        AgentExecutionTerminalOutcome outcome = AgentExecutionTerminalOutcome.Succeeded, string requestId = "terminalize") =>
        new(Scope, ExecutionId, requestId, snapshot.Record.Version, snapshot.AcceptedExitReceipt?.ExitReceiptId ?? "no-exit",
            new(outcome, snapshot.Record.GoalAnchorRef,
                new("fake-host", "verification", "revision-1", "sha256:" + new string('a', 64)), "host.verified"));

    public AgentExecutionContinuationRequest Continue(AgentExecutionSnapshot snapshot, string requestId) =>
        new(Scope, ExecutionId, requestId, snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.NormalResume, Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "isolated continuation"), ThreadId));

    public async Task RunToExitAsync()
    {
        AgentExecutionStartResult started = await Kernel.StartAgentExecutionAsync(Start);
        Assert.True(started.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            started.Disposition + ": " + string.Join(",", started.Issues));
        JobId = started.Job!.JobId;
        await WaitForExitAsync(JobId);
    }

    public async Task<ApprovalRequest> PendingApprovalAsync() =>
        Assert.IsType<ApprovalRequest>((await Kernel.GetJobResultAsync(JobId!))!.PendingApproval);

    public async Task RecordDecisionAsync(ApprovalRequest approval, ApprovalDecisionKind decision)
    {
        string code = ApprovalResolutionCodes.FromDecision(decision);
        Dictionary<string, string> metadata = new(approval.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        Assert.Equal(ApprovalDecisionCommitOutcome.Recorded,
            (await Kernel.ApprovalStore.TryRecordDecisionAsync(approval,
                new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata))).Outcome);
    }

    public async Task<AgentExecutionContinuationRequest> DecideAndContinueAsync(ApprovalDecisionKind decision, string requestId = "approval-continuation")
    {
        ApprovalRequest approval = await PendingApprovalAsync();
        await RecordDecisionAsync(approval, decision);
        AgentExecutionContinuationRequest request = Continue(await CurrentAsync(), requestId) with
        {
            Intent = ExecutionContinuationIntent.ApprovalContinuation,
            RunRequest = null,
            ApprovalRequest = new(Scope.SessionId, ThreadId, approval.ApprovalId, decision)
        };
        AgentExecutionContinuationResult next = await Kernel.ContinueAgentExecutionAsync(request);
        Assert.True(next.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            next.Disposition + ": " + string.Join(",", next.Issues));
        JobId = next.Job!.JobId;
        await WaitForExitAsync(JobId);
        return request;
    }

    public async Task WaitForExitAsync(string jobId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Jobs.GetAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval) return;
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
        foreach (ApprovalRequest approval in (await Kernel.ApprovalStore.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)))
            .OrderBy(a => a.ApprovalId, StringComparer.Ordinal))
            approvals.Add(new { Request = approval, Resolution = await Kernel.ApprovalStore.GetResolutionAsync(approval.ApprovalId),
                Continuation = await Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId) });
        List<WorkflowCheckpoint?> checkpoints = [];
        foreach (string id in current.ExitReceipts.Select(e => e.CheckpointBinding?.CheckpointId).OfType<string>().Distinct().Order(StringComparer.Ordinal))
            checkpoints.Add(await Kernel.ThreadStateStore.GetCheckpointAsync(id));
        return JsonSerializer.Serialize(new
        {
            History = await Kernel.ConversationStore.GetMessagesAsync(ThreadId, 100),
            Effects = (await Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)))
                .OrderBy(t => t.ExecutionId, StringComparer.Ordinal),
            Jobs = jobs.OrderBy(j => j.JobId, StringComparer.Ordinal), Payloads = payloads, Approvals = approvals,
            Checkpoints = checkpoints
        });
    }

    public async ValueTask DisposeAsync()
    {
        Model.Release.TrySetResult();
        await Kernel.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(Root, true);
    }

    internal sealed class ScriptedModel : IModelClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string[][] Batches { get; set; } = [];
        public bool Hold { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int index = Interlocked.Increment(ref _calls) - 1;
            Entered.TrySetResult();
            if (Hold) await Release.Task.WaitAsync(cancellationToken);
            ToolCall[] calls = (index < Batches.Length ? Batches[index] : [])
                .Select((toolId, ordinal) => new ToolCall($"call-{index}-{ordinal}", toolId, "{}")).ToArray();
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, calls.Length == 0 ? "done" : "", toolCalls: calls), calls);
        }
    }

    internal sealed class CountingTool : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool Unknown { get; set; }
        public List<string> ExecutedIds { get; } = [];
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            ExecutedIds.Add(call.ToolId);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !Unknown, "fake effect result"));
        }
    }
}
