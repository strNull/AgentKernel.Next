using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Real aggregate, admission, Job, Approval, Runtime and FileSystem persistence; only external observations are scripted.</summary>
public sealed class ExecutionBudgetCoordinatorTests
{
    [Fact]
    public async Task ThreeEightIterationRuns_ChargeTwentyFour_WithoutSyntheticUsersOrReplay()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.EnqueueTools(8);
        AgentRunResult initial = await f.StartAsync();
        AssertBudgetExhausted(initial);
        AgentExecutionSnapshot first = await f.CurrentAsync();
        AgentRunJobDescriptor originalJob = Assert.Single(await f.JobsAsync());
        Assert.False(string.IsNullOrWhiteSpace(originalJob.OwnerId));
        Assert.True(originalJob.Attempt > 0);
        Assert.NotNull(originalJob.CompletedAtUtc);
        Assert.Null(originalJob.LeaseUntilUtc);
        Assert.Null(originalJob.NextAttemptAtUtc);
        Assert.True(await f.Kernel.ExecutionContinuationCoordinator!.IsBudgetBoundaryAsync(first, CancellationToken.None));
        string originalStart = JsonSerializer.Serialize(first.StartPayload);
        string originalTools = JsonSerializer.Serialize((await f.ToolStatesAsync()).OrderBy(t => t.ExecutionId));
        ExecutionBudgetAdvanceRequest advance = f.AdvanceRequest(first);

        f.Model.EnqueueTools(8);
        ExecutionBudgetAdvanceResult second = await f.Kernel.TryAdvanceBudgetSegmentAsync(advance);
        Assert.Equal(ExecutionBudgetAdvanceDisposition.JobSubmitted, second.Disposition);
        ExecutionBudgetAdvanceResult same = await f.Kernel.TryAdvanceBudgetSegmentAsync(advance);
        Assert.Equal(ExecutionBudgetAdvanceDisposition.JobSubmitted, same.Disposition);
        Assert.Equal(second.Job!.JobId, same.Job!.JobId);
        AssertBudgetExhausted(await f.WaitResultAsync(second.Job.JobId));
        Assert.Equal(originalTools, JsonSerializer.Serialize((await f.ToolStatesAsync())
            .Where(t => t.Preparation.RunId == first.Start!.Plan.RunId).OrderBy(t => t.ExecutionId)));

