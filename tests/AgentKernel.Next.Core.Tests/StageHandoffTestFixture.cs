using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Isolated real execution/job/store authorities with synthetic model and tool I/O.</summary>
internal sealed class StageHandoffTestFixture : IAsyncDisposable
{
    internal static readonly AgentExecutionScope Scope = new("stage-session", "stage-agent");
    internal const string ExecutionId = "stage-execution", ThreadId = "stage-thread";
    internal const string ControlToolId = "kernel.submit_stage_report", ReadToolId = "test.observe", HighToolId = "test.change";
    internal const string ReportText = "已核对三条记录：数值为 12、18、30。当前只读阶段完成，尚未修改目标。";
    internal const string ConfirmationPrompt = "请核对这份报告，并明确是否进入下一已约定阶段。";
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "stage-handoff-" + Guid.NewGuid().ToString("N"));
    internal IAgentRuntimeStore Store { get; private set; } = null!;
    internal AgentKernel Kernel { get; private set; } = null!;
    internal AgentProfile Agent { get; private set; } = null!;
    internal AgentExecutionStartRequest Start { get; private set; } = null!;
    internal RecordingModel Model { get; } = new();
    internal CountingTool Tool { get; } = new();
    internal VerificationFeedbackFixture.StoredHost Host { get; } = new();
    internal GoalContinuityControl Control { get; set; } = GoalContinuityControl.Continue;
    internal string? LastJobId { get; private set; }
    private string _backend = "filesystem";
    private ExecutionBudgetRuntimeBinding _binding = null!;
    private Func<IAgentRuntimeStore, IAgentRuntimeStore>? _wrapStore;
    private IAgentRuntimeStore? _physicalStore;

    internal static async Task<StageHandoffTestFixture> CreateAsync(string backend = "filesystem",
        string[]? script = null, int runLimit = 8, int total = 25, bool enrolled = true,
        ModelResponseFormat? responseFormat = null,
        Func<IAgentRuntimeStore, IAgentRuntimeStore>? wrapStore = null)
    {
        StageHandoffTestFixture f = new() { _backend = backend, _wrapStore = wrapStore };
        f.Agent = AgentProfile.CreateBasic(Scope.AgentId, "Stage handoff test", "Report before requesting the next stage.",
            new(MaxToolIterations: runLimit));
        f.Model.Script = script ?? ["report"];
        f._binding = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
            ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
        Directory.CreateDirectory(f.Root);
        await f.OpenAsync();
        SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
        await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "original-goal", ThreadId))).Outcome);
        f.Start = new(Scope, ExecutionId, "start", 1, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User,
                "Read and submit the actual report, then wait for my explicit permission before proceeding."), ThreadId,
                Options: new AgentRunOptions(ResponseFormat: responseFormat)
                {
                    GoalContinuity = new(2),
                    StageHandoff = enrolled ? ExecutionStageHandoffPolicy.ReportAndWaitV1 : null,
                    ExecutionIterationBudget = new(total, "host-authorization", "authorization-v1")
                    {
                        VerificationFeedbackPolicy = new("verification-consent", "consent-v1", "criteria-authority", "criteria",
                            "criteria-v1", "criteria-content", "stored-verifier", "verifier-v1", "stored-grant", "grant-v1")
                        { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
                    }
                }));
        f.Host.Original = f.Start.RunRequest.UserMessage;
        return f;
    }

    private async Task OpenAsync()
    {
        _physicalStore = _backend switch
        {
            "memory" => _physicalStore ?? new InMemoryAgentRuntimeStore(),
            "sqlite" => new SqliteAgentStore(Path.Combine(Root, "authority.db")),
            _ => new FileSystemAgentStore(Root)
        };
        Store = _wrapStore?.Invoke(_physicalStore) ?? _physicalStore;
        var readiness = new ExecutionBudgetStorageReadiness(((IAgentExecutionIterationBudgetStore)Store)
            .BudgetStoreDescriptor.StorageIdentity, "stage-test", "isolated-store", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
        Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model).WithToolExecutor(Tool)
            .WithToolCatalog(new StaticToolCatalog([new(ReadToolId, "Observe", "Synthetic observation", ToolRiskLevel.Low,
                SideEffectKind: ToolSideEffectKind.None), new(HighToolId, "Change", "Synthetic gated operation", ToolRiskLevel.High)]))
            .WithGoalContinuityContextProvider(new ControlledContext(this)).WithExecutionContinuationAuthorizationProvider(Host)
            .WithExecutionBudgetRuntimeBinding(_binding).WithExecutionBudgetStorageReadiness(readiness)
            .WithExecutionOutcomeVerificationProvider(Host).WithExecutionVerifiedOutcomeHost(Host).BuildAsync();
    }

    internal async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
    internal async Task<AgentExecutionSnapshot> CurrentAsync() =>
        Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
    internal Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() => Store.QueryAsync(new AgentRunJobQuery(Scope.SessionId, ThreadId, Scope.AgentId));
    internal Task<IReadOnlyList<ToolExecutionState>> EffectsAsync() =>
        ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
    internal Task<IReadOnlyList<MultimodalMessage>> HistoryAsync() => Kernel.ConversationStore.GetMessagesAsync(ThreadId, 256);

    internal async Task<AgentRunResult> StartAsync()
    {
        AgentExecutionStartResult started = await Kernel.StartAgentExecutionAsync(Start);
        AssertSubmitted(started.Disposition, started.Issues);
        LastJobId = started.Job!.JobId;
        return await WaitForResultAsync(LastJobId);
    }

    internal async Task<AgentRunResult> WaitForResultAsync(string jobId)
    {
        AgentRunJobDescriptor job = await WaitForTerminalJobAsync(jobId);
        Assert.Null(job.Error);
        return Assert.IsType<AgentRunResult>(await Kernel.GetJobResultAsync(jobId));
    }

    internal async Task<AgentRunJobDescriptor> WaitForTerminalJobAsync(string jobId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval or
                    AgentRunJobStatus.WaitingForExternalInput or AgentRunJobStatus.Cancelled)
            {
                return job;
            }
            await Task.Delay(10, timeout.Token);
        }
    }

    internal AgentExecutionContinuationRequest Resume(AgentExecutionSnapshot snapshot, string requestId = "explicit-next-stage") =>
        new(Scope, ExecutionId, requestId, snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.NormalResume, Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "I confirm the exact reported stage and permit the next agreed stage."), ThreadId));

    internal async Task<AgentExecutionContinuationResult> DecideApprovalAsync(ApprovalDecisionKind decision, string requestId)
    {
        AgentExecutionSnapshot current = await CurrentAsync();
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(
            await Kernel.ApprovalStore.GetAsync(current.AcceptedExitReceipt!.ControlReference!.Id));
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
        AgentExecutionContinuationResult result = await Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId,
            requestId, current.Record.Version, current.AcceptedExitReceipt.ExitReceiptId,
            ExecutionContinuationIntent.ApprovalContinuation, Agent,
            ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, decision)));
        AssertSubmitted(result.Disposition, result.Issues);
        return result;
    }

    internal static void AssertSubmitted(AgentExecutionContinuationDisposition disposition, IReadOnlyList<string> issues) =>
        Assert.True(disposition == AgentExecutionContinuationDisposition.JobSubmitted, disposition + ": " + string.Join(",", issues));

    public async ValueTask DisposeAsync()
    {
        Model.Release.TrySetResult();
        await Kernel.DisposeAsync();
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
    }

    internal sealed class RecordingModel : IModelClient, IModelClientCapabilityProvider
    {
        private int _calls;
        internal string[] Script { get; set; } = [];
        internal string? ReportArguments { get; set; }
        internal string AssistantText { get; set; } = string.Empty;
        internal Func<ModelCompletionResponse, ModelCompletionResponse>? TransformResponse { get; set; }
        internal int Calls => Volatile.Read(ref _calls);
        internal int? HoldAtIndex { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ModelClientCapabilities Capabilities { get; } = new("stage-handoff-synthetic", "text-model-v1",
            SupportsToolCalling: true, SupportsStructuredOutput: true, ToolCallFormat: ModelToolCallFormat.ProviderNative,
            StructuredOutputFormat: ModelStructuredOutputFormat.ProviderNative);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int index = Interlocked.Increment(ref _calls) - 1;
            Requests.Enqueue(request);
            if (HoldAtIndex == index) { Entered.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); }
            Assert.NotEqual("goal_continuity_assessment_v1", request.ResponseFormat?.Name);
            Assert.InRange(index, 0, Script.Length - 1);
            string step = Script[index];
            if (step is "done" or "invalid") return Transform(new(MultimodalMessageFactory.Text(MessageRole.Assistant, "Candidate response."), []));
            ToolCall[] calls = step switch
            {
                "observe" => [new("read-" + index, ReadToolId, "{}")],
                "risky" => [new("change-" + index, HighToolId, "{}")],
                "mixed" => [ReportCall(index), new("read-" + index, ReadToolId, "{}")],
                _ => [ReportCall(index)]
            };
            return Transform(new(MultimodalMessageFactory.Text(MessageRole.Assistant, AssistantText, toolCalls: calls), calls));
        }
        private ModelCompletionResponse Transform(ModelCompletionResponse response) => TransformResponse?.Invoke(response) ?? response;
        private ToolCall ReportCall(int index) => new("report-" + index, ControlToolId,
            ReportArguments ?? JsonSerializer.Serialize(new { reportText = ReportText, confirmationPrompt = ConfirmationPrompt }));
    }

    internal sealed class CountingTool : IToolExecutor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool Unknown { get; set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            int ordinal = Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !Unknown, "Synthetic observation " + ordinal,
                Error: Unknown ? "Effect not confirmed." : null));
        }
    }

    private sealed class ControlledContext(StageHandoffTestFixture fixture) : IGoalContinuityContextProvider
    {
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request,
            CancellationToken cancellationToken = default)
        {
            GoalContinuityContext? context = await fixture.Host.GetContextAsync(request, cancellationToken);
            return context is null ? null : context with { Control = fixture.Control };
        }
    }
}
