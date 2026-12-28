using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class ExecutionEvaluationAdviceRuntimeTests
{
    [Fact]
    public async Task BudgetExhausted_Satisfied_UsesReservedAdviceBeforeVerifier_AndReplaysExactTerminalReceipt()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(before).State);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(before.IterationBudget!));
        advice.Model.Invoke = _ =>
        {
            Assert.Equal(0, f.Host.Evaluations);
            return Task.FromResult(Supported());
        };
        f.Host.BeforeEvaluate = async (_, _) =>
        {
            Assert.Equal(1, advice.Model.Calls);
            Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(await f.CurrentAsync()).State);
        };

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        Assert.NotNull(committed.Terminalization);
        Assert.Equal(f.Host.Prepared!.Request, committed.Terminalization.Request);
        string receipt = JsonSerializer.Serialize(committed.Terminalization);
        string slot = JsonSerializer.Serialize(Slot(committed));
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(committed).State);
        Assert.Equal(ExecutionEvaluationAdviceConclusion.AppearsSupported, Slot(committed).Advice!.Conclusion);
        Assert.Equal(ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1,
            Slot(committed).Context!.Request.Policy.BudgetExhaustedVerification);

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);

        AgentExecutionSnapshot replayed = await f.CurrentAsync();
        Assert.Equal(receipt, JsonSerializer.Serialize(replayed.Terminalization));
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(replayed)));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    [Fact]
    public async Task BudgetExhausted_NotSatisfiedWithSpareBudget_CannotAllocateAnotherRunOrJob()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice, total: 17);
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(before.IterationBudget!));
        Assert.Equal(17, before.IterationBudget!.Policy.MaxTotalIterationSlots);
        f.Host.BeforeEvaluate = (_, _) =>
        {
            Assert.Equal(1, advice.Model.Calls);
            return Task.CompletedTask;
        };

        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.NotSatisfied, result.Disposition);
        Assert.Null(result.Job);
        Assert.Null(result.Feedback);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        string slot = JsonSerializer.Serialize(Slot(after));
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Null(after.Terminalization);
        Assert.Null(f.Host.Prepared);

        await f.ReopenAsync();
        ExecutionVerificationAdvanceResult retried = await f.AdvanceAsync(before);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.NotSatisfied, retried.Disposition);
        Assert.Null(retried.Job);
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Equal(0, f.Host.Prepares);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    [Fact]
    public async Task BudgetExhausted_IndeterminateVerifier_CannotPromoteSupportedAdviceToSuccess()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.BeforeEvaluate = (_, _) =>
        {
            Assert.Equal(1, advice.Model.Calls);
            return Task.CompletedTask;
        };

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Null(after.Terminalization);
        Assert.Null(f.Host.Prepared);
        Assert.Equal(ExecutionEvaluationAdviceConclusion.AppearsSupported, Slot(after).Advice!.Conclusion);
        string slot = JsonSerializer.Serialize(Slot(after));
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Recorded, (await QueryAsync(f, advice)).Disposition);

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    [Fact]
    public async Task BudgetExhausted_AdviceResponseLost_RemainsUnknownWithoutResamplingAfterRestart()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        advice.Model.Invoke = _ =>
        {
            Assert.Equal(0, f.Host.Evaluations);
            throw new IOException("Injected advice response loss after the single outbound call.");
        };
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.BeforeEvaluate = async (_, _) =>
            Assert.Equal(ExecutionEvaluationAdviceState.Unknown, Slot(await f.CurrentAsync()).State);

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        ExecutionEvaluationAdviceRecord unknown = Slot(await f.CurrentAsync());
        Assert.Equal(ExecutionEvaluationAdviceState.Unknown, unknown.State);
        Assert.Null(unknown.Advice);
        string slot = JsonSerializer.Serialize(unknown);
        advice.Model.Invoke = _ => Task.FromResult(Supported());
        await f.ReopenAsync();

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Null(f.Host.Prepared);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    [Fact]
    public async Task BudgetExhausted_DisclosureRevokedAfterCharge_SpendsSlotWithoutDispatchOrRetry()
    {
        AdviceHarness advice = new();
        advice.Authorization.Decide = (_, count) => count == 1
            ? EvaluationAdviceAuthorizationDisposition.Allowed : EvaluationAdviceAuthorizationDisposition.Denied;
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.BeforeEvaluate = async (_, _) =>
        {
            Assert.Equal(0, advice.Model.Calls);
            Assert.Equal(ExecutionEvaluationAdviceState.Unknown, Slot(await f.CurrentAsync()).State);
        };

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        string slot = JsonSerializer.Serialize(Slot(await f.CurrentAsync()));
        Assert.Equal(0, advice.Model.Calls);
        advice.Authorization.Decide = (_, _) => EvaluationAdviceAuthorizationDisposition.Allowed;
        await f.ReopenAsync();

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    [Fact]
    public async Task BudgetExhausted_PrepareResponseLost_ReopensOriginalReceiptWithoutAdviceProducer()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateExhaustedAdviceAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        ExecutionVerificationPreparedOutcome original = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared);
        AgentExecutionSnapshot pending = await f.CurrentAsync();
        Assert.Null(pending.Terminalization);
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(pending).State);
        string slot = JsonSerializer.Serialize(Slot(pending));
        Assert.Equal(1, advice.Model.Calls);
        int authorizationCalls = advice.Authorization.Calls;

        await f.ReopenWithoutAdditionalConfigurationAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);

        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(original.Request, after.Terminalization!.Request);
        Assert.Equal(slot, JsonSerializer.Serialize(Slot(after)));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Equal(authorizationCalls, advice.Authorization.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.Confirms);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        await AssertExhaustedExecutionUnchangedAsync(f, before);
    }

    private static async Task<VerificationFeedbackFixture> CreateExhaustedAdviceAsync(AdviceHarness advice, int total = 9)
    {
        VerificationFeedbackFixture fixture = await VerificationFeedbackFixture.CreateAsync(total,
            configureKernel: builder => builder.WithExecutionEvaluationAdvice(advice.Inputs, advice.Authorization,
                new SingleSubmissionModelTransport()).WithExecutionEvaluationAdviceModelForTesting(advice.Model),
            configureBudget: budget => budget with
            {
                VerificationFeedbackPolicy = budget.VerificationFeedbackPolicy! with
                {
                    BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1
                },
                EvaluationAdvicePolicy = new("evidence-advice", "v1", "compare-stored-evidence", "isolated-test", "outbound-grant", "v1")
            }, budgetExhaustion: true);
        advice.Inputs.Host = fixture.Host;
        return fixture;
    }

    private static async Task AssertExhaustedExecutionUnchangedAsync(VerificationFeedbackFixture f, AgentExecutionSnapshot before)
    {
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(8, f.Model.Calls);
        Assert.Equal(8, f.Tool.Calls);
        Assert.Equal(8, after.IterationBudget!.RunIterationLimit);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget));
        Assert.Equal(JsonSerializer.Serialize(before.IterationBudget!.Reservations), JsonSerializer.Serialize(after.IterationBudget.Reservations));
        Assert.Equal(before.References.RunIds.ToArray(), after.References.RunIds.ToArray());
        Assert.Empty(after.Continuations);
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        Assert.Equal(before.Admission!.RunId, job.JobId);
        AgentRunResult result = Assert.IsType<AgentRunResult>(await ((IAgentRunJobStore)f.Store).GetResultAsync(job.JobId));
        Assert.Equal(GoalContinuityStopReason.BudgetExhausted, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
    }
}
