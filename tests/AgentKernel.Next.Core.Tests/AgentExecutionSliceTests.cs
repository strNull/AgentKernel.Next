using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionSliceTests
{
    private static readonly AgentExecutionScope Scope = new("execution-session", "execution-agent");
    private static readonly AgentExecutionCorrelation Correlation = new("host", "tenant-a", "task-1");

    [Fact]
    public Task InMemoryStore_EnforcesIdentityScopeAndVersionCas()
    {
        InMemoryAgentExecutionStore store = new();
        return AssertStoreContractAsync(store, store);
    }

    [Fact]
    public async Task SqliteStore_EnforcesContractAcrossInstancesAndReopen()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "executions.db");
            SqliteAgentStore first = new(path);
            SqliteAgentStore second = new(path);
            await AssertStoreContractAsync(first, second);

            SqliteAgentStore reopened = new(path);
            await AssertPersistedAsync(reopened);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystemStore_EnforcesContractAcrossInstancesAndReopen()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore first = new(root);
            FileSystemAgentStore second = new(root);
            await AssertStoreContractAsync(first, second);

            FileSystemAgentStore reopened = new(root);
            await AssertPersistedAsync(reopened);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task SqliteStore_ConcurrentVersionCasHasExactlyOneWinner()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "race.db");
            await AssertConcurrentCasAsync(new SqliteAgentStore(path), new SqliteAgentStore(path));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystemStore_ConcurrentVersionCasHasExactlyOneWinner()
    {
        string root = CreateTempDirectory();
        try
        {
            await AssertConcurrentCasAsync(new FileSystemAgentStore(root), new FileSystemAgentStore(root));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("run")]
    [InlineData("job")]
    [InlineData("approval")]
    [InlineData("tool")]
    [InlineData("checkpoint")]
    public Task InMemoryStore_TypedAuthorityReferenceCannotBeRebound(string kind)
    {
        InMemoryAgentExecutionStore store = new();
        return AssertAuthorityReferenceCannotBeReboundAsync(store, store, kind);
    }

    [Fact]
    public async Task SqliteStore_TypedAuthorityReferencesCannotBeReboundAcrossExecutions()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "ownership.db");
            SqliteAgentStore first = new(path);
            SqliteAgentStore second = new(path);
            foreach (string kind in new[] { "run", "job", "approval", "tool", "checkpoint" })
                await AssertAuthorityReferenceCannotBeReboundAsync(first, second, kind);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystemStore_TypedAuthorityReferencesCannotBeReboundAcrossExecutions()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore first = new(root);
            FileSystemAgentStore second = new(root);
            foreach (string kind in new[] { "run", "job", "approval", "tool", "checkpoint" })
                await AssertAuthorityReferenceCannotBeReboundAsync(first, second, kind);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task Preflight_NewExecutionWithoutTrustedSealIsUnknownAndStaleVersionConflicts()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        AgentExecutionPreflight preflight = new(fixture.Executions, fixture.Threads,
            fixture.Jobs, fixture.Approvals, fixture.Tools);

        AgentExecutionResumePreflightResult initial = await preflight.InspectAsync(new(
            fixture.ExecutionId, 1, Scope));
        AgentExecutionResumePreflightResult stale = await preflight.InspectAsync(new(
            fixture.ExecutionId, 2, Scope));

        // Allowed is reserved for a future trusted runtime association seal.
        Assert.Equal(AgentExecutionResumeDisposition.Unknown, initial.Disposition);
        Assert.Contains(initial.Issues,
            issue => issue.Code == "execution.runtime_association_unverified");
        Assert.Equal(AgentExecutionResumeDisposition.Conflict, stale.Disposition);
        Assert.Contains(stale.Issues, issue => issue.Code == "execution.version_conflict");
        Assert.Equal(1, stale.ObservedVersion);
        Assert.Equal(1, (await fixture.Executions.GetAsync(Scope, fixture.ExecutionId))?.Record.Version);
    }

    [Fact]
    public async Task Preflight_PendingApproval_RequiresApprovalWithoutClaimingIt()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        ApprovalRequest approval = await fixture.AddApprovalAsync();
        await fixture.SetReferencesAsync(References(checkpointId: approval.Checkpoint.CheckpointId,
            approvalIds: [approval.ApprovalId]));

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.NeedApproval, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "approval.pending");
        Assert.Null(await fixture.Approvals.GetResolutionAsync(approval.ApprovalId));
        Assert.Null(await fixture.Approvals.GetContinuationAsync(approval.ApprovalId));
        Assert.Equal(2, (await fixture.Executions.GetAsync(Scope, fixture.ExecutionId))?.Record.Version);
    }

    [Fact]
    public async Task Preflight_RejectedApproval_RequiresHumanInputAndDoesNotExecuteTool()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        ApprovalRequest approval = await fixture.AddApprovalAsync();
        await fixture.SetReferencesAsync(References(checkpointId: approval.Checkpoint.CheckpointId,
            approvalIds: [approval.ApprovalId]));
        ApprovalDecisionCommitResult decision = await fixture.Approvals.TryRecordDecisionAsync(
            approval,
            new ApprovalResolution(approval.ApprovalId, ApprovalDecisionKind.Rejected,
                DateTimeOffset.UtcNow, Code: ApprovalResolutionCodes.Rejected));
        Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, decision.Outcome);

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.NeedHumanInput, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "approval.original_action_denied");
        Assert.Empty(await fixture.Tools.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(
            ThreadId: fixture.Thread.ThreadId)));
    }

    [Fact]
    public async Task Preflight_UnknownToolEffect_RequiresReconciliation()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        WorkflowCheckpoint checkpoint = await fixture.AddCheckpointAsync("checkpoint-tool");
        ToolExecutionPreparation preparation = new(
            "tool-execution-1", ToolExecutionSourceKind.Direct,
            Scope.SessionId, fixture.Thread.ThreadId, Scope.AgentId, "run-1", 1, 0,
            "test.tool", "call-1", "{}", DateTimeOffset.UtcNow);
        ToolExecutionPrepareResult prepared = await fixture.Tools.TryPrepareAsync(preparation);
        Assert.Equal(ToolExecutionPrepareOutcome.Created, prepared.Outcome);
        ToolExecutionStartResult started = await fixture.Tools.TryStartAsync(new(
            preparation.ExecutionId, "start-claim-1", DateTimeOffset.UtcNow));
        Assert.Equal(ToolExecutionStartOutcome.Started, started.Outcome);
        ToolExecutionCompleteResult completed = await fixture.Tools.TryCompleteAsync(new(
            preparation.ExecutionId, "start-claim-1", DateTimeOffset.UtcNow,
            ToolEffectKnowledge.Unknown,
            new ToolResult(preparation.CallId, preparation.ToolId, false, "", "Effect unknown")));
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        await fixture.SetReferencesAsync(References(checkpointId: checkpoint.CheckpointId,
            runIds: ["run-1"], toolIds: [preparation.ExecutionId]));

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.NeedReconciliation, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "tool.effect_unknown");
        Assert.NotEqual(fixture.ExecutionId, preparation.ExecutionId);
        Assert.Equal(ToolEffectKnowledge.Unknown,
            (await fixture.Tools.GetToolExecutionStateAsync(preparation.ExecutionId))?.EffectKnowledge);
    }

    [Fact]
    public async Task Preflight_ActiveJobLease_ReturnsConflictWithoutDispatch()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        WorkflowCheckpoint checkpoint = await fixture.AddCheckpointAsync("checkpoint-job");
        AgentRunJobDescriptor job = new(
            "job-1", AgentRunJobKind.Run, AgentRunJobStatus.Queued,
            Scope.AgentId, Scope.SessionId, fixture.Thread.ThreadId, DateTimeOffset.UtcNow);
        AgentRunJobPayload payload = new(job.JobId, job.Kind,
            AgentProfile.CreateBasic(Scope.AgentId, "Execution test", "Execution test agent."),
            RunRequest: new AgentRunRequest(Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "test"), fixture.Thread.ThreadId));
        Assert.True(await fixture.Jobs.CreateAsync(job, payload));
        AgentRunJobDescriptor? leased = await fixture.Jobs.TryAcquireAsync(
            job.JobId, "other-owner", TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow);
        Assert.Equal(AgentRunJobStatus.Running, leased?.Status);
        await fixture.SetReferencesAsync(References(checkpointId: checkpoint.CheckpointId,
            runIds: ["run-1"], jobIds: [job.JobId]));

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.Conflict, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "job.active_delivery");
        Assert.Equal(leased, await fixture.Jobs.GetAsync(job.JobId));
    }

    [Fact]
    public async Task Preflight_MissingCheckpoint_RemainsUnknown()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        await fixture.SetReferencesAsync(References(runIds: ["run-1"], sealedAssociations: false));

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.Unknown, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "execution.checkpoint_missing");
    }

    [Fact]
    public async Task Preflight_MissingExecutionStore_RemainsUnknown()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        AgentExecutionPreflight preflight = new(null, fixture.Threads, fixture.Jobs,
            fixture.Approvals, fixture.Tools);

        AgentExecutionResumePreflightResult result = await preflight.InspectAsync(new(
            fixture.ExecutionId, 1, Scope));

        Assert.Equal(AgentExecutionResumeDisposition.Unknown, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "execution.store_unavailable");
    }

    [Fact]
    public async Task Preflight_EvidenceReferenceWithoutAuthoritativeReader_RemainsUnknown()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        await fixture.SetReferencesAsync(References() with { EvidenceIds = ["evidence-1"] });

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.Unknown, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "evidence.reader_unavailable");
    }

    [Fact]
    public async Task Preflight_CallerSealedActiveExecutionCannotHideUnlinkedActiveJob()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        AgentRunJobDescriptor job = await fixture.AddActiveUnlinkedJobAsync("unlinked-job");
        await fixture.SetReferencesAsync(References());

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.Unknown, result.Disposition);
        Assert.Contains(result.Issues, issue => issue.Code == "execution.runtime_association_unverified");
        Assert.Equal(AgentRunJobStatus.Running, (await fixture.Jobs.GetAsync(job.JobId))?.Status);
    }

    [Fact]
    public async Task Preflight_CreatedExecutionWithUnlinkedJobRemainsUnknownWithoutTrustedSeal()
    {
        PreflightFixture fixture = await PreflightFixture.CreateAsync();
        AgentRunJobDescriptor job = await fixture.AddActiveUnlinkedJobAsync("preexisting-job");

        AgentExecutionResumePreflightResult result = await fixture.InspectAsync();

        Assert.Equal(AgentExecutionResumeDisposition.Unknown, result.Disposition);
        Assert.Contains(result.Issues,
            issue => issue.Code == "execution.runtime_association_unverified");
        Assert.Equal(1, result.ObservedVersion);
        Assert.Equal(AgentRunJobStatus.Running, (await fixture.Jobs.GetAsync(job.JobId))?.Status);
    }

    private static async Task AssertConcurrentCasAsync(
        IAgentExecutionStore first, IAgentExecutionStore second)
    {
        AgentExecutionCreateRequest create = new(Scope, "race-execution", "race-goal",
            "race-thread");
        Assert.Equal(AgentExecutionWriteOutcome.Created, (await first.CreateAsync(create)).Outcome);
        AgentExecutionUpdateRequest update = new(Scope, create.AgentExecutionId, 1,
            AgentExecutionLifecycleState.Active, AgentExecutionReferences.Empty);

        AgentExecutionWriteResult[] results = await Task.WhenAll(
            first.UpdateCasAsync(update), second.UpdateCasAsync(update));

        Assert.Single(results, result => result.Outcome == AgentExecutionWriteOutcome.Updated);
        Assert.Single(results, result => result.Outcome == AgentExecutionWriteOutcome.Conflict);
        Assert.Equal(2, (await second.GetAsync(Scope, create.AgentExecutionId))?.Record.Version);
    }

    private static async Task AssertAuthorityReferenceCannotBeReboundAsync(
        IAgentExecutionStore first, IAgentExecutionStore second, string kind)
    {
        string ownerThreadId = $"thread-owner-{kind}";
        string successorThreadId = $"thread-successor-{kind}";
        string ownerId = $"owner-{kind}";
        string successorId = $"successor-{kind}";
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await first.CreateAsync(new(Scope, ownerId, $"goal-owner-{kind}", ownerThreadId))).Outcome);
        AgentExecutionReferences ownerReferences = AuthorityReferences(kind, "owner");
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await first.UpdateCasAsync(new(Scope, ownerId, 1,
                AgentExecutionLifecycleState.Active, ownerReferences))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await second.CreateAsync(new(Scope, successorId, $"goal-successor-{kind}", successorThreadId))).Outcome);

        AgentExecutionReferences successorReferences = AuthorityReferences(kind, "successor");
        AgentExecutionWriteResult blocked = await second.UpdateCasAsync(new(
            Scope, successorId, 1, AgentExecutionLifecycleState.Active, successorReferences));

        Assert.Equal(AgentExecutionWriteOutcome.Conflict, blocked.Outcome);
        Assert.Equal(2, (await first.GetAsync(Scope, ownerId))?.Record.Version);
        Assert.Equal(1, (await second.GetAsync(Scope, successorId))?.Record.Version);
    }

    private static AgentExecutionReferences AuthorityReferences(string kind, string identity) =>
        kind switch
        {
            "run" => References(checkpointId: $"checkpoint-{identity}-run", runIds: ["shared-run"]),
            "job" => References(checkpointId: $"checkpoint-{identity}-job",
                runIds: [$"run-{identity}-job"], jobIds: ["shared-job"]),
            "approval" => References(approvalIds: ["shared-approval"]),
            "tool" => References(checkpointId: $"checkpoint-{identity}-tool",
                runIds: [$"run-{identity}-tool"], toolIds: ["shared-tool"]),
            "checkpoint" => References(checkpointId: "shared-checkpoint"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static async Task AssertStoreContractAsync(
        IAgentExecutionStore first, IAgentExecutionStore second)
    {
        AgentExecutionCreateRequest create = new(Scope, "execution-1", "goal-anchor-1",
            "thread-1", Correlation);
        AgentExecutionWriteResult created = await first.CreateAsync(create);
        Assert.Equal(AgentExecutionWriteOutcome.Created, created.Outcome);
        Assert.Equal(1, created.Snapshot?.Record.Version);
        Assert.Equal(AgentExecutionLifecycleState.Created, created.Snapshot?.Record.LifecycleState);
        Assert.Equal(AgentExecutionWriteOutcome.Idempotent,
            (await second.CreateAsync(create)).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Conflict,
            (await second.CreateAsync(create with { GoalAnchorRef = "changed-goal" })).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Conflict,
            (await second.CreateAsync(create with
            {
                AgentExecutionId = "execution-2", GoalAnchorRef = "goal-anchor-2"
            })).Outcome);

        AgentExecutionScope otherScope = new("other-session", Scope.AgentId);
        Assert.Equal(AgentExecutionWriteOutcome.Conflict,
            (await second.CreateAsync(create with { Scope = otherScope })).Outcome);
        Assert.Null(await second.GetAsync(otherScope, create.AgentExecutionId));
        Assert.Empty(await second.ListByCorrelationAsync(otherScope, Correlation));
        Assert.Equal(AgentExecutionWriteOutcome.NotFound,
            (await second.UpdateCasAsync(new(otherScope, create.AgentExecutionId, 1,
                AgentExecutionLifecycleState.Active, AgentExecutionReferences.Empty))).Outcome);
        IReadOnlyList<AgentExecutionSnapshot> matches = await second.ListByCorrelationAsync(Scope, Correlation);
        Assert.Single(matches);
        Assert.Equal(create.AgentExecutionId, matches[0].Record.AgentExecutionId);
        Assert.Empty(await second.ListByCorrelationAsync(Scope,
            Correlation with { ExternalKey = "other-task" }));

        AgentExecutionReferences refs = References(checkpointId: "checkpoint-1",
            runIds: ["run-1"], jobIds: ["job-1"]);
        AgentExecutionUpdateRequest update = new(Scope, create.AgentExecutionId, 1,
            AgentExecutionLifecycleState.Active, refs);
        AgentExecutionWriteResult updated = await second.UpdateCasAsync(update);
        Assert.Equal(AgentExecutionWriteOutcome.Updated, updated.Outcome);
        Assert.Equal(2, updated.Snapshot?.Record.Version);
        Assert.Equal(AgentExecutionWriteOutcome.Conflict,
            (await first.UpdateCasAsync(update)).Outcome);
        AgentExecutionSnapshot persisted = Assert.IsType<AgentExecutionSnapshot>(
            await first.GetAsync(Scope, create.AgentExecutionId));
        Assert.Equal(create.GoalAnchorRef, persisted.Record.GoalAnchorRef);
        Assert.Equal(create.PrimaryThreadId, persisted.Record.PrimaryThreadId);
        Assert.Equal(create.ExternalCorrelation, persisted.Record.ExternalCorrelation);
        Assert.Equal(refs.WorkflowCheckpointId, persisted.References.WorkflowCheckpointId);
        Assert.Equal(refs.RunIds, persisted.References.RunIds);
        await Assert.ThrowsAsync<ArgumentException>(() => first.UpdateCasAsync(
            new(Scope, create.AgentExecutionId, 2, AgentExecutionLifecycleState.Active,
                AgentExecutionReferences.Empty)));
    }

    private static async Task AssertPersistedAsync(IAgentExecutionStore reopened)
    {
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await reopened.GetAsync(Scope, "execution-1"));
        Assert.Equal(2, snapshot.Record.Version);
        Assert.Equal("goal-anchor-1", snapshot.Record.GoalAnchorRef);
        Assert.Equal("checkpoint-1", snapshot.References.WorkflowCheckpointId);
        Assert.Equal(new[] { "run-1" }, snapshot.References.RunIds);
        Assert.Single(await reopened.ListByCorrelationAsync(Scope, Correlation));
    }

    private static AgentExecutionReferences References(
        string? checkpointId = null,
        IReadOnlyList<string>? runIds = null,
        IReadOnlyList<string>? jobIds = null,
        IReadOnlyList<string>? approvalIds = null,
        IReadOnlyList<string>? toolIds = null,
        bool sealedAssociations = true) => new(
            runIds ?? [], checkpointId, jobIds ?? [], approvalIds ?? [], toolIds ?? [], [],
            sealedAssociations);

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agent-execution-slice-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class PreflightFixture
    {
        public string ExecutionId { get; } = "agent-execution-1";
        public InMemoryAgentExecutionStore Executions { get; } = new();
        public InMemoryThreadStateStore Threads { get; } = new();
        public InMemoryAgentRunJobStore Jobs { get; } = new();
        public InMemoryApprovalStore Approvals { get; } = new();
        public InMemoryToolExecutionStateStore Tools { get; } = new();
        public SessionDescriptor Session { get; private set; } = null!;
        public ConversationThread Thread { get; private set; } = null!;

        public static async Task<PreflightFixture> CreateAsync()
        {
            PreflightFixture fixture = new();
            fixture.Session = new SessionDescriptor(Scope.SessionId, Scope.AgentId, DateTimeOffset.UtcNow);
            fixture.Thread = await fixture.Threads.GetOrCreateAsync(fixture.Session, "execution-thread");
            AgentExecutionWriteResult created = await fixture.Executions.CreateAsync(new(
                Scope, fixture.ExecutionId, "goal-anchor", fixture.Thread.ThreadId));
            Assert.Equal(AgentExecutionWriteOutcome.Created, created.Outcome);
            return fixture;
        }

        public async Task<WorkflowCheckpoint> AddCheckpointAsync(string checkpointId)
        {
            WorkflowCheckpoint checkpoint = new(checkpointId, Thread.ThreadId,
                Scope.SessionId, Scope.AgentId, 1, WorkflowCheckpointKind.ToolExecuted,
                DateTimeOffset.UtcNow);
            await Threads.SaveCheckpointAsync(checkpoint);
            return checkpoint;
        }

        public async Task<ApprovalRequest> AddApprovalAsync()
        {
            WorkflowCheckpoint checkpoint = new("checkpoint-approval", Thread.ThreadId,
                Scope.SessionId, Scope.AgentId, 1, WorkflowCheckpointKind.AwaitingApproval,
                DateTimeOffset.UtcNow, ApprovalId: "approval-1");
            await Threads.SaveCheckpointAsync(checkpoint);
            ApprovalRequest approval = new("approval-1", Session, Thread,
                ApprovalSubjectKind.ToolCall, "Approve", "Approve test action.",
                DateTimeOffset.UtcNow, checkpoint,
                new ToolDefinition("test.tool", "Test", "Test action.", ToolRiskLevel.High),
                new ToolCall("call-approval", "test.tool", "{}"));
            await Approvals.SaveAsync(approval);
            return approval;
        }

        public async Task SetReferencesAsync(AgentExecutionReferences references)
        {
            AgentExecutionSnapshot current = Assert.IsType<AgentExecutionSnapshot>(
                await Executions.GetAsync(Scope, ExecutionId));
            AgentExecutionWriteResult updated = await Executions.UpdateCasAsync(new(
                Scope, ExecutionId, current.Record.Version, AgentExecutionLifecycleState.Active,
                references));
            Assert.Equal(AgentExecutionWriteOutcome.Updated, updated.Outcome);
        }

        public async Task<AgentRunJobDescriptor> AddActiveUnlinkedJobAsync(string jobId)
        {
            AgentRunJobDescriptor job = new(
                jobId, AgentRunJobKind.Run, AgentRunJobStatus.Queued,
                Scope.AgentId, Scope.SessionId, Thread.ThreadId, DateTimeOffset.UtcNow);
            AgentRunJobPayload payload = new(job.JobId, job.Kind,
                AgentProfile.CreateBasic(Scope.AgentId, "Execution test", "Execution test agent."),
                RunRequest: new AgentRunRequest(Scope.SessionId,
                    MultimodalMessageFactory.Text(MessageRole.User, "test"), Thread.ThreadId));
            Assert.True(await Jobs.CreateAsync(job, payload));
            AgentRunJobDescriptor leased = Assert.IsType<AgentRunJobDescriptor>(
                await Jobs.TryAcquireAsync(job.JobId, "other-owner", TimeSpan.FromMinutes(5),
                    DateTimeOffset.UtcNow));
            return leased;
        }

        public async Task<AgentExecutionResumePreflightResult> InspectAsync()
        {
            AgentExecutionSnapshot current = Assert.IsType<AgentExecutionSnapshot>(
                await Executions.GetAsync(Scope, ExecutionId));
            AgentExecutionPreflight preflight = new(Executions, Threads, Jobs, Approvals, Tools);
            return await preflight.InspectAsync(new(ExecutionId, current.Record.Version, Scope));
        }
    }
}
