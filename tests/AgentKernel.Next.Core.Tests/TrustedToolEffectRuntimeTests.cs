using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Only provider/tool boundaries are scripted. Original managed authorities and the assessor remain real.</summary>
public sealed class TrustedToolEffectRuntimeTests
{
    [Fact]
    public async Task RegisteredLeafThroughGuard_PreservesFailedOutcomeAndClaim_WithoutClaimingGoalSuccess()
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.Report);
        AgentRunResult result = await f.StartAsync();
        ToolExecutionState tool = Assert.Single(await f.ToolsAsync());

        AssertAcceptedReport(tool);
        Assert.False(tool.Result!.Success);
        Assert.Equal(Leaf.OriginalCode, tool.Result.Code);
        Assert.Equal(Leaf.OriginalError, tool.Result.Error);
        Assert.Equal(Leaf.OriginalOutput, tool.Result.Output);
        Assert.Equal(1, f.Leaf.Calls);
        Assert.True(Assert.Single(f.Leaf.BoundaryAvailable));
        Assert.Equal(1, f.Guard.Calls);
        Assert.False(f.Guard.ReceivedEffectBoundary);
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(tool.ExecutionId, Assert.Single(result.GoalContinuity.LastAssessment!.ToolExecutionIds));
        ModelCompletionRequest assessment = Assert.Single(f.Model.Requests, IsAssessment);
        Assert.Contains("KnownEffectNotStarted", string.Join("\n", assessment.Messages.Select(message => message.GetPrimaryText())));
        await f.AssertSafeReturnAsync(expectedJobs: 1);
        await f.AssertStartRetryDoesNotReplayAsync();

        // Reopen the actual backend, rather than proving only an in-memory result.
        IToolExecutionStateStore reopened = new FileSystemAgentStore(f.Root);
        ToolExecutionState persisted = Assert.Single(await reopened.QueryToolExecutionStatesAsync(Fixture.ToolQuery));
        Assert.Equal(JsonSerializer.Serialize(tool), JsonSerializer.Serialize(persisted));
        Assert.Null(persisted.Result!.EffectNotStartedReport);
        AssertAcceptedReport(persisted);
    }

    [Theory]
    [InlineData(Behavior.Unregistered)]
    [InlineData(Behavior.WrongInstance)]
    [InlineData(Behavior.WrongToolId)]
    [InlineData(Behavior.TextAndMetadataOnly)]
    [InlineData(Behavior.AlteredOutput)]
    [InlineData(Behavior.AlteredSuccess)]
    [InlineData(Behavior.StrippedReportSuccess)]
    [InlineData(Behavior.Throw)]
    [InlineData(Behavior.Cancel)]
    [InlineData(Behavior.ReportThenThrow)]
    [InlineData(Behavior.ReportThenCancel)]
    public async Task MissingOrInvalidProof_RemainsUnknownAndNeverReplays(Behavior behavior)
    {
        await using Fixture f = await Fixture.CreateAsync(behavior);
        AgentRunResult result = await f.StartAsync();
        ToolExecutionState tool = Assert.Single(await f.ToolsAsync());

        AssertUnknown(tool);
        Assert.Equal(1, f.Leaf.Calls);
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Single(f.Model.Requests);
        Assert.DoesNotContain(f.Model.Requests, IsAssessment);
        if (behavior is Behavior.Unregistered or Behavior.WrongInstance or Behavior.WrongToolId)
            Assert.False(Assert.Single(f.Leaf.BoundaryAvailable));
        if (behavior == Behavior.TextAndMetadataOnly)
        {
            Assert.Contains("KnownEffectNotStarted", tool.Result!.Output);
            Assert.Equal("trusted-pre-effect-v1", tool.Result.Metadata!["untrusted.effect.schema"]);
        }
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, snapshot.Record.LifecycleState);
        Assert.Equal(ExecutionExitClassification.UnsettledEffect, snapshot.AcceptedExitReceipt!.Classification);
        Assert.Null(snapshot.Terminalization);
        Assert.Single(await f.JobsAsync());
        Assert.Single(snapshot.References.RunIds);
        await f.AssertStartRetryDoesNotReplayAsync();
    }

    [Theory]
    [InlineData(ToolExecutionFailureKind.Timeout)]
    [InlineData(ToolExecutionFailureKind.Cancelled)]
    [InlineData(ToolExecutionFailureKind.Exception)]
    [InlineData(ToolExecutionFailureKind.ProcessFailed)]
    [InlineData((ToolExecutionFailureKind)999)]
    public async Task UnsafeFailureKinds_CannotBePromotedByReport(ToolExecutionFailureKind failureKind)
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.Report, failureKind: failureKind);
        AgentRunResult result = await f.StartAsync();
        AssertUnknown(Assert.Single(await f.ToolsAsync()));
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.Equal(1, f.Leaf.Calls);
        Assert.Single(f.Model.Requests);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task CopiedProofFromEarlierInvocation_DoesNotTransferToAnotherToolExecution()
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.CopyOldReport);
        AgentRunResult result = await f.StartAsync();
        ToolExecutionState[] tools = (await f.ToolsAsync()).OrderBy(tool => tool.Preparation.ToolOrdinal).ToArray();

        Assert.Equal(2, tools.Length);
        AssertAcceptedReport(tools[0]);
        AssertUnknown(tools[1]);
        Assert.NotEqual(tools[0].ExecutionId, tools[1].ExecutionId);
        Assert.NotEqual(tools[0].StartClaimId, tools[1].StartClaimId);
        Assert.NotEqual(tools[0].Preparation.CallId, tools[1].Preparation.CallId);
        Assert.Equal(2, f.Leaf.Calls);
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.Single(f.Model.Requests);
        Assert.Single(await f.JobsAsync());
        await f.AssertStartRetryDoesNotReplayAsync();
    }

    [Fact]
    public async Task OrdinarySuccessfulTool_RemainsOutcomeObserved_AndIsNotGoalVerification()
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.Success);
        AgentRunResult result = await f.StartAsync();
        ToolExecutionState tool = Assert.Single(await f.ToolsAsync());

        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, tool.EffectKnowledge);
        Assert.True(tool.Result!.Success);
        Assert.Null(tool.EffectEvidence);
        Assert.NotNull(tool.StartClaimId);
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        await f.AssertSafeReturnAsync(expectedJobs: 1);
    }

    [Fact]
    public async Task ApprovedMixedBatch_AppliesOriginalClaim_AndSettlesFailedPreEffectAlongsideObservedTool()
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.Report, approvalBatch: true);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        Assert.Equal(0, f.Leaf.Calls);
        Assert.Empty(await f.ToolsAsync());
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Approved);
        (AgentExecutionContinuationRequest request, AgentRunResult result) =
            await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        ToolExecutionState[] tools = (await f.ToolsAsync()).ToArray();
        Assert.Equal(2, tools.Length);
        ToolExecutionState failed = Assert.Single(tools, tool => tool.Preparation.ToolId == Fixture.ToolId);
        AssertAcceptedReport(failed);
        Assert.Equal(Leaf.OriginalCode, failed.Result!.Code);
        Assert.Equal(ToolExecutionSourceKind.ApprovedContinuation, failed.Preparation.SourceKind);
        ApprovalContinuation claim = Assert.IsType<ApprovalContinuation>(await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
        Assert.Equal(ApprovalContinuationState.Applied, claim.State);
        Assert.Equal(claim.Identity, failed.Preparation.ApprovalClaim);
        ToolExecutionState observed = Assert.Single(tools, tool => tool.Preparation.ToolId == Fixture.ObservationToolId);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, observed.EffectKnowledge);
        Assert.True(observed.Result!.Success);
        Assert.DoesNotContain(tools, tool => tool.EffectKnowledge == ToolEffectKnowledge.Unknown);
        Assert.Equal(2, f.Leaf.Calls);
        Assert.Equal(3, f.Model.Requests.Count);
        IReadOnlyList<MultimodalMessage> history = await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100);
        Assert.Equal(new[] { "trusted-call-0", "trusted-call-1" },
            history.Where(message => message.Role == MessageRole.Tool).Select(message => message.ToolCallId));
        await f.AssertSafeReturnAsync(expectedJobs: 2);

        string authorities = JsonSerializer.Serialize(await f.CurrentAsync());
        string toolRows = JsonSerializer.Serialize(await f.ToolsAsync());
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.Equal(f.LastJobId, retry.Job!.JobId);
        Assert.Equal(authorities, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(toolRows, JsonSerializer.Serialize(await f.ToolsAsync()));
        Assert.Equal(2, f.Leaf.Calls);
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(2, (await f.JobsAsync()).Count);
    }

    [Fact]
    public async Task RejectedApproval_StillHasNoExecutorNoClaimAndNoRawToolCompletion()
    {
        await using Fixture f = await Fixture.CreateAsync(Behavior.Report, approvalOnly: true);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Rejected);
        (_, AgentRunResult result) = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Rejected);

        Assert.Equal(GoalContinuityStopReason.NeedHumanInput, result.GoalContinuity!.StopReason);
        Assert.Equal(0, f.Leaf.Calls);
        Assert.Equal(0, f.Guard.Calls);
        Assert.Empty(await f.ToolsAsync());
        Assert.Null(await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
        Assert.Single(f.Model.Requests);
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100),
            message => message.Role == MessageRole.Tool);
        Assert.Equal(ApprovalDecisionKind.Rejected, (await f.Kernel.GetApprovalResolutionAsync(approval.ApprovalId))!.Decision);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    [Fact]
    public async Task KnownPreEffectFailure_DoesNotTerminalizeGoal_WithoutSeparateTrustedHostVerdict()
    {
        // Reuse the original authority fixture and its exact Host-verdict request.
        // Both Kernel instances share its real FileSystem store; only this test's
        // producer route differs. No authority row is fabricated or rewritten.
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file", [TerminalizationFixture.LowToolId]);
        Leaf leaf = new(Behavior.Report, ToolExecutionFailureKind.InvalidArguments);
        TrustedToolEffectExecutor source = new(Fixture.SourceId, leaf);
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithRuntimeStore(f.Runtime)
            .WithModelClient(f.Model).WithToolExecutor(new Guard(source))
            .WithToolCatalog(new StaticToolCatalog([
                new(TerminalizationFixture.LowToolId, "Check admission", "Isolated producer precondition check", ToolRiskLevel.Low)]))
            .AddTrustedToolEffectSource(source, [TerminalizationFixture.LowToolId])
            .BuildAsync();
        AgentExecutionStartResult submitted = await kernel.StartAgentExecutionAsync(f.Start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition);
        await f.WaitForExitAsync(submitted.Job!.JobId);
        ToolExecutionState tool = Assert.Single(await f.Tools.QueryToolExecutionStatesAsync(
            new(TerminalizationFixture.Scope.SessionId, TerminalizationFixture.ThreadId, TerminalizationFixture.Scope.AgentId)));
        AssertAcceptedReport(tool);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.Active, before.Record.LifecycleState);
        Assert.Equal(ExecutionExitClassification.Returned, before.AcceptedExitReceipt!.Classification);
        Assert.Null(before.Terminalization);
        AgentExecutionTerminalizationRequest request = f.Request(before);

        AgentExecutionTerminalizationResult missingVerdict = await kernel.TerminalizeAgentExecutionAsync(request with { HostVerdict = null! });
        Assert.Equal(AgentExecutionTerminalizationDisposition.NeedVerification, missingVerdict.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        string authorities = await f.AuthoritiesAsync();
        AgentExecutionTerminalizationResult completed = await kernel.TerminalizeAgentExecutionAsync(request);
        Assert.True(completed.Disposition == AgentExecutionTerminalizationDisposition.Committed, string.Join(",", completed.Issues));
        Assert.Equal(AgentExecutionLifecycleState.Completed, (await f.CurrentAsync()).Record.LifecycleState);
        Assert.Equal(request.HostVerdict, (await f.CurrentAsync()).Terminalization!.Request.HostVerdict);
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(AgentExecutionTerminalizationDisposition.Idempotent,
            (await kernel.TerminalizeAgentExecutionAsync(request)).Disposition);
        Assert.Equal(1, leaf.Calls);
        Assert.Equal(2, f.Model.Calls);
        Assert.Single(await f.Jobs.QueryAsync(new(TerminalizationFixture.Scope.SessionId,
            TerminalizationFixture.ThreadId, TerminalizationFixture.Scope.AgentId)));
    }

    private static bool IsAssessment(ModelCompletionRequest request) =>
        request.ResponseFormat?.Name == "goal_continuity_assessment_v1";

    private static void AssertAcceptedReport(ToolExecutionState tool)
    {
        Assert.Equal(ToolExecutionLifecycleState.Terminal, tool.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, tool.EffectKnowledge);
        Assert.False(tool.Result!.Success);
        Assert.False(string.IsNullOrWhiteSpace(tool.StartClaimId));
        Assert.NotNull(tool.StartedAtUtc);
        Assert.NotNull(tool.CompletedAtUtc);
        ToolEffectNotStartedEvidence evidence = Assert.IsType<ToolEffectNotStartedEvidence>(tool.EffectEvidence);
        Assert.Equal(Fixture.SourceId, evidence.SourceId);
        Assert.Equal(tool.ExecutionId, evidence.ExecutionId);
        Assert.Equal(tool.StartClaimId, evidence.StartClaimId);
        Assert.Equal("trusted-pre-effect-v1", evidence.Schema);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(tool));
    }

    private static void AssertUnknown(ToolExecutionState tool)
    {
        Assert.Equal(ToolExecutionLifecycleState.Terminal, tool.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, tool.EffectKnowledge);
        Assert.False(tool.Result!.Success);
        Assert.NotNull(tool.StartClaimId);
        Assert.NotNull(tool.StartedAtUtc);
        Assert.Null(tool.EffectEvidence);
        Assert.Null(tool.Result.EffectNotStartedReport);
    }

    public enum Behavior
    {
        Report, Unregistered, WrongInstance, WrongToolId, TextAndMetadataOnly,
        AlteredOutput, AlteredSuccess, StrippedReportSuccess, Throw, Cancel, ReportThenThrow, ReportThenCancel,
        CopyOldReport, Success
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("trusted-effect-session", "trusted-effect-agent");
        internal const string ThreadId = "trusted-effect-thread";
        internal const string ExecutionId = "trusted-effect-execution";
        internal const string ToolId = "resource.admit";
        internal const string ObservationToolId = "resource.observe";
        internal const string SourceId = "trusted-resource-boundary";
        internal static ToolExecutionStateQuery ToolQuery => new(Scope.SessionId, ThreadId, Scope.AgentId);
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "trusted-tool-effect-" + Guid.NewGuid().ToString("N"));
        public FileSystemAgentStore Store { get; private set; } = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; private set; } = null!;
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public string LastJobId { get; private set; } = null!;
        public Leaf Leaf { get; private set; } = null!;
        public Guard Guard { get; private set; } = null!;
        public Provider Model { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(Behavior behavior, bool approvalBatch = false, bool approvalOnly = false,
            ToolExecutionFailureKind failureKind = ToolExecutionFailureKind.InvalidArguments)
        {
            Fixture f = new();
            f.Store = new FileSystemAgentStore(f.Root);
            f.Leaf = new Leaf(behavior, failureKind);
            TrustedToolEffectExecutor registered = new(SourceId, f.Leaf);
            TrustedToolEffectExecutor routed = behavior == Behavior.WrongInstance ? new(SourceId, f.Leaf) : registered;
            f.Guard = new Guard(routed);
            string[] batch = approvalBatch ? [ToolId, ObservationToolId] :
                behavior == Behavior.CopyOldReport ? [ToolId, ToolId] : [ToolId];
            f.Model = new Provider(f.Store, batch);
            AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(f.Store)
                .WithModelClient(f.Model).WithToolExecutor(f.Guard)
                .WithGoalContinuityContextProvider(new GoalSource(f.Store))
                .WithToolCatalog(new StaticToolCatalog([
                    new(ToolId, "Admit resource", "An isolated logical admission operation", approvalBatch || approvalOnly ? ToolRiskLevel.High : ToolRiskLevel.Low),
                    new(ObservationToolId, "Observe resource", "An isolated observation", ToolRiskLevel.Low)]));
            if (behavior != Behavior.Unregistered)
                builder.AddTrustedToolEffectSource(registered, behavior == Behavior.WrongToolId ? ["resource.other"] : [ToolId]);
            if (behavior is Behavior.AlteredOutput or Behavior.AlteredSuccess or Behavior.StrippedReportSuccess)
                builder.AddToolExecutionMiddleware(new AlterResultMiddleware(behavior));
            f.Kernel = await builder.BuildAsync();
            f.Agent = AgentProfile.CreateBasic(Scope.AgentId, "Trusted boundary test",
                "Follow the stated objective without inferring verified success from tool or model text.", new(MaxToolIterations: 6));
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "resource-admission-goal", ThreadId))).Outcome);
            AgentRunRequest run = new(Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "Check whether the resource can be admitted, and report the observed outcome."),
                ThreadId, Options: new AgentRunOptions { GoalContinuity = new() });
            f.Start = new(Scope, ExecutionId, "trusted-effect-start", 1, f.Agent, run);
            return f;
        }

        public async Task<AgentRunResult> StartAsync()
        {
            AgentExecutionStartResult started = await Kernel.StartAgentExecutionAsync(Start);
            Assert.True(started.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(",", started.Issues));
            return await WaitAsync(started.Job!.JobId);
        }

        public async Task<AgentRunResult> WaitAsync(string jobId)
        {
            LastJobId = jobId;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Kernel.GetJobAsync(jobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval)
                    return Assert.IsType<AgentRunResult>(await Kernel.GetJobResultAsync(jobId, timeout.Token));
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task<AgentExecutionSnapshot> CurrentAsync() =>
            Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
        public Task<IReadOnlyList<ToolExecutionState>> ToolsAsync() =>
            ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(ToolQuery);
        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() =>
            ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));

        public async Task RecordDecisionAsync(ApprovalRequest approval, ApprovalDecisionKind decision)
        {
            Dictionary<string, string> metadata = new(approval.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.FromDecision(decision),
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded,
                (await Kernel.ApprovalStore.TryRecordDecisionAsync(approval, new(approval.ApprovalId, decision,
                    DateTimeOffset.UtcNow, Code: ApprovalResolutionCodes.FromDecision(decision), Metadata: metadata))).Outcome);
        }

        public async Task<(AgentExecutionContinuationRequest, AgentRunResult)> ContinueApprovalAsync(
            ApprovalRequest approval, ApprovalDecisionKind decision)
        {
            AgentExecutionSnapshot before = await CurrentAsync();
            AgentExecutionContinuationRequest request = new(Scope, ExecutionId, "trusted-effect-approval",
                before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId,
                ExecutionContinuationIntent.ApprovalContinuation, Agent,
                ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, decision));
            AgentExecutionContinuationResult submitted = await Kernel.ContinueAgentExecutionAsync(request);
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(",", submitted.Issues));
            return (request, await WaitAsync(submitted.Job!.JobId));
        }

        public async Task AssertSafeReturnAsync(int expectedJobs)
        {
            AgentExecutionSnapshot snapshot = await CurrentAsync();
            Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
            Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
            Assert.Equal(ExecutionExitClassification.Returned, snapshot.AcceptedExitReceipt!.Classification);
            Assert.Null(snapshot.Terminalization);
            Assert.Single(snapshot.References.RunIds);
            Assert.All(snapshot.Admission.Boundary!.WorkItems, work => Assert.Equal(ExecutionWorkOutcome.Settled, work.Outcome));
            Assert.All(Model.RunIds, id => Assert.Equal(snapshot.Admission.RunId, id));
            Assert.Equal(expectedJobs, (await JobsAsync()).Count);
            Assert.All(await JobsAsync(), job => { Assert.Equal(1, job.Attempt); Assert.Null(job.LeaseUntilUtc); Assert.Null(job.NextAttemptAtUtc); });
        }

        public async Task AssertStartRetryDoesNotReplayAsync()
        {
            string before = JsonSerializer.Serialize(await CurrentAsync());
            string tools = JsonSerializer.Serialize(await ToolsAsync());
            int calls = Leaf.Calls, modelCalls = Model.Requests.Count;
            AgentExecutionStartResult retry = await Kernel.StartAgentExecutionAsync(Start);
            Assert.Equal(LastJobId, retry.Job!.JobId);
            Assert.Equal(before, JsonSerializer.Serialize(await CurrentAsync()));
            Assert.Equal(tools, JsonSerializer.Serialize(await ToolsAsync()));
            Assert.Equal(calls, Leaf.Calls);
            Assert.Equal(modelCalls, Model.Requests.Count);
            Assert.Single(await JobsAsync());
            foreach (ToolExecutionState tool in await ToolsAsync())
            {
                ToolExecutionStartResult blocked = await ((IToolExecutionStateStore)Store).TryStartAsync(
                    new(tool.ExecutionId, "new-start-claim-must-not-replay", DateTimeOffset.UtcNow));
                Assert.Equal(ToolExecutionStartOutcome.AlreadyTerminal, blocked.Outcome);
            }
            Assert.Equal(tools, JsonSerializer.Serialize(await ToolsAsync()));
        }

        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private sealed class Guard(IToolExecutor inner) : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool ReceivedEffectBoundary { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            ReceivedEffectBoundary |= context.EffectBoundary is not null;
            return inner.ExecuteAsync(call, context, cancellationToken);
        }
    }

    private sealed class Leaf(Behavior behavior, ToolExecutionFailureKind failureKind) : IToolExecutor
    {
        internal const string OriginalCode = "resource.precondition.unavailable";
        internal const string OriginalError = "Admission precondition was not satisfied.";
        internal const string OriginalOutput = "No admission was applied.";
        private int _calls;
        private ToolResult? _firstReport;
        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<bool> BoundaryAvailable { get; } = new();
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            int index = Interlocked.Increment(ref _calls);
            BoundaryAvailable.Enqueue(context.EffectBoundary is not null);
            if (behavior == Behavior.Throw) throw new InvalidOperationException("isolated producer failure");
            if (behavior == Behavior.Cancel) throw new OperationCanceledException("isolated producer cancellation", new CancellationToken(true));
            if (behavior == Behavior.Success || call.ToolId == Fixture.ObservationToolId)
                return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "Observed resource status."));
            // Intentionally do not pre-populate Kernel normalization timestamps or metadata.
            ToolResult failure = new(call.CallId, call.ToolId, false, OriginalOutput, OriginalError,
                FailureKind: failureKind, Code: OriginalCode);
            if (behavior == Behavior.TextAndMetadataOnly)
                return Task.FromResult(failure with { Output = "KnownEffectNotStarted; effects did not start; trusted-pre-effect-v1",
                    Metadata = new Dictionary<string, string> { ["untrusted.effect.schema"] = "trusted-pre-effect-v1",
                        ["effectKnowledge"] = "KnownEffectNotStarted", ["sourceId"] = Fixture.SourceId } });
            if (behavior == Behavior.CopyOldReport && index > 1)
                return Task.FromResult(failure with { EffectNotStartedReport = _firstReport!.EffectNotStartedReport });
            ToolResult reported = context.EffectBoundary?.ReportNotStarted(failure) ?? failure;
            _firstReport ??= reported;
            if (behavior == Behavior.ReportThenThrow) throw new InvalidOperationException("exception after reporting cannot prove no effect");
            if (behavior == Behavior.ReportThenCancel) throw new OperationCanceledException("cancelled after reporting", new CancellationToken(true));
            return Task.FromResult(reported);
        }
    }

    private sealed class AlterResultMiddleware(Behavior behavior) : IToolExecutionMiddleware
    {
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ToolResult result = await next(context, cancellationToken);
            if (behavior == Behavior.StrippedReportSuccess)
            {
                Assert.False(result.Success);
                Assert.NotNull(result.EffectNotStartedReport);
                return result with { EffectNotStartedReport = null, Success = true };
            }
            return behavior == Behavior.AlteredSuccess ? result with { Success = true } :
                result with { Output = "Middleware replaced the source result." };
        }
    }

    private sealed class GoalSource(FileSystemAgentStore store) : IGoalContinuityContextProvider
    {
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default)
        {
            AgentExecutionSnapshot? execution = await ((IAgentExecutionStore)store).GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (execution?.Start is not { } start || execution.StartPayload?.Payload.RunRequest is not { } source ||
                request.StartRequestId != start.RequestId || source.UserMessage.MessageId != request.OriginalGoalMessage.MessageId ||
                execution.Record.PrimaryThreadId != request.ThreadId) return null;
            return new(request.AgentExecutionId, request.GoalAnchorRef, source.UserMessage.MessageId, start.Fingerprint,
                source.UserMessage.MessageId, start.Fingerprint, source.UserMessage.GetPrimaryText(),
                ["Do not repeat a rejected or uncertain action. A returned model response is not goal verification."]);
        }
    }

    private sealed class Provider(FileSystemAgentStore store, string[] batch) : IModelClient
    {
        private bool _declared;
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ConcurrentQueue<string> RunIds { get; } = new();
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            RunIds.Enqueue(Assert.IsType<AgentExecutionWorkContext>(AgentExecutionWorkContext.Current).Fence.RunId);
            if (IsAssessment(request))
            {
                IReadOnlyList<ToolExecutionState> tools = await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(Fixture.ToolQuery, cancellationToken);
                string json = JsonSerializer.Serialize(new { recommendation = "return", toolExecutionIds = tools.Select(tool => tool.ExecutionId).ToArray(),
                    nextStep = "", reasonCode = "observations.returned" });
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, json), []);
            }
            if (!_declared)
            {
                _declared = true;
                ToolCall[] calls = batch.Select((tool, index) => new ToolCall("trusted-call-" + index, tool, "{}")).ToArray();
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls);
            }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "The operation returned; goal verification remains separate."), []);
        }
    }
}
