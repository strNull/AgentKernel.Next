using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityApprovalTests
{
    [Fact]
    public async Task BudgetExhaustedAfterTwoApprovals_ExplicitNormalResumeStartsNewRunWithoutReplay()
    {
        await using Fixture f = await Fixture.CreateAsync(maxIterations: 8);
        // Eight action turns share one Run across two explicit approval activations.
        // No candidate/assessment turn is available before this Run's budget ends.
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest firstApproval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        await f.RecordDecisionAsync(firstApproval, ApprovalDecisionKind.Approved);
        f.Model.Enqueue(Step.LowTool, Step.LowTool, Step.HighTool);
        (_, AgentRunResult secondPending) = await f.ContinueApprovalAsync(
            firstApproval, ApprovalDecisionKind.Approved, "first-approval-continuation");
        ApprovalRequest secondApproval = Assert.IsType<ApprovalRequest>(secondPending.PendingApproval);
        Assert.NotEqual(firstApproval.ApprovalId, secondApproval.ApprovalId);
        await f.RecordDecisionAsync(secondApproval, ApprovalDecisionKind.Approved);
        f.Model.Enqueue(Step.LowTool, Step.LowTool, Step.LowTool, Step.LowTool);
        (_, AgentRunResult exhausted) = await f.ContinueApprovalAsync(
            secondApproval, ApprovalDecisionKind.Approved, "second-approval-continuation");

        Assert.Equal(GoalContinuityStopReason.BudgetExhausted, exhausted.GoalContinuity!.StopReason);
        Assert.Equal("continuity.iteration_budget_exhausted", exhausted.GoalContinuity.ReasonCode);
        Assert.Equal(0, exhausted.GoalContinuity.AssessmentsPerformed);
        Assert.False(exhausted.IsCompleted);
        WorkflowCheckpoint oldCheckpoint = Assert.IsType<WorkflowCheckpoint>(exhausted.Checkpoint);
        Assert.Equal(8, oldCheckpoint.Iteration);
        Assert.Equal(Enumerable.Range(0, 8), f.Model.Requests.Select(r => r.Iteration));
        Assert.Equal(8, f.Tool.Calls);
        AgentRunJobDescriptor oldJob = Assert.IsType<AgentRunJobDescriptor>(await f.Kernel.GetJobAsync(f.LastJobId!));
        Assert.Equal(AgentRunJobStatus.Failed, oldJob.Status);
        Assert.Null(oldJob.Error);
        Assert.Null(oldJob.LeaseUntilUtc);
        Assert.Null(oldJob.NextAttemptAtUtc);

        AgentExecutionSnapshot before = await f.CurrentAsync();
        RunExitReceipt oldExit = Assert.IsType<RunExitReceipt>(before.AcceptedExitReceipt);
        ExecutionAdmissionClaim oldAdmission = Assert.IsType<ExecutionAdmissionClaim>(before.Admission);
        Assert.Equal(ExecutionExitClassification.Returned, oldExit.Classification);
        Assert.Equal(ExecutionAdmissionPhase.Closed, oldAdmission.Phase);
        Assert.Equal(AgentExecutionLifecycleState.Active, before.Record.LifecycleState);
        string oldRunId = before.Start!.Plan.RunId;
        Assert.Equal(oldRunId, oldExit.RunId);
        Assert.Equal(2, before.Continuations.Count);
        Assert.All(before.Continuations, operation =>
        {
            Assert.Equal(ExecutionContinuationIntent.ApprovalContinuation, operation.Intent);
            Assert.Equal(oldRunId, operation.Plan.RunId);
        });
        string originalStart = JsonSerializer.Serialize(before.StartPayload);
        string oldCheckpointJson = JsonSerializer.Serialize(oldCheckpoint);
        IReadOnlyList<ToolExecutionState> oldTools = await f.ToolStatesAsync();
        Assert.Equal(8, oldTools.Count);
        string oldToolsJson = JsonSerializer.Serialize(oldTools.OrderBy(t => t.ExecutionId));
        Assert.All(oldTools, tool =>
        {
            Assert.Equal(oldRunId, tool.Preparation.RunId);
            Assert.Equal(ToolExecutionLifecycleState.Terminal, tool.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.OutcomeObserved, tool.EffectKnowledge);
        });
        Dictionary<string, string> oldApprovalClaims = new();
        Dictionary<string, string> oldApprovalDecisions = new();
        foreach (ApprovalRequest approval in new[] { firstApproval, secondApproval })
        {
            ApprovalContinuation claim = Assert.IsType<ApprovalContinuation>(
                await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
            Assert.Equal(ApprovalContinuationState.Applied, claim.State);
            oldApprovalClaims.Add(approval.ApprovalId, JsonSerializer.Serialize(claim));
            oldApprovalDecisions.Add(approval.ApprovalId,
                JsonSerializer.Serialize(await f.Kernel.GetApprovalResolutionAsync(approval.ApprovalId)));
        }
        Assert.Equal(3, (await f.JobsAsync()).Count);

        await f.ReopenAsync();
        Assert.Equal(8, f.Model.Requests.Count);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        Assert.Equal(oldCheckpointJson, JsonSerializer.Serialize(
            await f.Kernel.ThreadStateStore.GetCheckpointAsync(oldCheckpoint.CheckpointId)));
        const string explicitControl = "Continue the original goal; preserve all original constraints and do not repeat the completed adjustments.";
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        (AgentExecutionContinuationRequest normal, AgentRunResult returned) = await f.NormalAsync(
            "explicit-after-budget", explicitControl);

        Assert.Equal(GoalContinuityStopReason.NeedVerification, returned.GoalContinuity!.StopReason);
        Assert.False(returned.IsCompleted);
        Assert.Equal(new[] { 0, 1 }, f.Model.Requests.Skip(8).Select(r => r.Iteration));
        Assert.Equal(8, f.Agent.ExecutionPolicy.MaxToolIterations);
        Assert.Equal(8, f.Tool.Calls);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        ExecutionContinuationRecord operation = after.Continuations.Single(c => c.RequestId == normal.ContinuationRequestId);
        Assert.Equal(before.Record.AgentExecutionId, after.Record.AgentExecutionId);
        Assert.Equal(before.Record.GoalAnchorRef, after.Record.GoalAnchorRef);
        Assert.Equal(before.Record.PrimaryThreadId, after.Record.PrimaryThreadId);
        Assert.NotEqual(oldRunId, operation.Plan.RunId);
        Assert.NotEqual(oldAdmission.AdmissionId, operation.Plan.AdmissionId);
        Assert.NotEqual(oldAdmission.ActivationReceipt!.ActivationId, operation.Plan.ActivationId);
        Assert.Equal(oldExit.ExitReceiptId, operation.PredecessorExitReceiptId);
        Assert.Equal(originalStart, JsonSerializer.Serialize(after.StartPayload));
        Assert.All(before.ExitReceipts, receipt => Assert.Equal(JsonSerializer.Serialize(receipt),
            JsonSerializer.Serialize(after.ExitReceipts.Single(e => e.ExitReceiptId == receipt.ExitReceiptId))));
        Assert.Equal(oldCheckpointJson, JsonSerializer.Serialize(
            await f.Kernel.ThreadStateStore.GetCheckpointAsync(oldCheckpoint.CheckpointId)));
        Assert.Equal(oldToolsJson, JsonSerializer.Serialize((await f.ToolStatesAsync()).OrderBy(t => t.ExecutionId)));
        foreach (string approvalId in oldApprovalClaims.Keys)
        {
            Assert.Equal(oldApprovalClaims[approvalId], JsonSerializer.Serialize(await f.Kernel.GetApprovalContinuationAsync(approvalId)));
            Assert.Equal(oldApprovalDecisions[approvalId], JsonSerializer.Serialize(await f.Kernel.GetApprovalResolutionAsync(approvalId)));
        }

        GoalContinuityContextRequest[] normalInputs = f.Sources.Requests
            .Where(r => r.ActivationRequestId == normal.ContinuationRequestId).ToArray();
        Assert.NotEmpty(normalInputs);
        Assert.All(normalInputs, input =>
        {
            Assert.Equal(operation.Plan.RunId, input.RunId);
            Assert.Equal(before.Record.GoalAnchorRef, input.GoalAnchorRef);
            Assert.Equal(f.Start.RunRequest.UserMessage.MessageId, input.OriginalGoalMessage.MessageId);
            Assert.Equal(new[] { f.Start.StartRequestId, normal.ContinuationRequestId },
                input.ControlSources.Select(source => source.RequestId));
            Assert.Equal(new[] { f.Start.RunRequest.UserMessage.GetPrimaryText(), explicitControl },
                input.ControlSources.Select(source => source.UserMessage.GetPrimaryText()));
        });
        string newActionContext = string.Join("\n", f.Model.Requests.ElementAt(8).Messages.Select(m => m.GetPrimaryText()));
        Assert.Contains(f.Start.RunRequest.UserMessage.GetPrimaryText(), newActionContext);
        Assert.Contains(explicitControl, newActionContext);
        Assert.Equal(4, (await f.JobsAsync()).Count);
        string afterJson = JsonSerializer.Serialize(after);
        string submittedJobId = f.LastJobId!;
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(normal);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
        Assert.Equal(submittedJobId, retry.Job!.JobId);
        Assert.Equal(operation.Plan, retry.Request!.Plan);
        Assert.Equal(afterJson, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(10, f.Model.Requests.Count);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Equal(4, (await f.JobsAsync()).Count);
        Assert.Equal(oldToolsJson, JsonSerializer.Serialize((await f.ToolStatesAsync()).OrderBy(t => t.ExecutionId)));
        Assert.Equal(oldCheckpointJson, JsonSerializer.Serialize(
            await f.Kernel.ThreadStateStore.GetCheckpointAsync(oldCheckpoint.CheckpointId)));
        foreach (string approvalId in oldApprovalClaims.Keys)
        {
            Assert.Equal(oldApprovalClaims[approvalId], JsonSerializer.Serialize(await f.Kernel.GetApprovalContinuationAsync(approvalId)));
            Assert.Equal(oldApprovalDecisions[approvalId], JsonSerializer.Serialize(await f.Kernel.GetApprovalResolutionAsync(approvalId)));
        }
    }

    [Fact]
    public async Task AssessmentProgressAndPolicy_SurviveApprovalContinuationAndBackendReopen()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.Candidate, Step.AssessContinue, Step.HighTool);
        AgentRunResult pending = await f.StartAsync();
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(0, f.Tool.Calls);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        string startPayload = JsonSerializer.Serialize(before.StartPayload);

        await f.ReopenAsync();
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Approved);
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        (AgentExecutionContinuationRequest request, AgentRunResult result) = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(2, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(5, f.Model.Requests.Count);
        Assert.Equal(Enumerable.Range(0, 5), f.Model.Requests.Select(r => r.Iteration));
        Assert.Equal(1, f.Tool.Calls);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(startPayload, JsonSerializer.Serialize(after.StartPayload));
        Assert.Equal(new GoalContinuityOptions(2), after.StartPayload!.Payload.RunRequest!.Options!.GoalContinuity);
        Assert.Equal(ExecutionExitClassification.Returned, after.AcceptedExitReceipt!.Classification);
        Assert.Equal(AgentExecutionLifecycleState.Active, after.Record.LifecycleState);
        Assert.Equal(ApprovalContinuationState.Applied, (await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId))!.State);
        ToolExecutionState tool = Assert.Single(await f.ToolStatesAsync());
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, tool.EffectKnowledge);
        Assert.NotNull(tool.Preparation.ApprovalClaim);

        GoalContinuityContextRequest[] resumedInputs = f.Sources.Requests
            .Where(r => r.ActivationRequestId == request.ContinuationRequestId).ToArray();
        Assert.NotEmpty(resumedInputs);
        Assert.All(resumedInputs, input =>
        {
            Assert.Equal(ExecutionActivationKind.ApprovalResume, input.ActivationKind);
            Assert.Null(input.ActivationUserMessage);
            GoalContinuityControlSource original = Assert.Single(input.ControlSources);
            Assert.Equal(f.Start.StartRequestId, original.RequestId);
            Assert.Equal(f.Start.RunRequest.UserMessage.MessageId, original.UserMessage.MessageId);
        });

        int calls = f.Model.Requests.Count;
        string snapshot = JsonSerializer.Serialize(after);
        await f.ReopenAsync();
        AgentRunResult persisted = Assert.IsType<AgentRunResult>(await f.Kernel.GetJobResultAsync(f.LastJobId!));
        Assert.Equal(result.GoalContinuity.StopReason, persisted.GoalContinuity!.StopReason);
        Assert.Equal(2, persisted.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        Assert.Equal(snapshot, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(calls, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(2, (await f.JobsAsync()).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NormalThenApproval_UsesCausalAdmissionsAndAllOriginalUserControls(int normalCount)
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        await f.StartAsync();
        List<AgentExecutionContinuationRequest> normals = [];
        AgentRunResult? waiting = null;
        for (int index = 0; index < normalCount; index++)
        {
            bool last = index == normalCount - 1;
            f.Model.Enqueue(last ? [Step.HighTool] : [Step.Candidate, Step.AssessReturn]);
            (AgentExecutionContinuationRequest request, AgentRunResult result) = await f.NormalAsync(
                "normal-" + index, "Retain constraint " + index + ": report observations without inventing missing values.");
            normals.Add(request);
            waiting = result;
        }
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(waiting!.PendingApproval);
        AgentExecutionSnapshot awaiting = await f.CurrentAsync();
        string latestNormalRun = awaiting.AcceptedExitReceipt!.RunId;
        string latestNormalAdmission = awaiting.AcceptedExitReceipt.AdmissionId;
        await f.ReopenAsync();
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Approved);
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        (AgentExecutionContinuationRequest approvalRequest, AgentRunResult completed) =
            await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);

        Assert.Equal(GoalContinuityStopReason.NeedVerification, completed.GoalContinuity!.StopReason);
        Assert.Equal(1, f.Tool.Calls);
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        ExecutionContinuationRecord operation = snapshot.Continuations.Single(c => c.RequestId == approvalRequest.ContinuationRequestId);
        Assert.NotEqual(latestNormalAdmission, operation.Plan.AdmissionId);
        // Approval resumes can share their source RunId; the request identity must not be inferred from it.
        Assert.Equal(latestNormalRun, operation.Plan.RunId);
        GoalContinuityContextRequest[] inputs = f.Sources.Requests
            .Where(r => r.ActivationRequestId == approvalRequest.ContinuationRequestId).ToArray();
        Assert.NotEmpty(inputs);
        foreach (GoalContinuityContextRequest input in inputs)
        {
            Assert.Equal(operation.Plan.RunId, input.RunId);
            Assert.Equal(ExecutionActivationKind.ApprovalResume, input.ActivationKind);
            Assert.Null(input.ActivationUserMessage);
            Assert.Equal(f.Start.RunRequest.UserMessage.MessageId, input.OriginalGoalMessage.MessageId);
            Assert.Equal(new[] { f.Start.StartRequestId }.Concat(normals.Select(n => n.ContinuationRequestId)),
                input.ControlSources.Select(source => source.RequestId));
            Assert.Equal(new[] { f.Start.RunRequest.UserMessage.GetPrimaryText() }
                    .Concat(normals.Select(n => n.RunRequest!.UserMessage.GetPrimaryText())),
                input.ControlSources.Select(source => source.UserMessage.GetPrimaryText()));
            Assert.DoesNotContain(input.ControlSources, source => source.RequestId == approvalRequest.ContinuationRequestId);
        }
        Assert.Equal(normalCount + 2, (await f.JobsAsync()).Count);
        Assert.Null(snapshot.Terminalization);
    }

    [Fact]
    public async Task RejectedApproval_DoesNotExecuteClaimOrPersistRawToolResult()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        await f.ReopenAsync();
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Rejected);
        (_, AgentRunResult result) = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Rejected);

        Assert.Equal(GoalContinuityStopReason.NeedHumanInput, result.GoalContinuity!.StopReason);
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Null(await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100),
            message => message.Role == MessageRole.Tool);
        Assert.Equal(ApprovalDecisionKind.Rejected, (await f.Kernel.GetApprovalResolutionAsync(approval.ApprovalId))!.Decision);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    [Theory]
    [InlineData(SourceAvailability.Missing)]
    [InlineData(SourceAvailability.Throw)]
    [InlineData(SourceAvailability.Unregistered)]
    public async Task UnavailableContext_BlocksBeforeApprovedToolOrContinuationClaim(SourceAvailability availability)
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        await f.ReopenAsync(registerProvider: availability != SourceAvailability.Unregistered);
        f.Sources.Availability = availability;
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Approved);
        (_, AgentRunResult result) = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);

        Assert.Equal(GoalContinuityStopReason.SourceUnavailable, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Null(await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100),
            message => message.Role == MessageRole.Tool);
        Assert.Equal(ApprovalDecisionKind.Approved, (await f.Kernel.GetApprovalResolutionAsync(approval.ApprovalId))!.Decision);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalResume_InheritsStartPolicy_AndChangedPolicyConflictsWithoutWork(bool explicitSamePolicy)
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        await f.StartAsync();
        await f.ReopenAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationRequest changed = f.NormalRequest(before, "changed-policy", "Continue under original constraints.",
            new AgentRunOptions { GoalContinuity = new(1) });
        string unchanged = JsonSerializer.Serialize(before);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict,
            (await f.Kernel.ContinueAgentExecutionAsync(changed)).Disposition);
        Assert.Equal(unchanged, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Requests.Count);

        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        (AgentExecutionContinuationRequest request, AgentRunResult result) = await f.NormalAsync(
            "inherited-policy", "Continue while preserving the original goal.",
            explicitSamePolicy ? new AgentRunOptions { GoalContinuity = new(2) } : null);
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        ExecutionContinuationPayload payload = after.ContinuationPayloads.Single(p => p.RequestId == request.ContinuationRequestId);
        Assert.Equal(new GoalContinuityOptions(2), payload.Payload.RunRequest!.Options!.GoalContinuity);
        AgentRunJobPayload jobPayload = Assert.IsType<AgentRunJobPayload>(await ((IAgentRunJobStore)f.Store).GetPayloadAsync(f.LastJobId!));
        Assert.Equal(new GoalContinuityOptions(2), jobPayload.RunRequest!.Options!.GoalContinuity);
        Assert.Equal(4, f.Model.Requests.Count);
        Assert.Equal(0, f.Tool.Calls);
        Assert.All(f.Sources.Requests.Where(r => r.ActivationRequestId == request.ContinuationRequestId),
            r => Assert.Equal(request.RunRequest!.UserMessage.MessageId, r.ActivationUserMessage!.MessageId));
    }

    [Fact]
    public async Task MissingStartRead_WithSealedApprovalProgress_CannotDowngradeIntoLegacyExecution()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        string? progress = approval.Checkpoint.Metadata?.GetValueOrDefault("kernel.goal-continuity.progress.v1");
        Assert.False(string.IsNullOrWhiteSpace(progress));
        string originalSource = JsonSerializer.Serialize((await f.CurrentAsync()).StartPayload);
        await f.ReopenAsync();
        await f.RecordDecisionAsync(approval, ApprovalDecisionKind.Approved);

        // Only runtime reads lose the complete Start pair. Admission, Job and all
        // writes continue through the real backend; the durable source is untouched.
        MissingStartReads reads = new((IAgentExecutionBoundaryStore)f.Store);
        Assert.IsType<DefaultAgentWorkflowRuntime>(f.Kernel.Runtime).ConfigureExecutionBoundaryStore(reads);
        int sourceReads = f.Sources.Requests.Count;
        (_, AgentRunResult result) = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);

        Assert.Contains(result.GoalContinuity!.StopReason,
            new[] { GoalContinuityStopReason.SourceUnavailable, GoalContinuityStopReason.SourceConflict });
        Assert.False(result.IsCompleted);
        Assert.True(reads.MaskedReads > 0);
        Assert.Equal(sourceReads, f.Sources.Requests.Count);
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Null(await f.Kernel.GetApprovalContinuationAsync(approval.ApprovalId));
        Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100),
            message => message.Role == MessageRole.Tool);
        AgentExecutionSnapshot durable = await f.CurrentAsync();
        Assert.NotNull(durable.Start);
        Assert.Equal(originalSource, JsonSerializer.Serialize(durable.StartPayload));
        Assert.Equal(progress, (await f.Kernel.ApprovalStore.GetAsync(approval.ApprovalId))!
            .Checkpoint.Metadata!.GetValueOrDefault("kernel.goal-continuity.progress.v1"));
    }

    public enum SourceAvailability { Available, Missing, Throw, Unregistered }
    private enum Step { Candidate, AssessContinue, AssessReturn, HighTool, LowTool }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("continuity-approval-session", "continuity-approval-agent");
        internal const string ThreadId = "continuity-approval-thread";
        internal const string ExecutionId = "continuity-approval-execution";
        internal const string HighToolId = "records.adjust";
        internal const string LowToolId = "records.inspect";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-continuity-approval-" + Guid.NewGuid().ToString("N"));
        public FileSystemAgentStore Store { get; private set; } = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; private set; } = AgentProfile.CreateBasic(Scope.AgentId, "Approval agent", "Follow the goal and its user constraints.",
            new(MaxToolIterations: 10));
        public SourceAdapter Sources { get; private set; } = null!;
        public ScriptedProvider Model { get; private set; } = null!;
        public CountingTool Tool { get; } = new();
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public string? LastJobId { get; private set; }

        public static async Task<Fixture> CreateAsync(int maxIterations = 10)
        {
            Fixture f = new();
            f.Agent = f.Agent with { ExecutionPolicy = f.Agent.ExecutionPolicy with { MaxToolIterations = maxIterations } };
            f.Sources = new(() => f.Store);
            f.Model = new(() => f.Store);
            await f.OpenAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "goal-anchor", ThreadId))).Outcome);
            f.Start = new(Scope, ExecutionId, "original-start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User,
                        "Inspect the records, apply the explicitly approved adjustment and report observed results."),
                    ThreadId, Options: new AgentRunOptions { GoalContinuity = new(2) }));
            return f;
        }

        private async Task OpenAsync(bool registerProvider = true)
        {
            Store = new FileSystemAgentStore(_root);
            AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model)
                .WithToolExecutor(Tool).WithToolCatalog(new StaticToolCatalog([
                    new ToolDefinition(HighToolId, "Adjust", "An isolated approval-required external operation", ToolRiskLevel.High),
                    new ToolDefinition(LowToolId, "Inspect", "An isolated low-risk observation", ToolRiskLevel.Low)]));
            if (registerProvider) builder.WithGoalContinuityContextProvider(Sources);
            Kernel = await builder.BuildAsync();
        }

        public async Task ReopenAsync(bool registerProvider = true)
        {
            await Kernel.DisposeAsync();
            await OpenAsync(registerProvider);
        }

        public async Task<AgentRunResult> StartAsync()
        {
            AgentExecutionStartResult submitted = await Kernel.StartAgentExecutionAsync(Start);
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(",", submitted.Issues));
            return await WaitAsync(submitted.Job!.JobId);
        }

        public AgentExecutionContinuationRequest NormalRequest(AgentExecutionSnapshot before, string id, string text, AgentRunOptions? options = null) =>
            new(Scope, ExecutionId, id, before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId,
                ExecutionContinuationIntent.NormalResume, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, text), ThreadId, Options: options));

        public async Task<(AgentExecutionContinuationRequest, AgentRunResult)> NormalAsync(string id, string text, AgentRunOptions? options = null)
        {
            AgentExecutionContinuationRequest request = NormalRequest(await CurrentAsync(), id, text, options);
            AgentExecutionContinuationResult submitted = await Kernel.ContinueAgentExecutionAsync(request);
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, string.Join(",", submitted.Issues));
            return (request, await WaitAsync(submitted.Job!.JobId));
        }

        public async Task RecordDecisionAsync(ApprovalRequest approval, ApprovalDecisionKind decision)
        {
            Dictionary<string, string> metadata = new(approval.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.FromDecision(decision),
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded,
                (await Kernel.ApprovalStore.TryRecordDecisionAsync(approval,
                    new(approval.ApprovalId, decision, DateTimeOffset.UtcNow,
                        Code: ApprovalResolutionCodes.FromDecision(decision), Metadata: metadata))).Outcome);
        }

        public async Task<(AgentExecutionContinuationRequest, AgentRunResult)> ContinueApprovalAsync(
            ApprovalRequest approval, ApprovalDecisionKind decision, string requestId = "approval-continuation")
        {
            AgentExecutionSnapshot before = await CurrentAsync();
            AgentExecutionContinuationRequest request = new(Scope, ExecutionId, requestId,
                before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId,
                ExecutionContinuationIntent.ApprovalContinuation, Agent,
                ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, decision));
            Assert.Null(request.ApprovalRequest!.UserMessage);
            AgentExecutionContinuationResult submitted = await Kernel.ContinueAgentExecutionAsync(request);
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
                submitted.Disposition + ": " + string.Join(",", submitted.Issues));
            return (request, await WaitAsync(submitted.Job!.JobId));
        }

        private async Task<AgentRunResult> WaitAsync(string jobId)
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

        public Task<IReadOnlyList<ToolExecutionState>> ToolStatesAsync() =>
            ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));

        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() =>
            ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));

        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    /// <summary>Projects exact persisted Start/NormalResume messages, not an outcome verdict.</summary>
    private sealed class SourceAdapter(Func<FileSystemAgentStore> store) : IGoalContinuityContextProvider
    {
        public SourceAvailability Availability { get; set; }
        public ConcurrentQueue<GoalContinuityContextRequest> Requests { get; } = new();

        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            if (Availability == SourceAvailability.Missing) return null;
            if (Availability == SourceAvailability.Throw) throw new IOException("Original user source is temporarily unreadable");
            AgentExecutionSnapshot? snapshot = await ((IAgentExecutionStore)store()).GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (snapshot?.Start is not { } start || snapshot.StartPayload?.Payload.RunRequest is not { } original ||
                original.UserMessage.MessageId != request.OriginalGoalMessage.MessageId || request.ControlSources.Count == 0) return null;
            foreach (GoalContinuityControlSource control in request.ControlSources)
            {
                MultimodalMessage? source = control.RequestId == start.RequestId ? original.UserMessage :
                    snapshot.ContinuationPayloads.SingleOrDefault(p => p.RequestId == control.RequestId)?.Payload.RunRequest?.UserMessage;
                if (source is null || source.MessageId != control.UserMessage.MessageId || source.GetPrimaryText() != control.UserMessage.GetPrimaryText())
                    return null;
            }
            string revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(request.ControlSources))));
            return new(request.AgentExecutionId, request.GoalAnchorRef, original.UserMessage.MessageId, start.Fingerprint,
                request.ControlSources[^1].UserMessage.MessageId, revision, original.UserMessage.GetPrimaryText(),
                request.ControlSources.Select(source => source.UserMessage.GetPrimaryText()).ToArray());
        }
    }

    private sealed class ScriptedProvider(Func<FileSystemAgentStore> store) : IModelClient
    {
        private readonly ConcurrentQueue<Step> _steps = new();
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public void Enqueue(params Step[] steps) { foreach (Step step in steps) _steps.Enqueue(step); }

        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            Assert.True(_steps.TryDequeue(out Step next), "Unexpected extra provider call");
            Assert.NotNull(AgentExecutionWorkContext.Current);
            bool assessment = request.ResponseFormat?.Name == "goal_continuity_assessment_v1";
            Assert.Equal(next is Step.AssessContinue or Step.AssessReturn, assessment);
            if (assessment)
            {
                Assert.Empty(request.AvailableTools);
                AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(await ((IAgentExecutionStore)store())
                    .GetAsync(Fixture.Scope, Fixture.ExecutionId, cancellationToken));
                IReadOnlyList<ToolExecutionState> tools = await ((IToolExecutionStateStore)store()).QueryToolExecutionStatesAsync(
                    new(Fixture.Scope.SessionId, Fixture.ThreadId, Fixture.Scope.AgentId), cancellationToken);
                AgentExecutionReferences references = ExecutionBoundaryRules.Union(snapshot.References,
                    snapshot.Admission!.Boundary!.RuntimeReferences);
                Assert.All(tools, tool => Assert.Contains(tool.ExecutionId, references.ToolExecutionIds));
                return Text(JsonSerializer.Serialize(new
                {
                    recommendation = next == Step.AssessContinue ? "continue" : "return",
                    toolExecutionIds = tools.Select(tool => tool.ExecutionId).ToArray(),
                    nextStep = next == Step.AssessContinue ? "Request the permitted adjustment using the original approval policy." : "",
                    reasonCode = next == Step.AssessContinue ? "goal.adjustment_pending" : "goal.observations_collected"
                }));
            }
            if (next is Step.HighTool or Step.LowTool)
            {
                ToolCall call = new((next == Step.HighTool ? "adjust-call-" : "inspect-call-") + Requests.Count,
                    next == Step.HighTool ? Fixture.HighToolId : Fixture.LowToolId, "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
            }
            return Text("The model proposes returning the current observations.");
        }

        private static ModelCompletionResponse Text(string value) =>
            new(MultimodalMessageFactory.Text(MessageRole.Assistant, value), []);
    }

    private sealed class CountingTool : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "The authorized adjustment was observed."));
        }
    }

    /// <summary>Injects read unavailability only; all mutations retain the real store's CAS and fencing.</summary>
    private sealed class MissingStartReads(IAgentExecutionBoundaryStore inner) : IAgentExecutionBoundaryStore
    {
        private int _maskedReads;
        public int MaskedReads => Volatile.Read(ref _maskedReads);

        public async Task<AgentExecutionSnapshot?> GetAsync(AgentExecutionScope scope, string agentExecutionId,
            CancellationToken cancellationToken = default)
        {
            AgentExecutionSnapshot? snapshot = await inner.GetAsync(scope, agentExecutionId, cancellationToken);
            if (snapshot is null) return null;
            Interlocked.Increment(ref _maskedReads);
            return snapshot with { Start = null, StartPayload = null };
        }

        public Task<AgentExecutionWriteResult> CreateAsync(AgentExecutionCreateRequest request,
            CancellationToken cancellationToken = default) => inner.CreateAsync(request, cancellationToken);
        public Task<AgentExecutionWriteResult> UpdateCasAsync(AgentExecutionUpdateRequest request,
            CancellationToken cancellationToken = default) => inner.UpdateCasAsync(request, cancellationToken);
        public Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(AgentExecutionScope scope,
            AgentExecutionCorrelation correlation, int take = 100, CancellationToken cancellationToken = default) =>
            inner.ListByCorrelationAsync(scope, correlation, take, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> TryReserveAdmissionAsync(ExecutionAdmissionReserveRequest request,
            CancellationToken cancellationToken = default) => inner.TryReserveAdmissionAsync(request, cancellationToken);
        public Task<ExecutionAdmissionClaim?> GetAdmissionAsync(AgentExecutionScope scope, string agentExecutionId,
            CancellationToken cancellationToken = default) => inner.GetAdmissionAsync(scope, agentExecutionId, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> UpdateAdmissionPhaseAsync(ExecutionAdmissionPhaseUpdateRequest request,
            CancellationToken cancellationToken = default) => inner.UpdateAdmissionPhaseAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> TryMarkAdmissionReadyAsync(ExecutionAdmissionReadyRequest request,
            CancellationToken cancellationToken = default) => inner.TryMarkAdmissionReadyAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> TryActivateAdmissionAsync(ExecutionAdmissionActivationRequest request,
            CancellationToken cancellationToken = default) => inner.TryActivateAdmissionAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> TryEnterActivatedAdmissionAsync(ExecutionActivationEntryRequest request,
            CancellationToken cancellationToken = default) => inner.TryEnterActivatedAdmissionAsync(request, cancellationToken);
        public Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId,
            CancellationToken cancellationToken = default) => inner.FindExecutionByThreadAsync(scope, threadId, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> BeginHandoffAsync(ExecutionHandoffBeginRequest request,
            CancellationToken cancellationToken = default) => inner.BeginHandoffAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> CommitBoundaryAsync(ExecutionBoundaryCommitRequest request,
            CancellationToken cancellationToken = default) => inner.CommitBoundaryAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> AcceptHandoffAsync(ExecutionHandoffAcceptRequest request,
            CancellationToken cancellationToken = default) => inner.AcceptHandoffAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> TryDispatchWorkAsync(ExecutionWorkDispatchRequest request, Action dispatch,
            CancellationToken cancellationToken = default) => inner.TryDispatchWorkAsync(request, dispatch, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> SettleWorkAsync(ExecutionWorkSettleRequest request,
            CancellationToken cancellationToken = default) => inner.SettleWorkAsync(request, cancellationToken);
        public Task<ExecutionAdmissionWriteResult> RegisterAuthorityReferencesAsync(ExecutionAuthorityRegistrationRequest request,
            CancellationToken cancellationToken = default) => inner.RegisterAuthorityReferencesAsync(request, cancellationToken);
    }
}
