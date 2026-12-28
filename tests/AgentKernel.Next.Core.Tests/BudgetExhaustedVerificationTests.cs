using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class BudgetExhaustedVerificationTests
{
    [Theory]
    [InlineData(ExecutionVerificationConclusion.Satisfied, ExecutionVerificationAdvanceDisposition.Succeeded)]
    [InlineData(ExecutionVerificationConclusion.NotSatisfied, ExecutionVerificationAdvanceDisposition.NotSatisfied)]
    [InlineData(ExecutionVerificationConclusion.Indeterminate, ExecutionVerificationAdvanceDisposition.Indeterminate)]
    public async Task ActualExhaustion_UsesStoredVerificationOnly_WithoutAnotherExecutionStep(
        ExecutionVerificationConclusion conclusion, ExecutionVerificationAdvanceDisposition expectedDisposition)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(
            total: 8, configureBudget: EnableTerminalOnlyVerification, budgetExhaustion: true);
        f.Host.Conclusion = conclusion;
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentRunJobDescriptor originalJob = Assert.Single(await f.JobsAsync());
        AgentRunResult runtimeResult = Assert.IsType<AgentRunResult>(
            await ((IAgentRunJobStore)f.Store).GetResultAsync(originalJob.JobId));

        // This is produced by the real runtime exhausting eight model/tool turns.
        // No checkpoint, exit receipt or stop reason is fabricated for the test.
        Assert.Equal(GoalContinuityStopReason.BudgetExhausted, runtimeResult.GoalContinuity!.StopReason);
        Assert.Equal(Enumerable.Range(0, 8), f.Model.Requests.Select(request => request.Iteration));
        Assert.All(f.Model.Requests, request => Assert.NotEqual("goal_continuity_assessment_v1", request.ResponseFormat?.Name));
        Assert.Equal(8, f.Model.Calls);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Single(before.References.RunIds);
        Assert.Single(before.IterationBudget!.Reservations);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(before.IterationBudget));
        string jobs = JsonSerializer.Serialize(await f.JobsAsync());
        string tools = JsonSerializer.Serialize(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(
            new(VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId)));

        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);

        Assert.Equal(expectedDisposition, result.Disposition);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Null(result.Job);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(JsonSerializer.Serialize(before.IterationBudget), JsonSerializer.Serialize(after.IterationBudget));
        Assert.Equal(JsonSerializer.Serialize(before.References), JsonSerializer.Serialize(after.References));
        Assert.Equal(JsonSerializer.Serialize(before.Admission), JsonSerializer.Serialize(after.Admission));
        Assert.Equal(JsonSerializer.Serialize(before.ExitReceipts), JsonSerializer.Serialize(after.ExitReceipts));
        Assert.Equal(jobs, JsonSerializer.Serialize(await f.JobsAsync()));
        Assert.Equal(tools, JsonSerializer.Serialize(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(
            new(VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId))));
        Assert.Equal(8, f.Model.Calls);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Empty(after.Continuations);
        if (conclusion == ExecutionVerificationConclusion.Satisfied)
        {
            Assert.Equal(AgentExecutionLifecycleState.Completed, after.Record.LifecycleState);
            Assert.Equal(AgentExecutionTerminalOutcome.Succeeded, after.Terminalization!.Request.HostVerdict.Outcome);
            Assert.Equal(1, f.Host.Prepares);
            Assert.Equal(1, f.Host.PreparedAuthorizations);
            Assert.Equal(1, f.Host.Confirms);
        }
        else
        {
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
            Assert.Null(after.Terminalization);
            Assert.Null(f.Host.Prepared);
            Assert.Equal(0, f.Host.Prepares);
            Assert.Equal(0, f.Host.PreparedAuthorizations);
            Assert.Equal(0, f.Host.Confirms);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldOrUnenrolledPolicy_DoesNotEnableExhaustedVerification(bool removeAllVerification)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 8,
            configureBudget: budget => removeAllVerification ? budget with { VerificationFeedbackPolicy = null } : budget,
            budgetExhaustion: true);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(removeAllVerification ? ExecutionVerificationAdvanceDisposition.NotOptedIn :
            ExecutionVerificationAdvanceDisposition.IneligibleBoundary, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task StopReasonTagAlone_DoesNotTurnNeedVerificationIntoActualBudgetExhaustion()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 8,
            configureBudget: EnableTerminalOnlyVerification);
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        AgentRunResult original = (await ((IAgentRunJobStore)f.Store).GetResultAsync(job.JobId))!;
        Assert.Equal(GoalContinuityStopReason.NeedVerification, original.GoalContinuity!.StopReason);
        Assert.True(original.Checkpoint!.Iteration < f.Agent.ExecutionPolicy.MaxToolIterations);
        // Corrupt only the persisted result tag in this disposable fixture. The real
        // checkpoint, its digest, accepted exit and model history remain unchanged.
        string path = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-job-results"), "*.json"));
        JsonObject document = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        document["Result"]!["GoalContinuity"]!["StopReason"] = (int)GoalContinuityStopReason.BudgetExhausted;
        await File.WriteAllTextAsync(path, document.ToJsonString());
        Assert.Equal(ExecutionVerificationAdvanceDisposition.IneligibleBoundary, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task UnknownToolEffect_CannotBeTurnedIntoSuccessBySatisfiedHost()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        f.Tool.UnknownEffect = true;
        AgentExecutionSnapshot before = await f.StartAsync();
        int modelCalls = f.Model.Calls;
        int toolCalls = f.Tool.Calls;
        IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(
            new(VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId));
        Assert.NotEmpty(effects);
        Assert.All(effects, effect => Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge));
        string tools = JsonSerializer.Serialize(effects);
        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);
        Assert.Contains(result.Disposition, new[] { ExecutionVerificationAdvanceDisposition.IneligibleBoundary,
            ExecutionVerificationAdvanceDisposition.Conflict, ExecutionVerificationAdvanceDisposition.NeedReconciliation });
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(tools, JsonSerializer.Serialize(await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(
            new(VerificationFeedbackFixture.Scope.SessionId, VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId))));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResidualJobLeaseIncludingExpired_IsNotASettledVerificationBoundary(bool expired)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        string path = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-jobs"), "*.json"));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(job with
        {
            LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 1)
        }));
        Assert.Equal(ExecutionVerificationAdvanceDisposition.IneligibleBoundary, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task SatisfiedEvidenceWithoutCausalCoverage_NeverPreparesOrTerminalizes()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.OmitCausalCoverage = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Null(f.Host.Prepared);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationAcrossHostCallbacks_PreventsTerminalReceipt(bool duringPreparedAuthorization)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        if (duringPreparedAuthorization)
            f.Host.BeforePreparedAuthorization = (_, _) =>
            {
                f.Host.PreparedAuthorization = PreparedTerminalizationAuthorizationDisposition.Denied;
                return Task.CompletedTask;
            };
        else f.Host.AfterEvaluate = () => f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, (await f.AdvanceAsync(before)).Disposition);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Equal(0, f.Host.Confirms);
        Assert.Equal(duringPreparedAuthorization ? 1 : 0, f.Host.Prepares);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
    }

    [Theory]
    [InlineData("prepare")]
    [InlineData("confirm")]
    public async Task ReopenAfterLostAcknowledgement_UsesOriginalPreparedAndTerminalIdentities(string lostAt)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = lostAt == "prepare";
        f.Host.ThrowAfterConfirm = lostAt == "confirm";
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        ExecutionVerificationPreparedOutcome prepared = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        Assert.Equal(prepared.Request, committed.Terminalization!.Request);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
    }

    [Fact]
    public async Task ExplicitSuccessorMakesPriorExhaustionStale_WithoutClosingCurrentRun()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(total: 16);
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentExecutionContinuationResult successor = await f.Kernel.ContinueAgentExecutionAsync(new(
            VerificationFeedbackFixture.Scope, VerificationFeedbackFixture.ExecutionId, "explicit-new-control",
            before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            new(VerificationFeedbackFixture.Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "I explicitly request another observation pass."),
                VerificationFeedbackFixture.ThreadId)));
        Assert.True(successor.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            successor.Disposition + ": " + string.Join(",", successor.Issues));
        await f.WaitAsync(successor.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Null(current.Terminalization);
        Assert.Equal(JsonSerializer.Serialize(current), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(16, f.Model.Calls);
        Assert.Equal(16, f.Tool.Calls);
    }

    [Fact]
    public async Task DriverNotSatisfiedWithSpareBudget_DoesNotFallThroughToBudgetSegment()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(total: 16);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        TaskCompletionSource firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int visits = 0;
        f.Host.BeforeEvaluate = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref visits) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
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
            // The same single-reader pump reaching the second wake proves that its
            // first verification finished; no timing-based "nothing happened" wait.
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseFirst.TrySetResult();
            await handle.DisposeAsync();
        }
        Assert.True(visits >= 2);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null(f.Host.Prepared);
        AssertSingleUnreplayedRun(f, await f.JobsAsync());
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots((await f.CurrentAsync()).IterationBudget!));
    }

    private static Task<VerificationFeedbackFixture> CreateAsync(int total = 8) =>
        VerificationFeedbackFixture.CreateAsync(total: total, configureBudget: EnableTerminalOnlyVerification, budgetExhaustion: true);

    private static void AssertSingleUnreplayedRun(VerificationFeedbackFixture f, IReadOnlyList<AgentRunJobDescriptor> jobs)
    {
        Assert.Single(jobs);
        Assert.Equal(8, f.Model.Calls);
        Assert.Equal(8, f.Tool.Calls);
    }

    private static ExecutionIterationBudgetPolicy EnableTerminalOnlyVerification(ExecutionIterationBudgetPolicy budget) =>
        budget with
        {
            VerificationFeedbackPolicy = budget.VerificationFeedbackPolicy! with
            {
                BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1
            }
        };
}
