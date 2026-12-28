using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class ExecutionIterationBudgetCodecTests
{
    [Theory]
    [InlineData(ExecutionEvaluationAdviceState.Unused)]
    [InlineData(ExecutionEvaluationAdviceState.Charged)]
    [InlineData(ExecutionEvaluationAdviceState.Unknown)]
    public void ExternalInput_SameRunRetainsOriginalReservationAndLifetimeAdviceSlot(ExecutionEvaluationAdviceState state)
    {
        var (snapshot, request) = ExternalInputBudgetFixture(state);
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(snapshot));
        Assert.True(ExecutionIterationBudgetRules.TryBindContinuation(snapshot, request,
            request.ExpectedExecutionVersion + 1, out var after));
        Assert.Same(snapshot.IterationBudget, after);
        Assert.Same(snapshot.IterationBudget!.EvaluationAdviceSlot, after!.EvaluationAdviceSlot);
        Assert.Single(after.Reservations);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(after));
        Assert.Equal(snapshot.IterationBudget.Reservations[0].RealControl, request.BudgetBinding!.RealControl);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("call")]
    [InlineData("checkpoint")]
    [InlineData("new-control")]
    [InlineData("legacy-schema")]
    [InlineData("new-reservation")]
    public void ExternalInput_CannotReplaceRunSourceControlOrCreateBudgetReservation(string change)
    {
        var (snapshot, request) = ExternalInputBudgetFixture(ExecutionEvaluationAdviceState.Unknown);
        var input = request.Payload.ExternalInputResumeRequest!;
        request = change switch
        {
            "run" => request with { Plan = request.Plan with { RunId = "another-run" } },
            "call" => request with { Payload = request.Payload with { ExternalInputResumeRequest = input with
                { Submission = input.Submission with { SourceToolCallId = "another-call" } } } },
            "checkpoint" => request with { Payload = request.Payload with { ExternalInputResumeRequest = input with
                { Submission = input.Submission with { CheckpointDigest = "changed" } } } },
            "new-control" => request with { BudgetBinding = request.BudgetBinding! with
                { RealControl = request.BudgetBinding.RealControl with { SourceRequestId = "response-is-not-new-goal" } } },
            "legacy-schema" => request with { Schema = ExecutionIterationBudgetRules.GetContinuationSchema(snapshot.IterationBudget!.Policy) },
            "new-reservation" => request with { Intent = ExecutionContinuationIntent.NormalResume },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        Assert.False(ExecutionIterationBudgetRules.TryBindContinuation(snapshot, request,
            request.ExpectedExecutionVersion + 1, out _));
        Assert.Equal(ExecutionEvaluationAdviceState.Unknown, snapshot.IterationBudget!.EvaluationAdviceSlot!.State);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(snapshot.IterationBudget));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(7, false)]
    [InlineData(int.MaxValue, false)]
    public void ExternalInput_OriginalCheckpointIterationMustHaveRemainingRunSlots(int iteration, bool expected)
    {
        var (snapshot, request) = ExternalInputBudgetFixture(ExecutionEvaluationAdviceState.Unused, iteration);
        Assert.Equal(expected, ExecutionIterationBudgetRules.TryBindContinuation(snapshot, request,
            request.ExpectedExecutionVersion + 1, out _));
    }

    [Fact]
    public void ExternalInput_ProjectionKeepsInputSeparateFromOriginalGoalControl()
    {
        var (snapshot, request) = ExternalInputBudgetFixture(ExecutionEvaluationAdviceState.Unused);
        var submission = request.Payload.ExternalInputResumeRequest!.Submission;
        ManagedExternalInputActivationProof proof = ManagedExternalInputContext.Create(snapshot, request.RequestId,
            request.Plan, submission);
        Assert.Equal("run", proof.SourceRunId);
        Assert.Equal("admission", proof.SourceAdmissionId);
        Assert.Equal(request.Plan.AdmissionId, proof.CurrentAdmissionId);
        Assert.Null(proof.CurrentFence);
        Assert.Equal(ManagedExternalInputRules.SubmissionIdentity(submission), proof.SubmissionIdentity);
        Assert.Equal("start", snapshot.IterationBudget!.Reservations[0].RealControl.SourceRequestId);
        Assert.NotEqual(proof.SubmissionIdentity,
            ManagedExternalInputRules.SubmissionIdentity(submission with { Text = "changed input" }));
    }

    private static (AgentExecutionSnapshot Snapshot, ExecutionContinuationBindRequest Request) ExternalInputBudgetFixture(
        ExecutionEvaluationAdviceState adviceState, int iteration = 1)
    {
        var baseline = EnrolledSnapshot(EnrolledAdvicePolicy());
        var options = baseline.StartPayload!.Payload.RunRequest!.Options! with
            { ManagedExternalInput = ManagedExternalInputPolicy.TextV1 };
        var now = baseline.Record.UpdatedAt;
        var checkpoint = new WorkflowCheckpoint("input-checkpoint", "thread", baseline.Scope.SessionId,
            baseline.Scope.AgentId, iteration, WorkflowCheckpointKind.AwaitingExternalInput, now,
            Metadata: new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.RunId] = "run",
                [ExternalInputMetadataKeys.ExternalInputRequestId] = "input",
                [ExternalInputMetadataKeys.SourceToolCallId] = "control-call"
            });
        var pending = new ExternalInputRequest("input", "run", baseline.Scope.SessionId, "thread", baseline.Scope.AgentId,
            "Synthetic input", new(ExternalInputKind.Text), "control-call", now, checkpoint);
        string digest = ExecutionCheckpointIdentity.Compute(checkpoint);
        var inputRecord = new ManagedExternalInputRecord(pending, ManagedExternalInputRules.RequestIdentity(pending),
            "admission", 3, "activation", digest);
        var refs = new AgentExecutionReferences(["run"], checkpoint.CheckpointId, ["job"], [], [], [], true);
        var exit = new RunExitReceipt("wait-exit", "execution", "admission", 3, "activation", "run", "entry", 9, 10,
            ExecutionExitClassification.WaitingForHumanInput,
            new(checkpoint.CheckpointId, digest, ExecutionCheckpointIdentity.Schema, "run", "activation", "thread"),
            new(refs, []), new(ExecutionControlReferenceKind.ExternalInput, "input"), now) { EntryVersion = 8 };
        var snapshot = baseline with
        {
            Record = baseline.Record with { Version = 10, LifecycleState = AgentExecutionLifecycleState.WaitingForHumanInput },
            Start = baseline.Start! with { Schema = ManagedExternalInputRules.StartSchema(baseline.Start.Schema, ManagedExternalInputPolicy.TextV1) },
            StartPayload = baseline.StartPayload with { Payload = baseline.StartPayload.Payload with
                { RunRequest = baseline.StartPayload.Payload.RunRequest with { Options = options } } },
            ManagedExternalInputs = new(ManagedExternalInputPolicy.TextV1, [inputRecord]),
            References = refs, AcceptedExitReceipt = exit, ExitReceipts = [exit]
        };
        var budget = snapshot.IterationBudget!;
        if (adviceState != ExecutionEvaluationAdviceState.Unused)
        {
            var verification = new ExecutionVerificationRequest(snapshot.Scope, "execution", "start", 10, exit.ExitReceiptId,
                budget.PolicyFingerprint, FeedbackPolicy, budget.Reservations[0].RealControl.ControlChainIdentity,
                "run", "admission", "activation", 8, "entry");
            var context = new EvaluationDispatchContext(verification,
                ExecutionEvaluationAdviceRules.EvaluationId(verification, "manifest", "projection", AdvicePolicy, budget.Environment.Runtime),
                "manifest", "projection", budget.Environment.Runtime, AdvicePolicy);
            snapshot = snapshot with { IterationBudget = budget with { EvaluationAdviceSlot = new(
                adviceState == ExecutionEvaluationAdviceState.Charged ? 2 : 3, adviceState, context, null, false, null, null, now, now) } };
        }
        var binding = new ExecutionBudgetBinding(budget.PolicyFingerprint, budget.Environment,
            budget.Reservations[0].RealControl, budget.StorageReadiness);
        var payload = new AgentRunJobPayload("response", AgentRunJobKind.ResumeExternalInput, baseline.StartPayload.Payload.Agent)
        {
            ExternalInputResumeRequest = new(snapshot.Scope.SessionId, "thread",
                new("input", checkpoint.CheckpointId, digest, "control-call", "Synthetic response"))
            { VerificationFeedbackPolicy = FeedbackPolicy }
        };
        var request = new ExecutionContinuationBindRequest("response", snapshot.Scope, "execution", 10, exit.ExitReceiptId,
            "response-fingerprint", ManagedExternalInputRules.ContinuationSchema(
                ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy), ManagedExternalInputPolicy.TextV1),
            ExecutionContinuationIntent.ExternalInputContinuation,
            new("response-admission", "response-activation", "run") { ActivationPayloadIdentity = "response-payload" }, payload)
        { BudgetBinding = binding };
        return (snapshot, request);
    }
}