        f.Model.EnqueueTools(8);
        ExecutionBudgetAdvanceResult third = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(await f.CurrentAsync()));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.JobSubmitted, third.Disposition);
        AssertBudgetExhausted(await f.WaitResultAsync(third.Job!.JobId));

        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(3, final.IterationBudget!.Reservations.Count);
        Assert.Equal(24, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget));
        Assert.Equal(24, f.Model.Requests.Count);
        Assert.Equal(24, f.Tool.Calls);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        Assert.All(f.Model.Requests.GroupBy(r => r.RunId), run => Assert.Equal(Enumerable.Range(0, 8), run.Select(r => r.Iteration)));
        Assert.Equal(originalStart, JsonSerializer.Serialize(final.StartPayload));
        Assert.All(final.Continuations, operation => Assert.Equal(ExecutionContinuationIntent.BudgetSegment, operation.Intent));
        Assert.All(f.Sources.Contexts.Where(c => c.RunId != first.Start!.Plan.RunId), context =>
        {
            BudgetSegmentActivationProof proof = Assert.IsType<BudgetSegmentActivationProof>(context.BudgetSegment);
            Assert.Equal(context.RunId, proof.RunId);
            Assert.Null(context.ActivationUserMessage);
            Assert.Single(context.ControlSources);
            Assert.Equal(f.Start.RunRequest.UserMessage.MessageId, context.ControlSources[0].UserMessage.MessageId);
        });
        MultimodalMessage user = Assert.Single((await f.HistoryAsync()), m => m.Role == MessageRole.User);
        Assert.Equal(f.Start.RunRequest.UserMessage.MessageId, user.MessageId);
        int jobs = (await f.JobsAsync()).Count;
        Assert.Equal(ExecutionBudgetAdvanceDisposition.BudgetLimitReached,
            (await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(final))).Disposition);
        Assert.Equal(jobs, (await f.JobsAsync()).Count);
        Assert.Equal(24, f.Tool.Calls);
    }

    [Fact]
    public async Task ApprovalsKeepSameRunQuota_AndAutomaticRunProofSurvivesItsApprovalContinuation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest firstApproval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        Assert.Single((await f.CurrentAsync()).IterationBudget!.Reservations);
        f.Model.Enqueue(Step.LowTool, Step.LowTool, Step.HighTool);
        ApprovalRequest secondApproval = Assert.IsType<ApprovalRequest>(
            (await f.ApproveAsync(firstApproval, "approval-one")).PendingApproval);
        f.Model.EnqueueTools(4);
        AssertBudgetExhausted(await f.ApproveAsync(secondApproval, "approval-two"));
        AgentExecutionSnapshot first = await f.CurrentAsync();
        Assert.Single(first.IterationBudget!.Reservations);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(first.IterationBudget));
        Assert.Equal(8, f.Tool.Calls);
        Assert.All(first.Continuations, c => Assert.Equal(first.Start!.Plan.RunId, c.Plan.RunId));

        f.Model.Enqueue(Step.HighTool);
        ExecutionBudgetAdvanceResult advance = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(first));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.JobSubmitted, advance.Disposition);
        ApprovalRequest autoApproval = Assert.IsType<ApprovalRequest>((await f.WaitResultAsync(advance.Job!.JobId)).PendingApproval);
        string automaticRun = (await f.CurrentAsync()).Admission!.RunId;
        f.Model.EnqueueTools(7);
        AssertBudgetExhausted(await f.ApproveAsync(autoApproval, "automatic-run-approval"));
        AgentExecutionSnapshot final = await f.CurrentAsync();

        Assert.Equal(2, final.IterationBudget!.Reservations.Count);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget));
        Assert.Equal(16, f.Tool.Calls);
        ExecutionContinuationRecord approvalOperation = final.Continuations.Single(c => c.RequestId == "automatic-run-approval");
        BudgetSegmentActivationProof originalSegment = Assert.IsType<BudgetSegmentActivationProof>(advance.Segment);
        Assert.Equal(automaticRun, approvalOperation.Plan.RunId);
        GoalContinuityContextRequest[] resumed = f.Sources.Contexts
            .Where(c => c.ActivationRequestId == approvalOperation.RequestId).ToArray();
        Assert.NotEmpty(resumed);
        Assert.All(resumed, context =>
        {
            BudgetSegmentActivationProof proof = Assert.IsType<BudgetSegmentActivationProof>(context.BudgetSegment);
            Assert.Equal(originalSegment.SegmentRequestId, proof.SegmentRequestId);
            Assert.Equal(originalSegment.SourceAdmissionId, proof.SourceAdmissionId);
            Assert.Equal(approvalOperation.Plan.AdmissionId, proof.CurrentAdmissionId);
            Assert.Equal(approvalOperation.Plan.ActivationId, proof.CurrentActivationId);
            Assert.NotEqual(proof.SourceAdmissionId, proof.CurrentAdmissionId);
            Assert.Single(context.ControlSources);
        });
        Assert.Single((await f.HistoryAsync()), m => m.Role == MessageRole.User);
        Assert.All(f.Model.Requests.GroupBy(r => r.RunId), run => Assert.Equal(Enumerable.Range(0, 8), run.Select(r => r.Iteration)));
    }

    [Fact]
    public async Task ExplicitNormalResumeChargesQuota_AndAdvancesOnlyTheRealControlBinding()
    {
        await using Fixture f = await Fixture.CreateAsync(total: 16);
        f.Model.EnqueueTools(8);
        await f.StartAsync();
        AgentExecutionSnapshot first = await f.CurrentAsync();
        f.Model.EnqueueTools(8);
        AgentExecutionContinuationRequest request = f.NormalRequest(first, "explicit-control", "Continue under the original constraints; inspect the next record.");
        AgentExecutionContinuationResult resumed = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.True(resumed.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            resumed.Disposition + ": " + string.Join(",", resumed.Issues));
        AssertBudgetExhausted(await f.WaitResultAsync(resumed.Job!.JobId));
        AgentExecutionSnapshot final = await f.CurrentAsync();

        Assert.Equal(2, final.IterationBudget!.Reservations.Count);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget));
        Assert.Equal(first.IterationBudget!.Environment, final.IterationBudget.Environment);
        ExecutionRunBudgetReservation explicitRun = final.IterationBudget.Reservations[1];
        Assert.Equal(ExecutionBudgetActivationOrigin.ExplicitNormalResume, explicitRun.SourceKind);
        Assert.Equal(request.ContinuationRequestId, explicitRun.RealControl.SourceRequestId);
        Assert.NotEqual(first.IterationBudget.Reservations[0].RealControl, explicitRun.RealControl);
        Assert.Equal(2, (await f.HistoryAsync()).Count(m => m.Role == MessageRole.User));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.BudgetLimitReached,
            (await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(final))).Disposition);
        AgentExecutionContinuationResult denied = await f.Kernel.ContinueAgentExecutionAsync(
            f.NormalRequest(final, "over-quota", "Continue again."));
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, denied.Disposition);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
    }

    [Fact]
    public async Task LegacyOptOut_RemainsUnenrolled_AndNeverReadsBudgetAuthorization()
    {
        await using Fixture f = await Fixture.CreateAsync(enrolled: false);
        f.Model.EnqueueTools(8);
        AssertBudgetExhausted(await f.StartAsync());
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.Null(snapshot.IterationBudget);
        Assert.Equal(0, f.Sources.AuthorizationReads);
        Assert.Equal(ExecutionBudgetAdvanceDisposition.NotOptedIn,
            (await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(snapshot))).Disposition);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task FreshAuthorizationRevokedDuringModelCall_BlocksToolBeforePreparation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.LowTool);
        f.Model.BeforeResponse = () => f.Sources.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition);
        AgentRunJobDescriptor failed = await f.WaitJobAsync(submitted.Job!.JobId);

        Assert.Equal(AgentRunJobStatus.Failed, failed.Status);
        Assert.NotNull(failed.Error);
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.DoesNotContain(await f.HistoryAsync(), m => m.ToolCalls is { Count: > 0 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnrolledRuntimeWithoutBudgetAuthority_RejectsBeforeModelAndToolDispatch(bool boundaryOnlyStore)
    {
        await using Fixture f = await Fixture.CreateAsync();
        bool activated = false;
        f.Kernel.ExecutionStartCoordinator!.Observer = stage =>
        {
            if (stage == ExecutionContinuationStage.Activated)
            {
                activated = true;
                throw new IOException("Stop before creating any delivery Job.");
            }
            return Task.CompletedTask;
        };
        await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.True(activated);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(current.Admission?.ActivationReceipt);
        DefaultAgentWorkflowRuntime runtime = Assert.IsType<DefaultAgentWorkflowRuntime>(f.Kernel.Runtime);
        if (boundaryOnlyStore)
        {
            IAgentExecutionBoundaryStore view = System.Reflection.DispatchProxy.Create<IAgentExecutionBoundaryStore, BoundaryStoreView>();
            ((BoundaryStoreView)view).Inner = f.Store;
            Assert.False(view is IAgentExecutionIterationBudgetStore);
            runtime.ConfigureExecutionBoundaryStore(view);
        }
        runtime.ConfigureExecutionBudgetAuthority(null);
        f.Model.Enqueue(Step.LowTool);
        AgentRunRequest request = f.Start.RunRequest with
        {
            Options = f.Start.RunRequest.Options! with
            {
                RunId = receipt.RunId,
                ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt) with { StartRequestId = f.Start.StartRequestId }
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(f.Agent, request));

        Assert.Empty(await f.JobsAsync());
        Assert.Empty(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.NotNull((await f.CurrentAsync()).IterationBudget);
    }

    [Fact]
    public async Task RepeatedExternalObservation_StopsAtNoProgressWithoutAnotherJob()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Tool.RepeatObservation = true;
        f.Model.EnqueueTools(8);
        await f.StartAsync();
        f.Model.EnqueueTools(8);
        ExecutionBudgetAdvanceResult second = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(await f.CurrentAsync()));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.JobSubmitted, second.Disposition);
        await f.WaitResultAsync(second.Job!.JobId);
        Assert.Equal(ExecutionBudgetAdvanceDisposition.NoProgress,
            (await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(await f.CurrentAsync()))).Disposition);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    [InlineData((int)ExecutionContinuationStage.Submitting)]
    [InlineData((int)ExecutionContinuationStage.JobSubmitted)]
    public async Task AutomaticSegmentInterruptedAtDurableStage_ReopenRetryKeepsExactReservationAndJob(int stageValue)
    {
        // Accepted belongs to an Approval handoff; automatic Returned successors
        // never run that stage. These are all seven stages actually traversed.
        ExecutionContinuationStage crashStage = (ExecutionContinuationStage)stageValue;
        await using Fixture f = await Fixture.CreateAsync(total: 16);
        f.Model.EnqueueTools(8);
        await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        string originalJobId = Assert.Single(await f.JobsAsync()).JobId;
        string originalTools = JsonSerializer.Serialize((await f.ToolStatesAsync()).OrderBy(t => t.ExecutionId));
        ExecutionBudgetAdvanceRequest request = f.AdvanceRequest(before);
        f.Model.EnqueueTools(8);
        bool interrupted = false;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage =>
        {
            if (stage == crashStage && !interrupted)
            {
                interrupted = true;
                throw new IOException("Synthetic coordinator interruption after a durable boundary.");
            }
            return Task.CompletedTask;
        };
        await f.Kernel.TryAdvanceBudgetSegmentAsync(request);
        Assert.True(interrupted);
        AgentExecutionSnapshot boundSnapshot = await f.CurrentAsync();
        ExecutionContinuationRecord bound = Assert.Single(boundSnapshot.Continuations);
        ExecutionRunBudgetReservation reservation = boundSnapshot.IterationBudget!.Reservations[1];
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(boundSnapshot.IterationBudget));
        if (crashStage == ExecutionContinuationStage.JobSubmitted)
        {
            // Submission is already durable. Let this isolated worker settle;
            // re-entry must observe it, not recover or replay an in-flight effect.
            string jobId = (await f.JobsAsync()).Single(j => j.JobId != originalJobId).JobId;
            AssertBudgetExhausted(await f.WaitResultAsync(jobId));
        }
        await f.ReopenAsync();
        ExecutionBudgetAdvanceResult retried = await f.Kernel.TryAdvanceBudgetSegmentAsync(request);
        Assert.True(retried.Disposition == ExecutionBudgetAdvanceDisposition.JobSubmitted,
            retried.Disposition + ": " + string.Join(",", retried.Issues ?? []));
        AssertBudgetExhausted(await f.WaitResultAsync(retried.Job!.JobId));
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(bound, Assert.Single(final.Continuations));
        Assert.Equal(JsonSerializer.Serialize(reservation), JsonSerializer.Serialize(final.IterationBudget!.Reservations[1]));
        Assert.Equal(2, final.IterationBudget.Reservations.Count);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(16, f.Model.Requests.Count);
        Assert.Equal(originalTools, JsonSerializer.Serialize((await f.ToolStatesAsync())
            .Where(t => t.Preparation.RunId == before.Start!.Plan.RunId).OrderBy(t => t.ExecutionId)));
        string finalState = JsonSerializer.Serialize(final);
        ExecutionBudgetAdvanceResult same = await f.Kernel.TryAdvanceBudgetSegmentAsync(request);
        Assert.Equal(retried.Job.JobId, same.Job!.JobId);
        Assert.Equal(finalState, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(16, f.Tool.Calls);
    }

    [Theory]
    [InlineData(ExecutionContinuationAuthorizationDisposition.NeedHumanInput, ExecutionBudgetAdvanceDisposition.NeedHumanInput)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Revoked, ExecutionBudgetAdvanceDisposition.AuthorizationDenied)]
    public async Task FreshHostStop_PreventsAnotherReservationOrJob(
        ExecutionContinuationAuthorizationDisposition authorization, ExecutionBudgetAdvanceDisposition disposition)
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.EnqueueTools(8);
        await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        f.Sources.Authorization = authorization;

        ExecutionBudgetAdvanceResult denied = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(before));

        Assert.Equal(disposition, denied.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(8, f.Model.Requests.Count);
        Assert.Equal(8, f.Tool.Calls);
    }

    [Fact]
    public async Task PendingApproval_DoesNotBecomeAnAutomaticBudgetContinuation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        AgentRunResult pending = await f.StartAsync();
        Assert.NotNull(pending.PendingApproval);
        AgentExecutionSnapshot before = await f.CurrentAsync();

        ExecutionBudgetAdvanceResult result = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(before));

        Assert.NotEqual(ExecutionBudgetAdvanceDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
    }

    [Fact]
    public async Task RejectedApproval_PreservesNoExecutionAndDoesNotAllocateAnotherRun()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.HighTool);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        AgentRunResult rejected = await f.DecideAsync(approval, "reject-original-call", ApprovalDecisionKind.Rejected);
        Assert.False(rejected.IsCompleted);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Single(before.IterationBudget!.Reservations);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.Role == MessageRole.Tool);

        ExecutionBudgetAdvanceResult advance = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(before));

        Assert.NotEqual(ExecutionBudgetAdvanceDisposition.JobSubmitted, advance.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task UnknownToolEffect_RemainsUnsettledAndNeverAllocatesAnAutomaticRun()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Tool.UnknownEffect = true;
        f.Model.Enqueue(Step.LowTool);
        AgentRunResult result = await f.StartAsync();
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, before.Record.LifecycleState);
        Assert.Equal(ToolEffectKnowledge.Unknown, Assert.Single(await f.ToolStatesAsync()).EffectKnowledge);

        ExecutionBudgetAdvanceResult advance = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(before));

        Assert.Equal(ExecutionBudgetAdvanceDisposition.NeedReconciliation, advance.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Single(f.Model.Requests);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task CandidateRequiringVerification_IsNeverTreatedAsABudgetExit()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.Enqueue(Step.LowTool, Step.Candidate, Step.AssessReturn);
        AgentRunResult result = await f.StartAsync();
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        AgentExecutionSnapshot before = await f.CurrentAsync();

        ExecutionBudgetAdvanceResult advance = await f.Kernel.TryAdvanceBudgetSegmentAsync(f.AdvanceRequest(before));

        Assert.Equal(ExecutionBudgetAdvanceDisposition.IneligibleBoundary, advance.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ExplicitDriverAfterReopen_DiscoversBudgetExit_ReadProjectionsNeverStartIt()
    {
        await using Fixture f = await Fixture.CreateAsync();
        f.Model.EnqueueTools(8);
        await f.StartAsync();
        await f.ReopenAsync();
        f.Model.EnqueueTools(16);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionDriveSnapshot? projection = await f.Kernel.GetAgentExecutionDriveSnapshotAsync(Fixture.Scope, Fixture.ExecutionId);
        Assert.NotNull(projection);
        await f.Kernel.GetAgentExecutionDriveSnapshotAsync(Fixture.Scope, Fixture.ExecutionId);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(8, f.Model.Requests.Count);

        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(Fixture.Scope, f.RuntimeBinding, f.Readiness));
        Assert.Equal(ExecutionBudgetDriverStartDisposition.Started, started.Disposition);
        IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        try
        {
            Assert.Equal(ExecutionBudgetDriverStartDisposition.AlreadyStarted,
                (await f.Kernel.StartExecutionBudgetDriverAsync(new(Fixture.Scope, f.RuntimeBinding, f.Readiness))).Disposition);
            await f.WaitForSettledReservationsAsync(3);
        }
        finally { await handle.DisposeAsync(); }
        Assert.Equal(24, f.Model.Requests.Count);
        Assert.Equal(24, f.Tool.Calls);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        Assert.Single((await f.HistoryAsync()), m => m.Role == MessageRole.User);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        foreach (ExecutionContinuationRecord operation in after.Continuations)
        {
            BudgetSegmentActivationProof? proof = await f.Kernel.GetAgentExecutionBudgetSegmentAsync(
                Fixture.Scope, Fixture.ExecutionId, operation.RequestId);
            Assert.NotNull(proof);
            Assert.Equal(operation.Plan.RunId, proof.RunId);
        }
        Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Fact]
    public async Task ExplicitDriverStartedBeforeInitialJob_WakesAfterAcceptedBudgetExit()
    {
        await using Fixture f = await Fixture.CreateAsync(total: 16);
        f.Model.EnqueueTools(16);
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(Fixture.Scope, f.RuntimeBinding, f.Readiness));
        Assert.Equal(ExecutionBudgetDriverStartDisposition.Started, started.Disposition);
        IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        try
        {
            await f.StartAsync();
            await f.WaitForSettledReservationsAsync(2);
        }
        finally { await handle.DisposeAsync(); }
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(2, (await f.JobsAsync()).Count);
    }

    private static void AssertBudgetExhausted(AgentRunResult result)
    {
        Assert.False(result.IsCompleted);
        Assert.Equal(GoalContinuityStopReason.BudgetExhausted, result.GoalContinuity!.StopReason);
        Assert.Equal(8, result.Checkpoint!.Iteration);
    }

    private enum Step { LowTool, HighTool, Candidate, AssessReturn }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("budget-e2e-session", "budget-e2e-agent");
        internal const string ExecutionId = "budget-e2e-execution", ThreadId = "budget-e2e-thread";
        internal const string LowToolId = "records.inspect", HighToolId = "records.adjust";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "execution-budget-e2e-" + Guid.NewGuid().ToString("N"));
        public FileSystemAgentStore Store { get; private set; } = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Budget agent", "Keep the original goal and constraints.",
            new(MaxToolIterations: 8));
        public Model Model { get; private set; } = null!;
        public Executor Tool { get; } = new();
        public SourceAdapter Sources { get; private set; } = null!;
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public ExecutionBudgetRuntimeBinding RuntimeBinding { get; private set; } = null!;
        public ExecutionBudgetStorageReadiness Readiness { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(int total = 24, bool enrolled = true)
        {
            Fixture f = new();
            f.Model = new(() => f.Store);
            f.Sources = new(() => f.Store);
            f.RuntimeBinding = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
                ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
            await f.OpenAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "original-goal", ThreadId))).Outcome);
            f.Start = new(Scope, ExecutionId, "initial-start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User,
                        "Inspect records under the original permission constraints; never repeat completed effects."), ThreadId,
                    Options: new AgentRunOptions
                    {
                        GoalContinuity = new(2),
                        ExecutionIterationBudget = enrolled ? new(total, "host-authorization", "authorization-v1") : null
                    }));
            f.Sources.Original = f.Start.RunRequest.UserMessage;
            return f;
        }

        private async Task OpenAsync()
        {
            Store = new FileSystemAgentStore(_root);
            Readiness = new(((IAgentExecutionIterationBudgetStore)Store).BudgetStoreDescriptor.StorageIdentity,
                "test-deployment-v1", "isolated-test-directory", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
            Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model)
                .WithToolExecutor(Tool).WithToolCatalog(new StaticToolCatalog([
                    new(LowToolId, "Inspect", "An isolated observation", ToolRiskLevel.Low),
                    new(HighToolId, "Adjust", "An isolated approval-gated effect", ToolRiskLevel.High)]))
                .WithGoalContinuityContextProvider(Sources)
                .WithExecutionContinuationAuthorizationProvider(Sources)
                .WithExecutionBudgetRuntimeBinding(RuntimeBinding)
                .WithExecutionBudgetStorageReadiness(Readiness).BuildAsync();
        }

        public async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
        public async Task<AgentRunResult> StartAsync()
        {
            AgentExecutionStartResult result = await Kernel.StartAgentExecutionAsync(Start);
            Assert.True(result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
                result.Disposition + ": " + string.Join(",", result.Issues));
            return await WaitResultAsync(result.Job!.JobId);
        }
        public async Task<AgentExecutionSnapshot> CurrentAsync() =>
            Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
        public ExecutionBudgetAdvanceRequest AdvanceRequest(AgentExecutionSnapshot current) =>
            new(Scope, ExecutionId, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId);
        public AgentExecutionContinuationRequest NormalRequest(AgentExecutionSnapshot current, string id, string text) =>
            new(Scope, ExecutionId, id, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
                ExecutionContinuationIntent.NormalResume, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, text), ThreadId));

        public Task<AgentRunResult> ApproveAsync(ApprovalRequest approval, string requestId) =>
            DecideAsync(approval, requestId, ApprovalDecisionKind.Approved);

        public async Task<AgentRunResult> DecideAsync(ApprovalRequest approval, string requestId, ApprovalDecisionKind decision)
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
            AgentExecutionSnapshot current = await CurrentAsync();
            AgentExecutionContinuationResult result = await Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId,
                requestId, current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId,
                ExecutionContinuationIntent.ApprovalContinuation, Agent,
                ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, decision)));
            Assert.True(result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
                result.Disposition + ": " + string.Join(",", result.Issues));
            return await WaitResultAsync(result.Job!.JobId);
        }

        public async Task<AgentRunJobDescriptor> WaitJobAsync(string jobId)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Kernel.GetJobAsync(jobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval) return job;
                await Task.Delay(10, timeout.Token);
            }
        }
        public async Task<AgentRunResult> WaitResultAsync(string jobId)
        {
            AgentRunJobDescriptor job = await WaitJobAsync(jobId);
            Assert.Null(job.Error);
            return Assert.IsType<AgentRunResult>(await Kernel.GetJobResultAsync(jobId));
        }
        public async Task WaitForSettledReservationsAsync(int count)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentExecutionSnapshot current = await CurrentAsync();
                IReadOnlyList<AgentRunJobDescriptor> jobs = await JobsAsync();
                if (current.IterationBudget?.Reservations.Count == count && current.Admission?.Phase == ExecutionAdmissionPhase.Closed &&
                    jobs.Count == count && jobs.All(j => j.CompletedAtUtc is not null && j.LeaseUntilUtc is null)) return;
                await Task.Delay(10, timeout.Token);
            }
        }
        public Task<IReadOnlyList<ToolExecutionState>> ToolStatesAsync() =>
            ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() =>
            ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
        public Task<IReadOnlyList<MultimodalMessage>> HistoryAsync() => Kernel.ConversationStore.GetMessagesAsync(ThreadId, 256);
        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private sealed class SourceAdapter(Func<FileSystemAgentStore> store) : IGoalContinuityContextProvider, IExecutionContinuationAuthorizationProvider
    {
        public MultimodalMessage Original { get; set; } = null!;
        public ExecutionContinuationAuthorizationDisposition Authorization { get; set; } = ExecutionContinuationAuthorizationDisposition.Allowed;
        public ConcurrentQueue<GoalContinuityContextRequest> Contexts { get; } = new();
        public int AuthorizationReads;
        public Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(
            ExecutionContinuationAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref AuthorizationReads);
            Assert.Equal(Fixture.Scope, request.Scope);
            Assert.Equal(Fixture.ExecutionId, request.AgentExecutionId);
            GoalContinuityContextRequest source = request.GoalContext;
            Assert.Equal(JsonSerializer.Serialize(Original), JsonSerializer.Serialize(source.OriginalGoalMessage));
            Assert.NotEmpty(source.ControlSources);
            return Task.FromResult<ExecutionContinuationAuthorizationSnapshot?>(new(request.Scope, request.AgentExecutionId,
                request.StartRequestId, request.Policy.AuthorizationSourceRef, request.Policy.AuthorizationRevision,
                request.PolicyFingerprint, Authorization, Original.MessageId, Hash(Original),
                source.ControlSources[^1].UserMessage.MessageId, Hash(source.ControlSources), "permission-v1",
                "environment-v1", "configuration-v1", "runtime-v1"));
        }
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request,
            CancellationToken cancellationToken = default)
        {
            Contexts.Enqueue(request);
            AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
                await ((IAgentExecutionStore)store()).GetAsync(request.Scope, request.AgentExecutionId, cancellationToken));
            ExecutionStartRecord start = Assert.IsType<ExecutionStartRecord>(snapshot.Start);
            Assert.Equal(JsonSerializer.Serialize(Original), JsonSerializer.Serialize(request.OriginalGoalMessage));
            foreach (GoalContinuityControlSource control in request.ControlSources)
            {
                MultimodalMessage? source = control.RequestId == start.RequestId ? snapshot.StartPayload!.Payload.RunRequest!.UserMessage :
                    snapshot.ContinuationPayloads.Single(p => p.RequestId == control.RequestId).Payload.RunRequest!.UserMessage;
                Assert.Equal(JsonSerializer.Serialize(source), JsonSerializer.Serialize(control.UserMessage));
                if (control.RequestId != start.RequestId)
                    Assert.Equal(ExecutionContinuationIntent.NormalResume,
                        snapshot.Continuations.Single(c => c.RequestId == control.RequestId).Intent);
            }
            if (request.BudgetSegment is { } proof)
            {
                Assert.Equal(JsonSerializer.Serialize(ExecutionIterationBudgetRules.CreateSegmentProof(snapshot, proof.CurrentAdmissionId)),
                    JsonSerializer.Serialize(proof));
                Assert.Equal(request.RunId, proof.RunId);
                Assert.Equal(request.ControlSources[^1].RequestId, proof.RealControl.SourceRequestId);
            }
            return new(request.AgentExecutionId, request.GoalAnchorRef, Original.MessageId, Hash(Original),
                request.ControlSources[^1].UserMessage.MessageId, Hash(request.ControlSources), Original.GetPrimaryText(),
                request.ControlSources.Select(c => c.UserMessage.GetPrimaryText()).ToArray());
        }
        private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    }

    private sealed record ObservedRequest(string RunId, int Iteration);

    // Exposes the real isolated store through only its older boundary capability.
    public class BoundaryStoreView : System.Reflection.DispatchProxy
    {
        internal IAgentExecutionBoundaryStore Inner { get; set; } = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Invoke(Inner, args);
    }

    private sealed class Model(Func<FileSystemAgentStore> store) : IModelClient, IModelClientCapabilityProvider
    {
        private readonly ConcurrentQueue<Step> _steps = new();
        public ConcurrentQueue<ObservedRequest> Requests { get; } = new();
        public Action? BeforeResponse { get; set; }
        public ModelClientCapabilities Capabilities { get; } = new("budget-synthetic-provider", "budget-model-v1",
            SupportsToolCalling: true, ToolCallFormat: ModelToolCallFormat.ProviderNative);
        public void Enqueue(params Step[] values) { foreach (Step value in values) _steps.Enqueue(value); }
        public void EnqueueTools(int count) { for (int i = 0; i < count; i++) _steps.Enqueue(Step.LowTool); }
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
                await ((IAgentExecutionStore)store()).GetAsync(Fixture.Scope, Fixture.ExecutionId, cancellationToken));
            Requests.Enqueue(new(snapshot.Admission!.RunId, request.Iteration));
            Assert.True(_steps.TryDequeue(out Step next), "Unexpected extra provider call");
            Assert.Equal(next == Step.AssessReturn, request.ResponseFormat?.Name == "goal_continuity_assessment_v1");
            BeforeResponse?.Invoke();
            if (next == Step.AssessReturn)
            {
                IReadOnlyList<ToolExecutionState> tools = await ((IToolExecutionStateStore)store()).QueryToolExecutionStatesAsync(
                    new(Fixture.Scope.SessionId, Fixture.ThreadId, Fixture.Scope.AgentId), cancellationToken);
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, JsonSerializer.Serialize(new
                {
                    recommendation = "return", toolExecutionIds = tools.Select(t => t.ExecutionId).ToArray(),
                    nextStep = "", reasonCode = "goal.observation_collected"
                })), []);
            }
            if (next == Step.Candidate)
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "Candidate observation summary."), []);
            ToolCall call = new("call-" + Requests.Count, next == Step.HighTool ? Fixture.HighToolId : Fixture.LowToolId, "{}");
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
        }
    }

    private sealed class Executor : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool RepeatObservation { get; set; }
        public bool UnknownEffect { get; set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            int count = Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !UnknownEffect,
                RepeatObservation ? "same external observation" : "observed record " + count,
                Error: UnknownEffect ? "The external effect could not be confirmed." : null));
        }
    }
}
