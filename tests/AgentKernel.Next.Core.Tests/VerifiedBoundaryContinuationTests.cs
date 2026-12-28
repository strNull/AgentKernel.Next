using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Real runtime boundaries and durable continuation records; only model and Host observations are synthetic.</summary>
public sealed class VerifiedBoundaryContinuationTests
{
    [Fact]
    public async Task SatisfiedExhaustion_ClosesOnceWithoutSpendingAnotherRunReservation()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.BudgetExhausted, before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(AgentExecutionLifecycleState.Completed, committed.Record.LifecycleState);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(JsonSerializer.Serialize(before.IterationBudget), JsonSerializer.Serialize(committed.IterationBudget));
        Assert.Empty(committed.Continuations);
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Theory]
    [InlineData(ExecutionVerificationConclusion.NotSatisfied, ExecutionVerificationAdvanceDisposition.NotSatisfied)]
    [InlineData(ExecutionVerificationConclusion.Indeterminate, ExecutionVerificationAdvanceDisposition.Indeterminate)]
    public async Task AbsenceOfPositiveReadiness_NeverMeansPermissionToContinue(
        ExecutionVerificationConclusion conclusion, ExecutionVerificationAdvanceDisposition disposition)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        f.Host.Conclusion = conclusion;
        AgentExecutionSnapshot before = await f.StartAsync();

        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);

        Assert.Equal(disposition, result.Disposition);
        if (conclusion == ExecutionVerificationConclusion.NotSatisfied)
            Assert.Contains("verification.continuation_not_ready", result.Issues!);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null(f.Host.Prepared);
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task TrustedReadinessAndNovelObservation_ReserveOneSuccessorWithOriginalControl()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        string originalTools = await ToolStateAsync(f, before.Start!.Plan.RunId);

        ExecutionVerificationAdvanceResult advanced = await f.AdvanceAsync(before);
        AssertSubmitted(advanced);
        await f.WaitAsync(advanced.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        ExecutionContinuationRecord operation = Assert.Single(after.Continuations);
        ExecutionRunBudgetReservation reservation = after.IterationBudget!.Reservations[1];
        Assert.Equal(ExecutionContinuationIntent.VerificationFeedback, operation.Intent);
        Assert.Equal(ExecutionBudgetActivationOrigin.VerificationFeedback, reservation.SourceKind);
        Assert.Equal(before.IterationBudget!.Reservations[0].RealControl, reservation.RealControl);
        Assert.NotEmpty(reservation.PredecessorObservationFingerprints);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget));
        Assert.Equal(originalTools, await ToolStateAsync(f, before.Start.Plan.RunId));
        Assert.Null(after.Terminalization);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(16, f.Model.Calls);
        Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100)), message => message.Role == MessageRole.User);

        await f.ReopenAsync();
        ExecutionVerificationAdvanceResult replay = await f.AdvanceAsync(before);
        AssertSubmitted(replay);
        Assert.Equal(advanced.Job.JobId, replay.Job!.JobId);
        Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(16, f.Tool.Calls);
    }

    [Fact]
    public async Task DifferentHostObservationIdentity_CannotCreateProgressFromRepeatedToolContent()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(total: 24);
        f.Tool.ObservationContent = "The same settled observation.";
        EnablePositiveReadiness(f, varyObservationIdentity: true);
        AgentExecutionSnapshot first = await f.StartAsync();
        ExecutionVerificationAdvanceResult second = await f.AdvanceAsync(first);
        AssertSubmitted(second);
        await f.WaitAsync(second.Job!.JobId);
        AgentExecutionSnapshot before = await f.CurrentAsync();

        Assert.Equal(ExecutionVerificationAdvanceDisposition.NoProgress, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(16, f.Model.Calls);
        Assert.Null(before.Terminalization);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(15)]
    public async Task PositiveReadiness_DoesNotRefillAnInsufficientOriginalBudget(int total)
    {
        await using VerificationFeedbackFixture f = await CreateAsync(total);
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();

        Assert.Equal(ExecutionVerificationAdvanceDisposition.BudgetLimitReached, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Theory]
    [InlineData(ExecutionContinuationAuthorizationDisposition.NeedHumanInput)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Revoked)]
    public async Task CurrentAuthorizationStop_PreventsEvenTrustedPositiveContinuation(
        ExecutionContinuationAuthorizationDisposition authorization)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.Authorization = authorization;

        Assert.Equal(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task RevocationDuringStoredEvaluation_PreventsSuccessorReservation()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.AfterEvaluate = () => f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;

        Assert.Equal(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task UnknownEffect_CannotBeClearedByPositiveReadiness()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        f.Tool.UnknownEffect = true;
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        int toolCalls = f.Tool.Calls, modelCalls = f.Model.Calls;
        string tools = await ToolStateAsync(f, before.Start!.Plan.RunId);

        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);

        Assert.Contains(result.Disposition, new[] { ExecutionVerificationAdvanceDisposition.IneligibleBoundary,
            ExecutionVerificationAdvanceDisposition.Conflict, ExecutionVerificationAdvanceDisposition.NeedReconciliation });
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(tools, await ToolStateAsync(f, before.Start.Plan.RunId));
        Assert.Equal(toolCalls, f.Tool.Calls);
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task ExhaustionVerificationInFlight_CannotBeBypassedByDirectBudgetOrNormalResume()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Host.BeforeEvaluate = async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        Task<ExecutionVerificationAdvanceResult> verify = f.AdvanceAsync(before);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task<ExecutionBudgetAdvanceResult> budget = f.Kernel.TryAdvanceBudgetSegmentAsync(new(
                VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId,
                before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId));
            Task<AgentExecutionContinuationResult> normal = f.Kernel.ContinueAgentExecutionAsync(ExplicitResume(f, before));
            await Task.WhenAll(budget, normal);
            ExecutionBudgetAdvanceResult budgetResult = await budget;
            AgentExecutionContinuationResult normalResult = await normal;
            Assert.Contains(budgetResult.Disposition, new[] { ExecutionBudgetAdvanceDisposition.Conflict,
                ExecutionBudgetAdvanceDisposition.IneligibleBoundary });
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, normalResult.Disposition);
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
            AssertSingleRun(f, await f.JobsAsync());
        }
        finally { release.TrySetResult(); }
        ExecutionVerificationAdvanceResult advanced = await verify;
        AssertSubmitted(advanced);
        await f.WaitAsync(advanced.Job!.JobId);
        Assert.Single((await f.CurrentAsync()).Continuations);
        Assert.Equal(2, (await f.JobsAsync()).Count);
    }

    [Fact]
    public async Task OrdinaryReturnedBoundary_KeepsExplicitUserStageAdvance()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(
            total: 16, configureBudget: EnableVerifiedContinuation);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.Other, before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);
        AgentExecutionContinuationRequest request = ExplicitResume(f, before);

        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(request);

        Assert.True(result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            result.Disposition + ": " + string.Join(",", result.Issues));
        await f.WaitAsync(result.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        ExecutionRunBudgetReservation successor = after.IterationBudget!.Reservations[1];
        Assert.Equal(ExecutionBudgetActivationOrigin.ExplicitNormalResume, successor.SourceKind);
        Assert.Equal(request.ContinuationRequestId, successor.RealControl.SourceRequestId);
        Assert.NotEqual(before.IterationBudget!.Reservations[0].RealControl, successor.RealControl);
        Assert.Empty(successor.PredecessorObservationFingerprints);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(2, (await f.JobsAsync()).Count);
    }

    [Fact]
    public async Task DriverWithoutReadiness_DoesNotFallThroughToAnUnverifiedBudgetSegment()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        TaskCompletionSource firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int visits = 0;
        f.Host.BeforeEvaluate = async (_, token) =>
        {
            if (Interlocked.Increment(ref visits) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
            }
            else secondEntered.TrySetResult();
        };
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        Assert.Equal(ExecutionBudgetDriverStartDisposition.Started, started.Disposition);
        IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        try
        {
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await f.Kernel.BudgetDriver!.WakeAsync(VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId);
            releaseFirst.TrySetResult();
            // The second wake proves the first pump cycle finished without relying on an arbitrary delay.
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseFirst.TrySetResult();
            await handle.DisposeAsync();
        }
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task LostPrepareAcknowledgement_ReopenConfirmsOriginalOutcomeBeforeGenericAuthorization()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionTerminalizationRequest prepared = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared).Request;

        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);

        Assert.Equal(prepared, (await f.CurrentAsync()).Terminalization!.Request);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task PreparedTerminalizationInFlight_ExcludesDirectSuccessorsAndClosesOnce()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Host.BeforePreparedAuthorization = async (_, token) =>
        {
            prepared.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        Task<ExecutionVerificationAdvanceResult> verify = f.AdvanceAsync(before);
        try
        {
            await prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(f.Host.Prepared);
            Task<ExecutionBudgetAdvanceResult> budget = f.Kernel.TryAdvanceBudgetSegmentAsync(new(
                VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId,
                before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId));
            Task<AgentExecutionContinuationResult> normal = f.Kernel.ContinueAgentExecutionAsync(ExplicitResume(f, before));
            await Task.WhenAll(budget, normal);
            ExecutionBudgetAdvanceResult budgetResult = await budget;
            AgentExecutionContinuationResult normalResult = await normal;
            Assert.Contains(budgetResult.Disposition, new[] { ExecutionBudgetAdvanceDisposition.Conflict,
                ExecutionBudgetAdvanceDisposition.IneligibleBoundary });
            Assert.Equal(AgentExecutionContinuationDisposition.Conflict, normalResult.Disposition);
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
            AssertSingleRun(f, await f.JobsAsync());
        }
        finally { release.TrySetResult(); }

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await verify).Disposition);
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        Assert.Equal(f.Host.Prepared!.Request, committed.Terminalization!.Request);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Empty(committed.Continuations);
        AssertSingleRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task DriverPositiveReadiness_UsesOneBoundedSuccessorThenStopsAtRepeatedFeedback()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(total: 24);
        EnablePositiveReadiness(f);
        await f.StartAsync();
        ExecutionBudgetDriverStartResult started = await f.Kernel.StartExecutionBudgetDriverAsync(
            new(VerificationFeedbackFixture.Scope, f.RuntimeBinding, f.Readiness));
        Assert.Equal(ExecutionBudgetDriverStartDisposition.Started, started.Disposition);
        IExecutionBudgetDriverHandle handle = Assert.IsAssignableFrom<IExecutionBudgetDriverHandle>(started.Handle);
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            while ((await f.JobsAsync()).Count != 2 ||
                (await f.CurrentAsync()).Admission?.Phase != ExecutionAdmissionPhase.Closed || f.Host.Evaluations < 2)
                await Task.Delay(20, timeout.Token);
        }
        finally { await handle.DisposeAsync(); }
        AgentExecutionSnapshot final = await f.CurrentAsync();
        ExecutionContinuationRecord successor = Assert.Single(final.Continuations);
        Assert.Equal(ExecutionContinuationIntent.VerificationFeedback, successor.Intent);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget!));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(16, f.Model.Calls);
        Assert.Null(final.Terminalization);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    public async Task VerifiedSuccessorApproval_RemainsSeparateAndCannotCreateAnotherRun(ApprovalDecisionKind decision)
    {
        const string approvalToolId = "test.approved-adjustment";
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 24,
            configureBudget: EnableVerifiedContinuation, budgetExhaustion: true, enableApprovalTool: true);
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot first = await f.StartAsync();
        f.Model.NextToolId = approvalToolId;
        ExecutionVerificationAdvanceResult successor = await f.AdvanceAsync(first);
        AssertSubmitted(successor);
        AgentRunResult waitingResult = await WaitAnyResultAsync(f, successor.Job!.JobId);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(waitingResult.PendingApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.WaitingForApproval, waiting.AcceptedExitReceipt!.Classification);
        Assert.Equal(8, f.Tool.Calls);
        Assert.DoesNotContain(await ToolStatesAsync(f), state => state.Preparation.ToolId == approvalToolId);
        string waitingState = JsonSerializer.Serialize(waiting);
        string allocation = JsonSerializer.Serialize(waiting.IterationBudget);
        int modelCalls = f.Model.Calls;

        ExecutionVerificationAdvanceResult pending = await f.AdvanceAsync(waiting);
        Assert.NotEqual(ExecutionVerificationAdvanceDisposition.JobSubmitted, pending.Disposition);
        Assert.Null(pending.Job);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(waitingState, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(8, f.Tool.Calls);

        Dictionary<string, string> metadata = new(approval.Metadata!)
        {
            [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
            [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.FromDecision(decision),
            [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
        };
        Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, (await f.Kernel.ApprovalStore.TryRecordDecisionAsync(approval,
            new(approval.ApprovalId, decision, DateTimeOffset.UtcNow,
                Code: ApprovalResolutionCodes.FromDecision(decision), Metadata: metadata))).Outcome);
        AgentExecutionContinuationResult resumed = await f.Kernel.ContinueAgentExecutionAsync(new(
            VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId, "verified-successor-approval",
            waiting.Record.Version, waiting.AcceptedExitReceipt.ExitReceiptId, ExecutionContinuationIntent.ApprovalContinuation,
            f.Agent, ApprovalRequest: new(VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId,
                approval.ApprovalId, decision)));
        Assert.True(resumed.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            resumed.Disposition + ": " + string.Join(",", resumed.Issues));
        AgentRunResult resolved = await WaitAnyResultAsync(f, resumed.Job!.JobId);
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(allocation, JsonSerializer.Serialize(final.IterationBudget));
        Assert.Equal(2, final.IterationBudget!.Reservations.Count);
        Assert.Equal(waiting.Admission!.RunId, final.Admission!.RunId);
        Assert.Equal(waiting.Admission.RunId, resumed.Request!.Plan.RunId);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        Assert.Null(final.Terminalization);
        Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100)), message => message.Role == MessageRole.User);
        if (decision == ApprovalDecisionKind.Rejected)
        {
            Assert.Equal(8, f.Tool.Calls);
            Assert.Equal(modelCalls, f.Model.Calls);
            Assert.DoesNotContain(await ToolStatesAsync(f), state => state.Preparation.ToolId == approvalToolId);
            Assert.Empty(resolved.ToolResults);
            Assert.DoesNotContain(await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100),
                message => message.Role == MessageRole.Tool && message.ToolCallId == approval.ToolCall!.CallId);
        }
        else
        {
            Assert.Single((await ToolStatesAsync(f)), state => state.Preparation.ToolId == approvalToolId);
            Assert.Equal(16, f.Tool.Calls);
            Assert.Equal(GoalContinuityStopReason.BudgetExhausted, resolved.GoalContinuity!.StopReason);
        }
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    [InlineData((int)ExecutionContinuationStage.Submitting)]
    [InlineData((int)ExecutionContinuationStage.JobSubmitted)]
    public async Task InterruptedAtEveryDurableStage_ReopenUsesOriginalVerifiedOperation(int stageValue)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        EnablePositiveReadiness(f);
        AgentExecutionSnapshot before = await f.StartAsync();
        string originalJob = Assert.Single(await f.JobsAsync()).JobId;
        string originalTools = await ToolStateAsync(f, before.Start!.Plan.RunId);
        bool interrupted = false;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage =>
        {
            if (stage == (ExecutionContinuationStage)stageValue && !interrupted)
            {
                interrupted = true;
                throw new IOException("Synthetic interruption after a durable continuation boundary.");
            }
            return Task.CompletedTask;
        };

        await f.AdvanceAsync(before);
        Assert.True(interrupted);
        AgentExecutionSnapshot bound = await f.CurrentAsync();
        ExecutionContinuationRecord operation = Assert.Single(bound.Continuations);
        ExecutionRunBudgetReservation reservation = bound.IterationBudget!.Reservations[1];
        Assert.NotEmpty(reservation.PredecessorObservationFingerprints);
        if ((ExecutionContinuationStage)stageValue == ExecutionContinuationStage.JobSubmitted)
            await f.WaitAsync((await f.JobsAsync()).Single(job => job.JobId != originalJob).JobId);

        await f.ReopenAsync();
        ExecutionVerificationAdvanceResult retry = await f.AdvanceAsync(before);
        AssertSubmitted(retry);
        await f.WaitAsync(retry.Job!.JobId);
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(JsonSerializer.Serialize(operation), JsonSerializer.Serialize(Assert.Single(final.Continuations)));
        Assert.Equal(JsonSerializer.Serialize(reservation), JsonSerializer.Serialize(final.IterationBudget!.Reservations[1]));
        Assert.Equal(2, final.IterationBudget.Reservations.Count);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Tool.Calls);
        Assert.Equal(16, f.Model.Calls);
        Assert.Equal(originalTools, await ToolStateAsync(f, before.Start.Plan.RunId));
        Assert.Equal(1, f.Host.Evaluations);
        ExecutionVerificationAdvanceResult same = await f.AdvanceAsync(before);
        AssertSubmitted(same);
        Assert.Equal(retry.Job.JobId, same.Job!.JobId);
        Assert.Equal(JsonSerializer.Serialize(final), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    private static Task<VerificationFeedbackFixture> CreateAsync(int total = 16) =>
        VerificationFeedbackFixture.CreateAsync(total, configureBudget: EnableVerifiedContinuation, budgetExhaustion: true);

    private static ExecutionIterationBudgetPolicy EnableVerifiedContinuation(ExecutionIterationBudgetPolicy budget) => budget with
    {
        VerificationFeedbackPolicy = budget.VerificationFeedbackPolicy! with
        {
            BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1
        }
    };

    private static void EnablePositiveReadiness(VerificationFeedbackFixture f, bool varyObservationIdentity = false)
    {
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        f.Host.TransformFeedback = feedback => feedback with
        {
            ContinuationReadiness = ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue,
            ObservationIdentity = varyObservationIdentity ? "host-observation-" + feedback.Request.RunId : feedback.ObservationIdentity
        };
    }

    private static AgentExecutionContinuationRequest ExplicitResume(VerificationFeedbackFixture f, AgentExecutionSnapshot before) => new(
        VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId, "explicit-stage-advance",
        before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
        new(VerificationFeedbackFixture.Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "I explicitly authorize advancing to the next agreed stage."),
            VerificationFeedbackFixture.ThreadId));

    private static void AssertSubmitted(ExecutionVerificationAdvanceResult result) =>
        Assert.True(result.Disposition == ExecutionVerificationAdvanceDisposition.JobSubmitted,
            result.Disposition + ": " + string.Join(",", result.Issues ?? []));

    private static void AssertSingleRun(VerificationFeedbackFixture f, IReadOnlyList<AgentRunJobDescriptor> jobs)
    {
        Assert.Single(jobs);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Equal(8, f.Model.Calls);
    }

    private static async Task<string> ToolStateAsync(VerificationFeedbackFixture f, string runId) =>
        JsonSerializer.Serialize((await ToolStatesAsync(f))
            .Where(tool => tool.Preparation.RunId == runId).OrderBy(tool => tool.ExecutionId));

    private static Task<IReadOnlyList<ToolExecutionState>> ToolStatesAsync(VerificationFeedbackFixture f) =>
        ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(
            VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId));

    private static async Task<AgentRunResult> WaitAnyResultAsync(VerificationFeedbackFixture f, string jobId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await f.Kernel.GetJobAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval)
            {
                Assert.Null(job.Error);
                return Assert.IsType<AgentRunResult>(await f.Kernel.GetJobResultAsync(jobId, timeout.Token));
            }
            await Task.Delay(10, timeout.Token);
        }
    }
}
