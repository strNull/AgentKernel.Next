using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionPolicyRunMetadataTests
{
    private static readonly AgentExecutionScope Scope = new("policy-session", "policy-agent");
    private const string ThreadId = "policy-thread";
    private const string ExecutionId = "policy-execution";
    private static readonly ToolDefinition LowTool = new("test.observe", "Observe", "Fake observation", ToolRiskLevel.Low);
    private static readonly ToolDefinition HighTool = new("test.change", "Change", "Fake change", ToolRiskLevel.High);

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task StartAndNormalResume_PolicySeesCanonicalIdentity_AndRetriesDoNotReplay(string backend)
    {
        await using Fixture f = new(backend, [LowTool.ToolId, null, LowTool.ToolId, null]);
        await using AgentKernel kernel = await f.OpenAsync();
        await f.CreateExecutionAsync(kernel);
        AgentExecutionStartRequest startRequest = f.StartRequest;
        string originalRequest = JsonSerializer.Serialize(startRequest);
        AgentExecutionStartResult start = await kernel.StartAgentExecutionAsync(startRequest);
        AssertSubmitted(start.Disposition, start.Issues);
        await WaitForJobAsync(kernel, start.Job!.JobId, AgentRunJobStatus.Completed);
        AgentExecutionSnapshot first = await CurrentAsync(kernel);
        string firstRun = first.AcceptedExitReceipt!.RunId;
        AssertCanonicalPolicy(f.Policy.TakeRequests(), firstRun);
        Assert.Equal(1, f.Tool.Calls);
        string startPayload = JsonSerializer.Serialize(first.StartPayload);

        AgentExecutionContinuationRequest nextRequest = new(Scope, ExecutionId, "normal-next", first.Record.Version,
            first.AcceptedExitReceipt.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            RunRequest: RunRequest("next"));
        string originalNext = JsonSerializer.Serialize(nextRequest);
        AgentExecutionContinuationResult next = await kernel.ContinueAgentExecutionAsync(nextRequest);
        AssertSubmitted(next.Disposition, next.Issues);
        await WaitForJobAsync(kernel, next.Job!.JobId, AgentRunJobStatus.Completed);
        AgentExecutionSnapshot second = await CurrentAsync(kernel);
        string secondRun = second.AcceptedExitReceipt!.RunId;
        Assert.NotEqual(firstRun, secondRun);
        AssertCanonicalPolicy(f.Policy.TakeRequests(), secondRun);
        Assert.Equal(2, f.Tool.Calls);
        Assert.Equal(4, f.Model.Calls);

        string authorityBeforeRetry = JsonSerializer.Serialize(second);
        Assert.Equal(start.Job.JobId, (await kernel.StartAgentExecutionAsync(startRequest)).Job!.JobId);
        Assert.Equal(next.Job.JobId, (await kernel.ContinueAgentExecutionAsync(nextRequest)).Job!.JobId);
        Assert.Equal(authorityBeforeRetry, JsonSerializer.Serialize(await CurrentAsync(kernel)));
        Assert.Equal(2, (await kernel.AgentExecutionJobStore!.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId))).Count);
        Assert.Equal(2, f.Tool.Calls);
        Assert.Equal(4, f.Model.Calls);
        Assert.Empty(f.Policy.TakeRequests());
        Assert.Equal(originalRequest, JsonSerializer.Serialize(startRequest));
        Assert.Equal(originalNext, JsonSerializer.Serialize(nextRequest));
        Assert.Equal(startPayload, JsonSerializer.Serialize(second.StartPayload));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ApprovalContinuation_AfterReopen_PolicyRetainsOriginalRun_AndRechecksApprovedCall(string backend)
    {
        await using Fixture f = new(backend, [HighTool.ToolId, LowTool.ToolId, null]);
        AgentExecutionStartRequest startRequest = f.StartRequest;
        string originalStart = JsonSerializer.Serialize(startRequest);
        AgentExecutionContinuationRequest continuation;
        string originalRun;
        string startJob;
        string startPayload;
        await using (AgentKernel first = await f.OpenAsync())
        {
            await f.CreateExecutionAsync(first);
            AgentExecutionStartResult start = await first.StartAgentExecutionAsync(startRequest);
            AssertSubmitted(start.Disposition, start.Issues);
            startJob = start.Job!.JobId;
            await WaitForJobAsync(first, startJob, AgentRunJobStatus.WaitingForApproval);
            AgentExecutionSnapshot waiting = await CurrentAsync(first);
            originalRun = waiting.AcceptedExitReceipt!.RunId;
            AssertCanonicalPolicy(f.Policy.TakeRequests(), originalRun);
            Assert.Equal(0, f.Tool.Calls);
            ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await first.GetJobResultAsync(startJob))!.PendingApproval);
            continuation = new(Scope, ExecutionId, "approval-next", waiting.Record.Version,
                waiting.AcceptedExitReceipt.ExitReceiptId, ExecutionContinuationIntent.ApprovalContinuation, f.Agent,
                ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, ApprovalDecisionKind.Approved));
            Assert.Equal(AgentExecutionContinuationDisposition.NeedApproval,
                (await first.ContinueAgentExecutionAsync(continuation)).Disposition);
            string code = ApprovalResolutionCodes.FromDecision(ApprovalDecisionKind.Approved);
            Dictionary<string, string> metadata = new(approval.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = ApprovalDecisionKind.Approved.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            await first.ApprovalStore.TryRecordDecisionAsync(approval,
                new(approval.ApprovalId, ApprovalDecisionKind.Approved, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
            startPayload = JsonSerializer.Serialize(waiting.StartPayload);
        }

        string originalContinuation = JsonSerializer.Serialize(continuation);
        string continuationJob;
        string durablePayload;
        string authorityAfterCompletion;
        await using (AgentKernel reopened = await f.OpenAsync())
        {
            AgentExecutionContinuationResult submitted = await reopened.ContinueAgentExecutionAsync(continuation);
            AssertSubmitted(submitted.Disposition, submitted.Issues);
            continuationJob = submitted.Job!.JobId;
            await WaitForJobAsync(reopened, continuationJob, AgentRunJobStatus.Completed);
            AgentExecutionSnapshot completed = await CurrentAsync(reopened);
            Assert.Equal(originalRun, completed.AcceptedExitReceipt!.RunId);
            Assert.Equal(ExecutionExitClassification.Returned, completed.AcceptedExitReceipt.Classification);
            IReadOnlyList<ToolPolicyEvaluationRequest> observed = f.Policy.TakeRequests();
            AssertCanonicalPolicy(observed, originalRun);
            // Original consent is scoped to one call. Recheck current policy at decision
            // and dispatch, then independently evaluate the newly emitted low-risk call.
            ToolCall[] calls = observed.Where(request => request.ToolCall is not null)
                .Select(request => request.ToolCall!).ToArray();
            Assert.Equal(new[] { HighTool.ToolId, HighTool.ToolId, LowTool.ToolId }, calls.Select(call => call.ToolId));
            Assert.Equal(calls[0].CallId, calls[1].CallId);
            Assert.NotEqual(calls[0].CallId, calls[2].CallId);
            Assert.Single(calls, call => call.ToolId == LowTool.ToolId);
            Assert.Equal(2, f.Tool.Calls);
            Assert.Equal(3, f.Model.Calls);
            Assert.Equal(startPayload, JsonSerializer.Serialize(completed.StartPayload));
            durablePayload = JsonSerializer.Serialize(completed.ContinuationPayloads);
            authorityAfterCompletion = JsonSerializer.Serialize(completed);
        }

        await using (AgentKernel retry = await f.OpenAsync())
        {
            Assert.Equal(startJob, (await retry.StartAgentExecutionAsync(startRequest)).Job!.JobId);
            Assert.Equal(continuationJob, (await retry.ContinueAgentExecutionAsync(continuation)).Job!.JobId);
            AgentExecutionSnapshot completed = await CurrentAsync(retry);
            Assert.Equal(authorityAfterCompletion, JsonSerializer.Serialize(completed));
            Assert.Equal(durablePayload, JsonSerializer.Serialize(completed.ContinuationPayloads));
            Assert.Equal(startPayload, JsonSerializer.Serialize(completed.StartPayload));
            Assert.Equal(2, (await retry.AgentExecutionJobStore!.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId))).Count);
            Assert.Equal(2, f.Tool.Calls);
            Assert.Equal(3, f.Model.Calls);
            Assert.Empty(f.Policy.TakeRequests());
        }
        Assert.Equal(originalStart, JsonSerializer.Serialize(startRequest));
        Assert.Equal(originalContinuation, JsonSerializer.Serialize(continuation));
    }

    private static AgentRunRequest RunRequest(string text) => new(Scope.SessionId,
        MultimodalMessageFactory.Text(MessageRole.User, text), ThreadId,
        Metadata: SpoofedIdentity("request"), Options: new(Metadata: SpoofedIdentity("options")));

    private static Dictionary<string, string> SpoofedIdentity(string source) => new()
    {
        [OrchestrationEventMetadataKeys.RunId] = source + "-forged-run",
        [OrchestrationEventMetadataKeys.SessionId] = source + "-forged-session",
        [OrchestrationEventMetadataKeys.ThreadId] = source + "-forged-thread",
        [OrchestrationEventMetadataKeys.AgentId] = source + "-forged-agent"
    };

    private static void AssertCanonicalPolicy(IReadOnlyList<ToolPolicyEvaluationRequest> requests, string runId)
    {
        Assert.Contains(requests, request => request.ToolCall is null);
        Assert.Contains(requests, request => request.ToolCall is not null);
        Assert.All(requests, request =>
        {
            Assert.NotNull(request.Metadata);
            Assert.Equal(runId, request.Metadata[OrchestrationEventMetadataKeys.RunId]);
            Assert.Equal(Scope.SessionId, request.Metadata[OrchestrationEventMetadataKeys.SessionId]);
            Assert.Equal(ThreadId, request.Metadata[OrchestrationEventMetadataKeys.ThreadId]);
            Assert.Equal(Scope.AgentId, request.Metadata[OrchestrationEventMetadataKeys.AgentId]);
            Assert.Equal(Scope.SessionId, request.Session!.SessionId);
            Assert.Equal(ThreadId, request.Thread!.ThreadId);
            Assert.Equal(Scope.AgentId, request.Agent.AgentId);
        });
    }

    private static void AssertSubmitted(AgentExecutionContinuationDisposition disposition, IReadOnlyList<string> issues) =>
        Assert.True(disposition == AgentExecutionContinuationDisposition.JobSubmitted, disposition + ": " + string.Join(",", issues));

    private static async Task<AgentExecutionSnapshot> CurrentAsync(AgentKernel kernel) =>
        Assert.IsType<AgentExecutionSnapshot>(await kernel.GetAgentExecutionAsync(Scope, ExecutionId));

    private static async Task WaitForJobAsync(AgentKernel kernel, string jobId, AgentRunJobStatus status)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await kernel.GetJobAsync(jobId, timeout.Token));
            if (job.Status == status) return;
            Assert.False(job.Status is AgentRunJobStatus.Failed or AgentRunJobStatus.Cancelled, job.Error);
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class Fixture(string backend, string?[] sequence) : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "policy-run-metadata-" + Guid.NewGuid().ToString("N"));
        private readonly InMemoryAgentRuntimeStore _memory = new();
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Policy test", "Test",
            new(ToolPolicyMetadata: SpoofedIdentity("tool-policy")), metadata: SpoofedIdentity("agent"));
        public RecordingPolicy Policy { get; } = new();
        public ScriptedModel Model { get; } = new(sequence);
        public CountingTool Tool { get; } = new();
        public AgentExecutionStartRequest StartRequest => new(Scope, ExecutionId, "first-start", 1, Agent, RunRequest("start"));

        public Task<AgentKernel> OpenAsync()
        {
            IAgentRuntimeStore store = backend switch
            {
                "sqlite" => new SqliteAgentStore(Path.Combine(_root, "kernel.db")),
                "file" => new FileSystemAgentStore(Path.Combine(_root, "files")),
                _ => _memory
            };
            return AgentKernelBuilder.Create().WithRuntimeStore(store).WithModelClient(Model).WithToolExecutor(Tool)
                .WithPolicyEvaluator(Policy).WithToolCatalog(new StaticToolCatalog([LowTool, HighTool])).BuildAsync();
        }

        public async Task CreateExecutionAsync(AgentKernel kernel)
        {
            SessionDescriptor session = await kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, Agent);
            await kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "goal-anchor", ThreadId))).Outcome);
        }

        public ValueTask DisposeAsync()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPolicy : IAgentPolicyEvaluator
    {
        private readonly DefaultAgentPolicyEvaluator _inner = new();
        private readonly ConcurrentQueue<ToolPolicyEvaluationRequest> _requests = new();
        public ToolPolicyDecision EvaluateToolUse(ToolPolicyEvaluationRequest request)
        {
            // Build/profile diagnostics are not runtime policy checks.
            if (request.Session is not null && request.Thread is not null)
            {
                if (request.Metadata is not null)
                {
                    Assert.NotSame(request.Agent.Metadata, request.Metadata);
                    Assert.NotSame(request.Agent.ExecutionPolicy.ToolPolicyMetadata, request.Metadata);
                }
                if (request.Metadata is IDictionary<string, string> writableView)
                {
                    Assert.True(writableView.IsReadOnly);
                    Assert.Throws<NotSupportedException>(() => writableView[OrchestrationEventMetadataKeys.RunId] = "policy-forged-run");
                }
                _requests.Enqueue(request with { Metadata = request.Metadata is null ? null : new Dictionary<string, string>(request.Metadata) });
            }
            return _inner.EvaluateToolUse(request);
        }
        public IReadOnlyList<ToolPolicyEvaluationRequest> TakeRequests()
        {
            List<ToolPolicyEvaluationRequest> result = [];
            while (_requests.TryDequeue(out ToolPolicyEvaluationRequest? request)) result.Add(request);
            return result;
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
                ToolCall call = new("call-" + index, toolId, "{}");
                return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]));
            }
            return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []));
        }
    }

    private sealed class CountingTool : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "fake result"));
        }
    }
}
