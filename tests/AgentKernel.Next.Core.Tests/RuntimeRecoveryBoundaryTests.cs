using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class RuntimeRecoveryBoundaryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("runtime-recovery-").FullName;
    private string Marker => Path.Combine(_root, "marker.txt");
    private static readonly AgentProfile Agent = AgentProfile.CreateBasic("agent", "Agent", "Test");
    private static readonly ToolDefinition Write = new("marker.write", "Write", "Record a marker", ToolRiskLevel.High,
        Metadata: new Dictionary<string, string> { ["target"] = "test" });

    [Theory]
    [InlineData("disabled")]
    [InlineData("removed")]
    [InlineData("allowlist")]
    [InlineData("grant")]
    [InlineData("changed")]
    [InlineData("same")]
    public async Task ApprovedAfterReopen_ChecksCurrentPolicyAndCatalogBeforeClaim(string change)
    {
        ToolDefinition initial = Write with { CapabilityId = "marker" };
        AgentProfile authorized = Agent with
        {
            CapabilityGrants = [new AgentCapabilityGrant("marker", CapabilityPermission.Execute)]
        };
        ApprovalRequest approval;
        await using (AgentKernel first = await BuildAsync(new FileSystemAgentStore(_root), initial))
        {
            AgentRunResult pending = await first.RunAsync(authorized, Request());
            approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
            Assert.False(File.Exists(Marker));
        }

        AgentProfile current = change switch
        {
            "disabled" => authorized with { ExecutionPolicy = new(AllowToolCalls: false) },
            "allowlist" => authorized with { AllowedToolIds = ["other.tool"] },
            "grant" => authorized with { CapabilityGrants = [] },
            _ => authorized
        };
        ToolDefinition? definition = change switch
        {
            "removed" => null,
            "changed" => initial with { Metadata = new Dictionary<string, string> { ["target"] = "different" } },
            _ => initial
        };
        await using AgentKernel reopened = await BuildAsync(new FileSystemAgentStore(_root), definition, resume: true);
        ApprovalResumeRequest resume = new("session", "thread", approval.ApprovalId, ApprovalDecisionKind.Approved);
        if (change == "same")
        {
            AgentRunResult result = await reopened.ResumeApprovalAsync(current, resume);
            Assert.True(result.IsCompleted);
            Assert.Single(result.ToolResults);
            Assert.Equal("x", await File.ReadAllTextAsync(Marker));
            return;
        }

        Exception? failure = await Record.ExceptionAsync(() => reopened.ResumeApprovalAsync(current, resume));
        Assert.False(File.Exists(Marker));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Null(await reopened.ApprovalStore.GetResolutionAsync(approval.ApprovalId));
        Assert.Null(await reopened.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
        await reopened.ResumeApprovalAsync(current, resume with { Decision = ApprovalDecisionKind.Rejected });
        Assert.False(File.Exists(Marker));
        Assert.Equal(ApprovalDecisionKind.Rejected, (await reopened.ApprovalStore.GetResolutionAsync(approval.ApprovalId))?.Decision);
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    public async Task ReceiptFailureAfterWrite_DoesNotCancelOrRequeueAndReopenNeverRepeats(string backend, bool committed)
    {
        IAgentRuntimeStore Open() => backend == "file"
            ? new FileSystemAgentStore(_root)
            : new SqliteAgentStore(Path.Combine(_root, "state.db"));
        ToolDefinition write = Write with { RiskLevel = ToolRiskLevel.Low };
        IAgentRuntimeStore store = Open();
        var fault = new LostReceiptStore((IToolExecutionStateStore)store, committed);
        await using (AgentKernel first = await BuildAsync(store, write, fault))
        {
            await first.SubmitRunAsync(Agent, Request());
            using CancellationTokenSource guard = new(TimeSpan.FromSeconds(30));
            AgentRunJobDescriptor job;
            while (true)
            {
                job = Assert.IsType<AgentRunJobDescriptor>(await ((IAgentRunJobStore)store).GetAsync("run", guard.Token));
                if (job.Attempt == 1 && job.LeaseUntilUtc is null) break;
                await Task.Delay(20, guard.Token);
            }

            Assert.Equal("x", await File.ReadAllTextAsync(Marker));
            Assert.Equal(AgentRunJobStatus.Failed, job.Status);
            Assert.Null(job.NextAttemptAtUtc);
            Assert.Contains("evidence", job.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Null(await first.GetJobResultAsync("run"));
        }

        IAgentRuntimeStore after = Open();
        await using AgentKernel reopened = await BuildAsync(after, write);
        await using var runner = new DefaultAgentRunJobRunner(reopened.Orchestrator, after);
        Assert.Empty(await runner.RecoverAsync(new(AgentRunJobRecoveryAction.Requeue)));
        Assert.Empty(await runner.DispatchQueuedAsync(new()));
        ToolExecutionState state = Assert.Single(await ((IToolExecutionStateStore)after)
            .QueryToolExecutionStatesAsync(new(RunId: "run")));
        Assert.Equal(committed ? ToolExecutionLifecycleState.Terminal : ToolExecutionLifecycleState.Started, state.Lifecycle);
        Assert.Equal(committed ? ToolEffectKnowledge.OutcomeObserved : ToolEffectKnowledge.Unknown, state.EffectKnowledge);
        Assert.Equal(WorkflowCheckpointKind.Failed, (await reopened.ThreadStateStore.GetLatestCheckpointAsync("thread"))?.Kind);
        Assert.DoesNotContain(await reopened.ConversationStore.GetMessagesAsync("thread", 20), m => m.Role == MessageRole.Tool);
        Assert.Equal("x", await File.ReadAllTextAsync(Marker));
    }

    [Theory]
    [InlineData("file", true)]
    [InlineData("sqlite", true)]
    [InlineData("file", false)]
    [InlineData("sqlite", false)]
    public async Task ExpiredAttempt_UnknownToolEffectPreventsRequeue(string backend, bool started)
    {
        IAgentRuntimeStore Open() => backend == "file" ? new FileSystemAgentStore(_root) : new SqliteAgentStore(Path.Combine(_root, "jobs.db"));
        IAgentRuntimeStore store = Open();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor job = new("run", AgentRunJobKind.Run, AgentRunJobStatus.Running,
            "agent", "session", "thread", now.AddMinutes(-2), now.AddMinutes(-2),
            OwnerId: "previous", Attempt: 1, LeaseUntilUtc: now.AddMinutes(-1));
        Assert.True(await store.CreateAsync(job, new(job.JobId, job.Kind, Agent, RunRequest: Request())));
        if (started)
        {
            IToolExecutionStateStore tools = (IToolExecutionStateStore)store;
            Assert.Equal(ToolExecutionPrepareOutcome.Created,
                (await tools.TryPrepareAsync(new("execution", ToolExecutionSourceKind.Direct, "session", "thread",
                    "agent", "run", 1, 0, Write.ToolId, "call", "{}", now.AddMinutes(-2)))).Outcome);
            Assert.Equal(ToolExecutionStartOutcome.Started,
                (await tools.TryStartAsync(new("execution", "claim", now.AddMinutes(-2)))).Outcome);
            await File.AppendAllTextAsync(Marker, "x");
        }

        IAgentRuntimeStore next = Open();
        await using AgentKernel kernel = await BuildAsync(next, Write);
        await using var runner = new DefaultAgentRunJobRunner(kernel.Orchestrator, next);
        var recovered = await runner.RecoverAsync(new(AgentRunJobRecoveryAction.Requeue));
        if (!started)
        {
            Assert.Equal(AgentRunJobStatus.Queued, Assert.Single(recovered).Status);
            return;
        }
        Assert.Empty(recovered);
        Assert.Equal(job, await ((IAgentRunJobStore)next).GetAsync("run"));
        Assert.Empty(await runner.DispatchQueuedAsync(new()));
        Assert.Equal("x", await File.ReadAllTextAsync(Marker));
    }

    [Fact]
    public async Task FileCheckpoint_SerializationFailureLeavesPreviousPublicationReadable()
    {
        FileSystemAgentStore store = new(_root);
        WorkflowCheckpoint prior = new("checkpoint", "thread", "session", "agent", 1, WorkflowCheckpointKind.Suspended, DateTimeOffset.UtcNow);
        await store.SaveCheckpointAsync(prior);
        var invalid = prior with { Metadata = new ThrowingMetadata(), Kind = WorkflowCheckpointKind.Completed };
        await Assert.ThrowsAsync<IOException>(() => store.SaveCheckpointAsync(invalid));
        FileSystemAgentStore reopened = new(_root);
        Assert.Equal(prior, await reopened.GetLatestCheckpointAsync("thread"));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FileHistory_JsonNullIsNotAnEmptyHistory()
    {
        FileSystemAgentStore store = new(_root);
        await store.AppendMessageAsync("thread", Request().UserMessage);
        string messages = Assert.Single(Directory.EnumerateFiles(_root, "messages.json", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(messages, "null");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AppendMessageAsync("thread", Request().UserMessage));
        Assert.Equal("null", await File.ReadAllTextAsync(messages));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetMessagesAsync("thread", 10));
    }

    private static AgentRunRequest Request() => new("session",
        MultimodalMessageFactory.Text(MessageRole.User, "mark"), "thread", Options: new(RunId: "run"));

    private Task<AgentKernel> BuildAsync(IAgentRuntimeStore store, ToolDefinition? definition,
        IToolExecutionStateStore? effects = null, bool resume = false)
    {
        AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(store)
            .WithRunJobRetryPolicy(new(MaxAttempts: 2))
            .WithModelClient(new ScriptedModel(resume))
            .WithToolCatalog(new StaticToolCatalog(definition is null ? [] : [definition]))
            .WithToolExecutor(new MarkerWriter(Marker));
        if (effects is not null) builder.WithToolExecutionStateStore(effects);
        return builder.BuildAsync();
    }

    private sealed class ScriptedModel(bool resume) : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            ToolCall[] calls = resume ? [] : [new("call", Write.ToolId, "{}")];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, resume ? "done" : "", toolCalls: calls), calls));
        }
    }

    private sealed class MarkerWriter(string path) : IToolExecutor
    {
        public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            await File.AppendAllTextAsync(path, "x", cancellationToken);
            return new(toolCall.CallId, toolCall.ToolId, true, "written");
        }
    }

    private sealed class LostReceiptStore(IToolExecutionStateStore inner, bool committed) : IToolExecutionStateStore
    {
        public Task<ToolExecutionPrepareResult> TryPrepareAsync(ToolExecutionPreparation request, CancellationToken ct = default) =>
            inner.TryPrepareAsync(request, ct);
        public Task<ToolExecutionStartResult> TryStartAsync(ToolExecutionStartRequest request, CancellationToken ct = default) =>
            inner.TryStartAsync(request, ct);
        public Task<ToolExecutionState?> GetToolExecutionStateAsync(string id, CancellationToken ct = default) =>
            inner.GetToolExecutionStateAsync(id, ct);
        public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(ToolExecutionStateQuery query, CancellationToken ct = default) =>
            inner.QueryToolExecutionStatesAsync(query, ct);
        public async Task<ToolExecutionCompleteResult> TryCompleteAsync(ToolExecutionCompletion completion, CancellationToken ct = default)
        {
            if (committed)
            {
                await inner.TryCompleteAsync(completion, ct);
                throw new IOException("Completion acknowledgement lost");
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected the internal receipt deadline.");
        }
    }

    private sealed class ThrowingMetadata : Dictionary<string, string>, IReadOnlyDictionary<string, string>
    {
        IEnumerator<KeyValuePair<string, string>> IEnumerable<KeyValuePair<string, string>>.GetEnumerator() =>
            throw new IOException("Interrupted while serializing checkpoint metadata.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
