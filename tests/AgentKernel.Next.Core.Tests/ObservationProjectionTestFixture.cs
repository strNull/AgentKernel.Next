using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Real isolated managed execution, authority stores and synthetic model/tool I/O.</summary>
internal sealed class ObservationProjectionTestFixture : IAsyncDisposable
{
    internal static readonly AgentExecutionScope Scope = new("projection-session", "projection-agent");
    internal const string ExecutionId = "projection-execution", ThreadId = "projection-thread";
    internal const string ReadToolId = "test.observe", HighToolId = "test.change";
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "observation-projection-" + Guid.NewGuid().ToString("N"));
    internal IAgentRuntimeStore Store { get; private set; } = null!;
    internal AgentKernel Kernel { get; private set; } = null!;
    internal AgentProfile Agent { get; private set; } = null!;
    internal AgentExecutionStartRequest Start { get; private set; } = null!;
    internal RecordingModel Model { get; } = new();
    internal LargeObservationTool Tool { get; } = new();
    internal VerificationFeedbackFixture.StoredHost Host { get; } = new();
    internal string? LastJobId { get; private set; }
    private string _backend = "filesystem";
    private ExecutionBudgetRuntimeBinding _binding = null!;
    private Func<IAgentRuntimeStore, IAgentRuntimeStore>? _wrapStore;
    private IAgentRuntimeStore? _physicalStore;
    private bool _stageHandoff;

    internal static async Task<ObservationProjectionTestFixture> CreateAsync(string backend = "filesystem",
        string[]? script = null, int runLimit = 8, int total = 25, bool projected = true,
        bool stageHandoff = false, bool managedInput = false, int outputLength = 4000,
        Func<IAgentRuntimeStore, IAgentRuntimeStore>? wrapStore = null)
    {
        ObservationProjectionTestFixture f = new() { _backend = backend, _wrapStore = wrapStore, _stageHandoff = stageHandoff };
        f.Agent = AgentProfile.CreateBasic(Scope.AgentId, "Observation projection test", "Use original observations and respect the original controls.",
            new(MaxToolIterations: runLimit));
        f.Model.Script = script ?? ["batch44", "candidate"];
        f.Tool.OutputLength = outputLength;
        f.Model.ReadEffects = () => f.EffectsAsync();
        f._binding = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
            ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
        Directory.CreateDirectory(f.Root);
        await f.OpenAsync();
        SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
        await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "original-goal", ThreadId))).Outcome);
        ExecutionIterationBudgetPolicy budget = new(total, "host-authorization", "authorization-v1");
        if (stageHandoff)
            budget = budget with
            {
                VerificationFeedbackPolicy = new("verification-consent", "consent-v1", "criteria-authority", "criteria",
                    "criteria-v1", "criteria-content", "stored-verifier", "verifier-v1", "stored-grant", "grant-v1")
                { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
            };
        f.Start = new(Scope, ExecutionId, "start", 1, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User,
                "Inspect the records, report the actual findings and preserve the original permission boundaries."), ThreadId,
                Options: new AgentRunOptions
                {
                    GoalContinuity = new(2)
                    { ObservationProjection = projected ? GoalContinuityObservationProjectionPolicy.BoundedV1 : null },
                    StageHandoff = stageHandoff ? ExecutionStageHandoffPolicy.ReportAndWaitV1 : null,
                    ManagedExternalInput = managedInput ? ManagedExternalInputPolicy.TextV1 : null,
                    ExecutionIterationBudget = budget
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
            .BudgetStoreDescriptor.StorageIdentity, "projection-test", "isolated-store", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
        AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model).WithToolExecutor(Tool)
            .WithToolCatalog(new StaticToolCatalog([
                new(ReadToolId, "Observe", "Synthetic observation", ToolRiskLevel.Low, SideEffectKind: ToolSideEffectKind.None),
                new(HighToolId, "Change", "Synthetic gated operation", ToolRiskLevel.High)]))
            .WithGoalContinuityContextProvider(Host).WithExecutionContinuationAuthorizationProvider(Host)
            .WithExecutionBudgetRuntimeBinding(_binding).WithExecutionBudgetStorageReadiness(readiness);
        if (_stageHandoff) builder.WithExecutionOutcomeVerificationProvider(Host).WithExecutionVerifiedOutcomeHost(Host);
        Kernel = await builder.BuildAsync();
    }

    internal async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
    internal async Task<AgentExecutionSnapshot> CurrentAsync() =>
        Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
    internal Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() => Store.QueryAsync(new AgentRunJobQuery(Scope.SessionId, ThreadId, Scope.AgentId));
    internal Task<IReadOnlyList<ToolExecutionState>> EffectsAsync() =>
        ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId, Take: 1000));
    internal Task<IReadOnlyList<MultimodalMessage>> HistoryAsync() => Kernel.ConversationStore.GetMessagesAsync(ThreadId, 1000);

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
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval or
                    AgentRunJobStatus.WaitingForExternalInput or AgentRunJobStatus.Cancelled) return job;
            await Task.Delay(10, timeout.Token);
        }
    }

    internal AgentExecutionContinuationRequest Resume(AgentExecutionSnapshot snapshot, string requestId = "explicit-next-stage") =>
        new(Scope, ExecutionId, requestId, snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.NormalResume, Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Continue the next explicitly agreed reading stage."), ThreadId));

    internal async Task<AgentExecutionContinuationResult> DecideApprovalAsync(ApprovalDecisionKind decision, string requestId)
    {
        AgentExecutionSnapshot current = await CurrentAsync();
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(await Kernel.ApprovalStore.GetAsync(current.AcceptedExitReceipt!.ControlReference!.Id));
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

    internal async Task<AgentExecutionContinuationResult> ProvideInputAsync(string requestId = "input-response")
    {
        AgentExecutionSnapshot current = await CurrentAsync();
        ManagedExternalInputRecord input = Assert.Single(current.ManagedExternalInputs!.Requests, item => item.Response is null);
        AgentExecutionContinuationResult result = await Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId,
            requestId, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.ExternalInputContinuation, Agent)
        {
            ExternalInput = new(input.Request.RequestId, input.Request.Checkpoint.CheckpointId,
                input.CheckpointDigest, input.Request.SourceToolCallId, "This is the requested datum, not another permission.")
        });
        AssertSubmitted(result.Disposition, result.Issues);
        return result;
    }

    internal static void AssertSubmitted(AgentExecutionContinuationDisposition disposition, IReadOnlyList<string> issues) =>
        Assert.True(disposition == AgentExecutionContinuationDisposition.JobSubmitted, disposition + ": " + string.Join(",", issues));

    public async ValueTask DisposeAsync()
    {
        await Kernel.DisposeAsync();
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
    }

    internal sealed class RecordingModel : IModelClient, IModelClientCapabilityProvider
    {
        private int _calls, _step;
        internal string[] Script { get; set; } = [];
        internal string AssessmentRecommendation { get; set; } = "return";
        internal int Calls => Volatile.Read(ref _calls);
        internal Func<Task<IReadOnlyList<ToolExecutionState>>> ReadEffects { get; set; } = null!;
        internal Func<Task>? BeforeAssessment { get; set; }
        internal ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ModelClientCapabilities Capabilities { get; } = new("projection-synthetic", "text-model-v1",
            SupportsToolCalling: true, SupportsStructuredOutput: true, ToolCallFormat: ModelToolCallFormat.ProviderNative,
            StructuredOutputFormat: ModelStructuredOutputFormat.ProviderNative);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Requests.Enqueue(request);
            if (request.ResponseFormat?.Name == "goal_continuity_assessment_v1")
            {
                if (BeforeAssessment is not null) await BeforeAssessment();
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, JsonSerializer.Serialize(new
                {
                    recommendation = AssessmentRecommendation,
                    toolExecutionIds = (await ReadEffects()).Select(effect => effect.ExecutionId).ToArray(),
                    nextStep = AssessmentRecommendation == "continue" ? "Finish the originally authorized stage." : "",
                    reasonCode = "test.original_observations"
                })), []);
            }
            int index = Interlocked.Increment(ref _step) - 1;
            Assert.InRange(index, 0, Script.Length - 1);
            string step = Script[index];
            if (step == "candidate") return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "Candidate based on original observations."), []);
            ToolCall[] calls = step switch
            {
                "risky" => [new("change-" + index, HighToolId, "{}")],
                "input" => [new("input-" + index, "kernel.request_external_input", JsonSerializer.Serialize(new { prompt = "Provide the missing datum.", inputKind = "text" }))],
                "report" => [new("report-" + index, "kernel.submit_stage_report", JsonSerializer.Serialize(new
                    { reportText = "The original observations have been recorded. No next stage has been executed.", confirmationPrompt = "Confirm this exact report before the next agreed stage." }))],
                _ when step.StartsWith("batch", StringComparison.Ordinal) => Enumerable.Range(0, int.Parse(step[5..]))
                    .Select(item => new ToolCall($"read-{index}-{item}", ReadToolId, "{}")).ToArray(),
                _ => throw new InvalidOperationException("Unknown synthetic model step.")
            };
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls);
        }
    }

    internal sealed class LargeObservationTool : IToolExecutor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal int OutputLength { get; set; }
        internal int UnknownAt { get; set; } = -1;
        internal ConcurrentDictionary<string, ToolResult> Results { get; } = new(StringComparer.Ordinal);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            int ordinal = Interlocked.Increment(ref _calls);
            bool unknown = UnknownAt == ordinal;
            ToolResult result = new(call.CallId, call.ToolId, !unknown,
                "Observation " + ordinal + ": " + new string('界', OutputLength), Error: unknown ? "Unconfirmed original effect." : null);
            Assert.True(Results.TryAdd(call.CallId, result), "The original call must not replay.");
            return Task.FromResult(result);
        }
    }
}
