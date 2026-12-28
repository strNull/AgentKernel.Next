using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ApprovalContinuationDurableEndToEndTests
{
    [Theory]
    [InlineData("sqlite", ApprovalDecisionKind.Approved)]
    [InlineData("file", ApprovalDecisionKind.Approved)]
    [InlineData("sqlite", ApprovalDecisionKind.Rejected)]
    [InlineData("file", ApprovalDecisionKind.Rejected)]
    [InlineData("sqlite", ApprovalDecisionKind.Cancelled)]
    [InlineData("file", ApprovalDecisionKind.Cancelled)]
    public async Task DurableApproval_ReopenDispatchesOriginalPayload_AndRetriesPreserveAuthority(string backend, ApprovalDecisionKind decision)
    {
        await using Fixture f = new(backend);
        await f.PrepareQueuedApprovalAsync(decision);
        await using AgentKernel kernel = await f.OpenAsync();
        AgentRunJobPayload payload = Assert.IsType<AgentRunJobPayload>(await kernel.AgentExecutionJobStore!.GetPayloadAsync(f.JobId));
        Assert.Equal(f.Fence, payload.ApprovalResumeRequest!.ExecutionAdmission);
        await f.AssertOriginalOperationAsync(kernel);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict,
            (await kernel.ContinueAgentExecutionAsync(f.Request with { ApprovalRequest = f.Request.ApprovalRequest! with { Decision = decision == ApprovalDecisionKind.Approved ? ApprovalDecisionKind.Rejected : ApprovalDecisionKind.Approved } })).Disposition);

        // Explicit queue delivery rereads the durable envelope; it does not reuse Submit's in-memory payload.
        f.Model.Hold = true;
        Assert.Single(await kernel.DispatchQueuedJobsAsync(new(MaxCount: 10)));
        try
        {
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(AgentRunJobStatus.Running, (await kernel.GetJobAsync(f.JobId))!.Status);
            await f.AssertOriginalOperationAsync(kernel);
            Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tool.Calls);
        }
        finally { f.Model.Release.TrySetResult(); }
        await WaitAsync(kernel, f.JobId, AgentRunJobStatus.Completed);
        await f.AssertOriginalOperationAsync(kernel);
        AgentExecutionSnapshot after = (await kernel.GetAgentExecutionAsync(Fixture.Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionPhase.Closed, after.Admission!.Phase);
        Assert.Equal(ExecutionExitClassification.Returned, after.AcceptedExitReceipt!.Classification);
        Assert.Equal(2, after.ExitReceipts.Count);
        IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)kernel.AgentExecutionStore!).QueryToolExecutionStatesAsync(new("session", "thread", "agent"));
        ApprovalContinuation? claim = await ((IApprovalStore)kernel.AgentExecutionStore!).GetContinuationAsync(f.Request.ApprovalRequest!.ApprovalId);
        if (decision == ApprovalDecisionKind.Approved)
        {
            Assert.Equal(ToolExecutionLifecycleState.Terminal, Assert.Single(effects).Lifecycle);
            Assert.Single((await kernel.ConversationStore.GetMessagesAsync("thread", 100)), x => x.Role == MessageRole.Tool);
            Assert.Equal(ApprovalContinuationState.Applied, Assert.IsType<ApprovalContinuation>(claim).State);
        }
        else
        {
            Assert.Empty(effects);
            Assert.Null(claim);
            Assert.DoesNotContain(await kernel.ConversationStore.GetMessagesAsync("thread", 100), x => x.Role == MessageRole.Tool);
        }
        f.Model.Hold = false;
        AgentExecutionContinuationResult next = await kernel.ContinueAgentExecutionAsync(new(Fixture.Scope, "execution", "next-normal", after.Record.Version,
            after.AcceptedExitReceipt.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            new("session", MultimodalMessageFactory.Text(MessageRole.User, "next"), "thread")));
        Assert.True(next.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(", ", next.Issues));
        await WaitAsync(kernel, next.Job!.JobId, AgentRunJobStatus.Completed);
        Assert.NotEqual(f.JobId, next.Job.JobId);
        Assert.NotEqual(f.Record.Plan.AdmissionId, next.Request!.Plan.AdmissionId);
        Assert.Equal(3, (await kernel.GetAgentExecutionAsync(Fixture.Scope, "execution"))!.ExitReceipts.Count);
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tool.Calls);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(3, (await kernel.QueryJobsAsync(new("session", "thread", "agent"))).Count);
        await f.AssertOriginalOperationAsync(kernel);
    }

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("file", false)]
    [InlineData("sqlite", true)]
    [InlineData("file", true)]
    public async Task MissingOrMismatchedPersistedFence_StillFailsClosed(string backend, bool mismatch)
    {
        await using Fixture f = new(backend);
        await f.PrepareQueuedApprovalAsync(ApprovalDecisionKind.Approved);
        await f.MutatePayloadAsync(mismatch);
        await using AgentKernel kernel = await f.OpenAsync();
        AgentRunJobPayload durable = (await kernel.AgentExecutionJobStore!.GetPayloadAsync(f.JobId))!;
        if (!mismatch) Assert.Null(durable.ApprovalResumeRequest!.ExecutionAdmission);
        foreach (AgentExecutionContinuationResult result in new[]
        {
            await kernel.ContinueAgentExecutionAsync(f.Request),
            await kernel.DiagnoseAgentExecutionContinuationAsync(Fixture.Scope, "execution", "approval")
        })
        {
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
            Assert.Contains("continuation.job_identity_conflict", result.Issues);
        }
        Assert.Equal(0, f.Tool.Calls);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(2, (await kernel.QueryJobsAsync(new("session", "thread", "agent"))).Count);
    }

    private static async Task WaitAsync(AgentKernel kernel, string id, AgentRunJobStatus expected)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(25));
        while (true)
        {
            AgentRunJobDescriptor job = (await kernel.GetJobAsync(id))!;
            if (job.Status == expected) return;
            Assert.False(job.Status is AgentRunJobStatus.Failed or AgentRunJobStatus.Cancelled, job.Error);
            await Task.Delay(15, timeout.Token);
        }
    }

    private sealed class Fixture(string backend) : IAsyncDisposable
    {
        public static readonly AgentExecutionScope Scope = new("session", "agent");
        private readonly string _root = Path.Combine(Path.GetTempPath(), "approval-durable-e2e-" + Guid.NewGuid().ToString("N"));
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic("agent", "Agent", "Test");
        public Model Model { get; } = new();
        public Tool Tool { get; } = new();
        public AgentExecutionContinuationRequest Request { get; private set; } = null!;
        public ExecutionContinuationRecord Record { get; private set; } = null!;
        public AgentExecutionActivationFence Fence { get; private set; } = null!;
        public ExecutionActivationEntryReceipt Entry { get; private set; } = null!;
        public string JobId { get; private set; } = null!;
        public async Task<AgentKernel> OpenAsync(bool held = false)
        {
            Directory.CreateDirectory(_root);
            IAgentRuntimeStore store = backend == "sqlite" ? new SqliteAgentStore(Path.Combine(_root, "kernel.db")) : new FileSystemAgentStore(Path.Combine(_root, "files"));
            AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(store).WithModelClient(Model).WithToolExecutor(Tool)
                .WithToolCatalog(new StaticToolCatalog([new ToolDefinition("test.tool", "Tool", "Test", ToolRiskLevel.High)]));
            if (held) builder.WithRunJobStore(new AgentExecutionStartCoordinatorTests.HeldJobs((IAgentRunJobStore)store));
            return await builder.BuildAsync();
        }

        public async Task PrepareQueuedApprovalAsync(ApprovalDecisionKind decision)
        {
            await using (AgentKernel initial = await OpenAsync())
            {
                SessionDescriptor session = await initial.ConversationStore.GetOrCreateSessionAsync("session", Agent);
                await initial.ThreadStateStore.GetOrCreateAsync(session, "thread");
                await initial.CreateAgentExecutionAsync(new(Scope, "execution", "goal", "thread"));
                AgentExecutionStartResult start = await initial.StartAgentExecutionAsync(new(Scope, "execution", "start", 1, Agent,
                    new("session", MultimodalMessageFactory.Text(MessageRole.User, "initial"), "thread")));
                await WaitAsync(initial, start.Job!.JobId, AgentRunJobStatus.WaitingForApproval);
                ApprovalRequest approval = (await initial.GetJobResultAsync(start.Job.JobId))!.PendingApproval!;
                string code = ApprovalResolutionCodes.FromDecision(decision);
                Dictionary<string, string> metadata = new(approval.Metadata!)
                {
                    [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                    [ApprovalMetadataKeys.ApprovalResolutionCode] = code,
                    [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
                };
                await ((IApprovalStore)initial.AgentExecutionStore!).TryRecordDecisionAsync(approval, new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, Code: code, Metadata: metadata));
                AgentExecutionSnapshot current = (await initial.GetAgentExecutionAsync(Scope, "execution"))!;
                Request = new(Scope, "execution", "approval", current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
                    ExecutionContinuationIntent.ApprovalContinuation, Agent, ApprovalRequest: new("session", "thread", approval.ApprovalId, decision));
            }
            await using (AgentKernel submitting = await OpenAsync(held: true))
            {
                bool responseLost = false;
                submitting.ExecutionContinuationCoordinator!.Observer = stage =>
                {
                    if (stage == ExecutionContinuationStage.JobSubmitted)
                    {
                        responseLost = true;
                        throw new IOException("Injected response loss after durable Job creation");
                    }
                    return Task.CompletedTask;
                };
                try { await submitting.ContinueAgentExecutionAsync(Request); } catch (IOException) { }
                Assert.True(responseLost);
                AgentExecutionSnapshot state = (await submitting.GetAgentExecutionAsync(Scope, "execution"))!;
                Record = Assert.Single(state.Continuations);
                Entry = state.Admission!.EntryReceipt!;
                AgentRunJobDescriptor queued = Assert.Single((await submitting.QueryJobsAsync(new("session", "thread", "agent"))), x => x.Status == AgentRunJobStatus.Queued);
                JobId = queued.JobId;
                Fence = AgentExecutionActivationFence.FromReceipt(state.Admission!.ActivationReceipt!) with
                {
                    ContinuationRequestId = "approval"
                };
                Assert.Equal(Fence, (await submitting.AgentExecutionJobStore!.GetPayloadAsync(JobId))!.ApprovalResumeRequest!.ExecutionAdmission);
                Assert.Equal(0, Tool.Calls);
                Assert.Equal(1, Model.Calls);
            }
        }

        public async Task AssertOriginalOperationAsync(AgentKernel kernel)
        {
            foreach (AgentExecutionContinuationResult result in new[] { await kernel.ContinueAgentExecutionAsync(Request),
                await kernel.DiagnoseAgentExecutionContinuationAsync(Scope, "execution", "approval") })
            {
                Assert.True(result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition + ": " + string.Join(", ", result.Issues));
                Assert.Equal(JobId, result.Job!.JobId);
                Assert.Equal(Record, result.Request);
            }
            Assert.Equal(Fence, (await kernel.AgentExecutionJobStore!.GetPayloadAsync(JobId))!.ApprovalResumeRequest!.ExecutionAdmission);
            AgentExecutionSnapshot current = (await kernel.GetAgentExecutionAsync(Scope, "execution"))!;
            if (current.Admission!.AdmissionId == Record.Plan.AdmissionId)
                Assert.Equal(Entry, current.Admission.EntryReceipt);
            else
                Assert.Contains(current.ExitReceipts, exit => exit.AdmissionId == Record.Plan.AdmissionId &&
                    exit.EntryVersion == Entry.ExecutionVersion && exit.EntryFingerprint == ExecutionBoundaryRules.EntryFingerprint(Entry));
        }

        public async Task MutatePayloadAsync(bool mismatch)
        {
            string Mutate(string json)
            {
                JsonObject root = JsonNode.Parse(json)!.AsObject();
                JsonObject request = root.First(x => x.Key.Equals("ApprovalResumeRequest", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
                string key = request.First(x => x.Key.Equals("ExecutionAdmission", StringComparison.OrdinalIgnoreCase)).Key;
                if (!mismatch) request.Remove(key);
                else
                {
                    JsonObject fence = request[key]!.AsObject();
                    string activationKey = fence.First(x => x.Key.Equals("ActivationId", StringComparison.OrdinalIgnoreCase)).Key;
                    fence[activationKey] = "wrong-activation";
                }
                return root.ToJsonString();
            }
            if (backend == "file")
            {
                string path = Directory.GetFiles(Path.Combine(_root, "files", "run-job-payloads"), "*.json")
                    .Single(path => JsonNode.Parse(File.ReadAllText(path))!.AsObject().Any(x =>
                        x.Key.Equals("ApprovalResumeRequest", StringComparison.OrdinalIgnoreCase) && x.Value is JsonObject));
                await File.WriteAllTextAsync(path, Mutate(await File.ReadAllTextAsync(path)));
            }
            else
            {
                await using SqliteConnection connection = new("Data Source=" + Path.Combine(_root, "kernel.db"));
                await connection.OpenAsync();
                await using SqliteCommand read = connection.CreateCommand();
                read.CommandText = "SELECT json FROM run_job_payloads WHERE job_id = $id";
                read.Parameters.AddWithValue("$id", JobId);
                string json = (string)(await read.ExecuteScalarAsync())!;
                await using SqliteCommand write = connection.CreateCommand();
                write.CommandText = "UPDATE run_job_payloads SET json = $json WHERE job_id = $id";
                write.Parameters.AddWithValue("$id", JobId);
                write.Parameters.AddWithValue("$json", Mutate(json));
                Assert.Equal(1, await write.ExecuteNonQueryAsync());
            }
        }

        public ValueTask DisposeAsync()
        {
            Model.Release.TrySetResult();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Model : IModelClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool Hold { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                ToolCall tool = new("call", "test.tool", "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, string.Empty, toolCalls: [tool]), [tool]);
            }
            if (Hold) { Entered.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []);
        }
    }

    private sealed class Tool : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "done"));
        }
    }
}
