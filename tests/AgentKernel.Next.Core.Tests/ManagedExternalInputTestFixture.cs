using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Real isolated FileSystem, runtime, admission and Job authorities. Only model/tool I/O is synthetic.</summary>
internal sealed class ManagedExternalInputTestFixture : IAsyncDisposable
{
    internal static readonly AgentExecutionScope Scope = new("managed-input-session", "managed-input-agent");
    internal const string ExecutionId = "execution", ThreadId = "thread";
    internal const string LowToolId = "records.inspect", HighToolId = "records.change";
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "managed-external-input-" + Guid.NewGuid().ToString("N"));
    internal FileSystemAgentStore Store { get; private set; } = null!;
    internal AgentKernel Kernel { get; private set; } = null!;
    internal IAgentRunJobStore Jobs => Store;
    internal IToolExecutionStateStore Effects => Store;
    internal AgentProfile Agent { get; private set; } = null!;
    internal RecordingModel Model { get; } = new();
    internal CountingTool Tool { get; } = new();
    internal InMemoryExternalInputStore OrdinaryInputs { get; private set; } = null!;
    internal AgentExecutionStartRequest Start { get; private set; } = null!;
    internal string? LastJobId { get; set; }
    internal SourceAdapter Sources { get; } = new();
    internal bool Budgeted { get; private set; }
    internal bool OrdinaryCompanion { get; private set; }
    internal ExecutionBudgetRuntimeBinding RuntimeBinding { get; private set; } = null!;
    internal ExecutionBudgetStorageReadiness Readiness { get; private set; } = null!;

    internal static async Task<ManagedExternalInputTestFixture> CreateAsync(
        string[]? script = null, bool enrolled = true, int? budget = null, int runLimit = 8, bool ordinaryCompanion = true)
    {
        ManagedExternalInputTestFixture f = new() { Budgeted = budget.HasValue, OrdinaryCompanion = ordinaryCompanion };
        f.Agent = AgentProfile.CreateBasic(Scope.AgentId, "Managed input test", "Preserve the original goal.",
            new(MaxToolIterations: runLimit));
        f.Model.Script = script ?? ["observe", "input", "done"];
        f.Model.ReadToolIds = async () => (await f.Effects.QueryToolExecutionStatesAsync(
            new(Scope.SessionId, ThreadId, Scope.AgentId))).Select(t => t.ExecutionId).ToArray();
        f.RuntimeBinding = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
            ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
        Directory.CreateDirectory(f.Root);
        await f.OpenAsync();
        SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
        await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "original-goal", ThreadId))).Outcome);
        f.Start = new(Scope, ExecutionId, "start", 1, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Read once, then request my missing value."),
                ThreadId, Options: new AgentRunOptions
                {
                    ManagedExternalInput = enrolled ? ManagedExternalInputPolicy.TextV1 : null,
                    GoalContinuity = budget.HasValue ? new(1) : null,
                    ExecutionIterationBudget = budget is { } total ? new(total, "host-authorization", "authorization-v1") : null
                }));
        f.Sources.Original = f.Start.RunRequest.UserMessage;
        return f;
    }

    internal async Task OpenAsync()
    {
        Store = new(Root);
        OrdinaryInputs = new();
        AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model)
            .WithToolExecutor(Tool)
            .WithToolCatalog(new StaticToolCatalog([
                new(LowToolId, "Inspect", "Synthetic observation", ToolRiskLevel.Low, SideEffectKind: ToolSideEffectKind.None),
                new(HighToolId, "Change", "Synthetic approval-gated operation", ToolRiskLevel.High)]));
        if (OrdinaryCompanion) builder.WithExternalInputStore(OrdinaryInputs);
        if (Budgeted)
        {
            Readiness = new(((IAgentExecutionIterationBudgetStore)Store).BudgetStoreDescriptor.StorageIdentity,
                "managed-input-test", "isolated-store", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
            builder.WithGoalContinuityContextProvider(Sources).WithExecutionContinuationAuthorizationProvider(Sources)
                .WithExecutionBudgetRuntimeBinding(RuntimeBinding).WithExecutionBudgetStorageReadiness(Readiness);
        }
        Kernel = await builder.BuildAsync();
    }

    internal async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
    internal async Task<AgentExecutionSnapshot> CurrentAsync() =>
        Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
    internal Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() =>
        Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
    internal Task<IReadOnlyList<MultimodalMessage>> HistoryAsync() =>
        Kernel.ConversationStore.GetMessagesAsync(ThreadId, 256);

    internal async Task<AgentExecutionSnapshot> RunToWaitAsync()
    {
        AgentExecutionStartResult start = await Kernel.StartAgentExecutionAsync(Start);
        AssertSubmitted(start.Disposition, start.Issues);
        LastJobId = start.Job!.JobId;
        AgentRunJobDescriptor job = await WaitForExitAsync(LastJobId);
        Assert.Equal(AgentRunJobStatus.WaitingForExternalInput, job.Status);
        AgentExecutionSnapshot current = await CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.WaitingForHumanInput, current.Record.LifecycleState);
        return current;
    }

    internal async Task<ManagedExternalInputRecord> PendingAsync()
    {
        AgentExecutionSnapshot current = await CurrentAsync();
        return Assert.Single(current.ManagedExternalInputs!.Requests, r => r.Response is null);
    }

    internal async Task<AgentExecutionContinuationRequest> RequestAsync(
        string requestId = "input-response", string text = "The missing value is 42.")
    {
        AgentExecutionSnapshot current = await CurrentAsync();
        ManagedExternalInputRecord pending = Assert.Single(current.ManagedExternalInputs!.Requests, r => r.Response is null);
        return new(Scope, ExecutionId, requestId, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.ExternalInputContinuation, Agent)
        {
            ExternalInput = new(pending.Request.RequestId, pending.Request.Checkpoint.CheckpointId,
                pending.CheckpointDigest, pending.Request.SourceToolCallId, text)
        };
    }

    internal async Task<AgentRunJobDescriptor> WaitForExitAsync(string jobId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Jobs.GetAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or
                    AgentRunJobStatus.WaitingForApproval or AgentRunJobStatus.WaitingForExternalInput or AgentRunJobStatus.Cancelled)
                return job;
            await Task.Delay(10, timeout.Token);
        }
    }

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
        LastJobId = result.Job!.JobId;
        return result;
    }

    internal static void AssertSubmitted(AgentExecutionContinuationDisposition disposition, IReadOnlyList<string> issues) =>
        Assert.True(disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            disposition + ": " + string.Join(",", issues));

    public async ValueTask DisposeAsync()
    {
        Model.Release.TrySetResult();
        await Kernel.DisposeAsync();
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
    }

    internal sealed class RecordingModel : IModelClient, IModelClientCapabilityProvider
    {
        private int _calls, _step;
        internal string[] Script { get; set; } = [];
        internal int Calls => Volatile.Read(ref _calls);
        internal int? HoldAtIndex { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<Task<string[]>> ReadToolIds { get; set; } = () => Task.FromResult(Array.Empty<string>());
        internal ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ModelClientCapabilities Capabilities { get; } = new("managed-input-synthetic", "text-model-v1",
            SupportsToolCalling: true, ToolCallFormat: ModelToolCallFormat.ProviderNative);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int callIndex = Interlocked.Increment(ref _calls) - 1;
            Requests.Enqueue(request);
            if (HoldAtIndex == callIndex)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            if (request.ResponseFormat?.Name == "goal_continuity_assessment_v1")
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, JsonSerializer.Serialize(new
                {
                    recommendation = "return", toolExecutionIds = await ReadToolIds(),
                    nextStep = "", reasonCode = "goal.observation_collected"
                })), []);
            int index = Interlocked.Increment(ref _step) - 1;
            Assert.InRange(index, 0, Script.Length - 1);
            string step = Script[index];
            if (step == "done") return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "Candidate result."), []);
            string toolId = step.StartsWith("input", StringComparison.Ordinal) ? "kernel.request_external_input" :
                step == "risky" ? HighToolId : LowToolId;
            string kind = step.Contains(':') ? step.Split(':')[1] : "text";
            string args = step.StartsWith("input", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new { prompt = "Supply the missing value.", inputKind = kind }) : "{}";
            ToolCall call = new("call-" + index, toolId, args);
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
        }
    }

    internal sealed class CountingTool : IToolExecutor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool Unknown { get; set; }
        internal ConcurrentQueue<string> ToolIds { get; } = new();
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            ToolIds.Enqueue(call.ToolId);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !Unknown, "Synthetic observed value.",
                Error: Unknown ? "Effect not confirmed." : null));
        }
    }

    internal sealed class SourceAdapter : IGoalContinuityContextProvider, IExecutionContinuationAuthorizationProvider
    {
        internal MultimodalMessage Original { get; set; } = null!;
        internal ConcurrentQueue<GoalContinuityContextRequest> Contexts { get; } = new();
        public Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default)
        {
            Contexts.Enqueue(request);
            Assert.Equal(JsonSerializer.Serialize(Original), JsonSerializer.Serialize(request.OriginalGoalMessage));
            Assert.Single(request.ControlSources);
            Assert.Equal("start", request.ControlSources[0].RequestId);
            return Task.FromResult<GoalContinuityContext?>(new(request.AgentExecutionId, request.GoalAnchorRef,
                Original.MessageId, Hash(Original), Original.MessageId, Hash(request.ControlSources),
                Original.GetPrimaryText(), [Original.GetPrimaryText()]));
        }
        public Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(
            ExecutionContinuationAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            GoalContinuityContextRequest source = request.GoalContext;
            Assert.Equal(JsonSerializer.Serialize(Original), JsonSerializer.Serialize(source.OriginalGoalMessage));
            Assert.Single(source.ControlSources);
            return Task.FromResult<ExecutionContinuationAuthorizationSnapshot?>(new(request.Scope,
                request.AgentExecutionId, request.StartRequestId, request.Policy.AuthorizationSourceRef,
                request.Policy.AuthorizationRevision, request.PolicyFingerprint,
                ExecutionContinuationAuthorizationDisposition.Allowed, Original.MessageId, Hash(Original),
                Original.MessageId, Hash(source.ControlSources), "permission-v1", "environment-v1", "configuration-v1", "runtime-v1"));
        }
        private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    }
}

