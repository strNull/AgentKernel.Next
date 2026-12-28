using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerifiedBudgetContinuationAtomicGateTests
{
    [Theory]
    [InlineData(ExecutionContinuationIntent.NormalResume)]
    [InlineData(ExecutionContinuationIntent.BudgetSegment)]
    public async Task ExhaustedBoundary_RejectsDirectStoreBypassWithoutAllocating(ExecutionContinuationIntent intent)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.BudgetExhausted,
            before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);
        ExecutionContinuationBindRequest request = Request(before, f.Agent, intent);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task DirectBudgetEntry_RequiresVerificationBeforeAllocation()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        ExecutionBudgetAdvanceResult result = await f.Kernel.TryAdvanceBudgetSegmentAsync(new(
            before.Scope, before.Record.AgentExecutionId, before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.IneligibleBoundary, result.Disposition);
        Assert.Contains("budget.verification_required", result.Issues ?? []);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(99)]
    public async Task MissingOrUnknownReturnedStamp_FailsClosedInsideAtomicRules(int? stamp)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentExecutionSnapshot malformed = WithBoundary(before,
            stamp is null ? null : (ExecutionVerificationBoundaryKind)stamp.Value);
        ExecutionContinuationBindRequest request = Request(malformed, f.Agent, ExecutionContinuationIntent.NormalResume);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            ExecutionContinuationRules.Bind(malformed, request).Outcome);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FeedbackRequiresPositiveReadinessAndNovelObservationProof(bool readiness, bool observations)
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        ExecutionContinuationBindRequest request = Request(before, f.Agent,
            ExecutionContinuationIntent.VerificationFeedback, readiness, observations);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task BoundFeedback_RetainsProofAndIdempotentIdentityAcrossReopen()
    {
        await using VerificationFeedbackFixture f = await CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        ExecutionContinuationBindRequest request = Request(before, f.Agent, ExecutionContinuationIntent.VerificationFeedback);
        ExecutionContinuationWriteResult bound = await f.Store.TryBindContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(bound.Snapshot!));
        await f.ReopenAsync();
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent,
            (await f.Store.TryBindContinuationAsync(request)).Outcome);
        AgentExecutionSnapshot reopened = await f.CurrentAsync();
        Assert.Equal(JsonSerializer.Serialize(bound.Snapshot), JsonSerializer.Serialize(reopened));
        Assert.Single(reopened.Continuations);
        Assert.NotNull(reopened.IterationBudget);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(reopened.IterationBudget));
        Assert.Single(reopened.IterationBudget.Reservations[^1].PredecessorObservationFingerprints);
        Assert.Single(await f.JobsAsync());

        ExecutionRunBudgetReservation[] removedProof = reopened.IterationBudget.Reservations.ToArray();
        removedProof[^1] = removedProof[^1] with { PredecessorObservationFingerprints = [] };
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(reopened with
        { IterationBudget = reopened.IterationBudget with { Reservations = removedProof } }));
    }

    [Fact]
    public async Task OtherReturnedBoundary_RetainsExplicitNormalResume()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(budgetExhaustion: false);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.Other,
            before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);
        ExecutionContinuationBindRequest request = Request(before, f.Agent, ExecutionContinuationIntent.NormalResume);
        ExecutionContinuationWriteResult bound = await f.Store.TryBindContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(bound.Snapshot!));
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task OtherReturnedBoundary_RejectsDirectRawBudgetSegment()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(budgetExhaustion: false);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.Other,
            before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);
        ExecutionContinuationBindRequest request = Request(before, f.Agent, ExecutionContinuationIntent.BudgetSegment);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task MutatedJobExhaustionTag_CannotBypassVerificationThroughBudgetFallback()
    {
        await using VerificationFeedbackFixture f = await CreateAsync(budgetExhaustion: false);
        AgentExecutionSnapshot before = await f.StartAsync();
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        AgentRunResult original = (await ((IAgentRunJobStore)f.Store).GetResultAsync(job.JobId))!;
        Assert.Equal(GoalContinuityStopReason.NeedVerification, original.GoalContinuity!.StopReason);
        Assert.Equal(ExecutionVerificationBoundaryKind.Other,
            before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);

        // Change only the disposable fixture's result tag. The sealed checkpoint and its stamp
        // still describe NeedVerification, so the driver's public fallback must remain inert.
        string path = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-job-results"), "*.json"));
        JsonObject document = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        document["Result"]!["GoalContinuity"]!["StopReason"] = (int)GoalContinuityStopReason.BudgetExhausted;
        await File.WriteAllTextAsync(path, document.ToJsonString());

        Assert.Equal(ExecutionVerificationAdvanceDisposition.IneligibleBoundary, (await f.AdvanceAsync(before)).Disposition);
        ExecutionBudgetAdvanceResult fallback = await f.Kernel.TryAdvanceBudgetSegmentAsync(new(
            before.Scope, before.Record.AgentExecutionId, before.Record.Version, before.AcceptedExitReceipt.ExitReceiptId));
        Assert.Equal(ExecutionBudgetAdvanceDisposition.IneligibleBoundary, fallback.Disposition);
        Assert.Contains("budget.verification_required", fallback.Issues ?? []);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    private static Task<VerificationFeedbackFixture> CreateAsync(bool budgetExhaustion = true) =>
        VerificationFeedbackFixture.CreateAsync(total: 24, budgetExhaustion: budgetExhaustion,
            configureBudget: budget => budget with
            {
                VerificationFeedbackPolicy = budget.VerificationFeedbackPolicy! with
                { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
            });

    private static ExecutionContinuationBindRequest Request(AgentExecutionSnapshot snapshot, AgentProfile agent,
        ExecutionContinuationIntent intent, bool readiness = true, bool observations = true)
    {
        ExecutionIterationBudgetState budget = snapshot.IterationBudget!;
        RunExitReceipt exit = snapshot.AcceptedExitReceipt!;
        ExecutionVerificationFeedback? feedback = null;
        if (intent == ExecutionContinuationIntent.VerificationFeedback)
        {
            ExecutionVerificationRequest verification = ExecutionVerificationFeedbackRules.CreateRequest(snapshot)!;
            ExecutionVerificationFeedbackPolicy policy = verification.Policy;
            ExecutionVerificationEvidenceManifest manifest = new(verification.VerificationRequestId, "pending",
                ExecutionVerificationFeedbackRules.CriteriaIdentity(policy), verification.ControlChainIdentity,
                [new("trusted-observer", "observation", "v1", snapshot.Scope, snapshot.Record.AgentExecutionId,
                    exit.RunId, "target", "target-v1", "content-digest", "causal-coverage",
                    policy.ObservationGrantRef, policy.ObservationGrantRevision)]);
            manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
            feedback = new(verification, ExecutionVerificationConclusion.NotSatisfied,
                new(policy.VerifierAuthority, "verification-record", "v1", "verification-content"),
                manifest, "new-positive-observation", "The same authorized stage remains incomplete.")
            {
                ContinuationReadiness = readiness
                    ? ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue : null
            };
        }
        string requestId = intent switch
        {
            ExecutionContinuationIntent.VerificationFeedback => ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(feedback!.Request),
            ExecutionContinuationIntent.BudgetSegment => ExecutionIterationBudgetRules.CreateSegmentRequestId(
                snapshot.Scope, snapshot.Record.AgentExecutionId, budget.PolicyFingerprint, exit.ExitReceiptId),
            _ => "direct-normal-resume"
        };
        string runId = "run-" + requestId;
        ExecutionVerificationFeedbackRef? reference = feedback is null ? null : ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
        ExecutionBudgetBinding binding = new(budget.PolicyFingerprint, budget.Environment,
            intent == ExecutionContinuationIntent.NormalResume
                ? new(requestId, runId, "new-control", "v1", "new-control-chain") : budget.Reservations[^1].RealControl,
            budget.StorageReadiness)
        {
            PredecessorObservationFingerprints = observations && intent != ExecutionContinuationIntent.NormalResume
                ? [new string('a', 64)] : []
        };
        AgentRunJobPayload payload = new(requestId, AgentRunJobKind.Run, agent,
            new(snapshot.Scope.SessionId, snapshot.StartPayload!.Payload.RunRequest!.UserMessage,
                snapshot.Record.PrimaryThreadId, Options: new(RunId: runId)
                {
                    GoalContinuity = snapshot.StartPayload.Payload.RunRequest.Options!.GoalContinuity,
                    ExecutionIterationBudget = budget.Policy,
                    VerificationFeedbackRef = reference
                })) { VerificationFeedbackRef = reference };
        return new(requestId, snapshot.Scope, snapshot.Record.AgentExecutionId, snapshot.Record.Version,
            exit.ExitReceiptId, "test-fingerprint-" + requestId, ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy),
            intent, new("admission-" + requestId, "activation-" + requestId, runId) { ActivationPayloadIdentity = "payload" }, payload)
        { BudgetBinding = binding, VerificationFeedback = feedback };
    }

    private static AgentExecutionSnapshot WithBoundary(AgentExecutionSnapshot snapshot, ExecutionVerificationBoundaryKind? kind)
    {
        RunExitReceipt original = snapshot.AcceptedExitReceipt!;
        ExecutionCheckpointBinding checkpoint = original.CheckpointBinding! with { VerificationBoundary = kind };
        RunExitReceipt changed = original with { CheckpointBinding = checkpoint };
        ExecutionBoundaryState boundary = snapshot.Admission!.Boundary!;
        return snapshot with
        {
            AcceptedExitReceipt = changed,
            ExitReceipts = snapshot.ExitReceipts.Select(exit => exit.ExitReceiptId == original.ExitReceiptId ? changed : exit).ToArray(),
            Admission = snapshot.Admission with
            {
                Boundary = boundary with
                {
                    ExitReceipt = changed,
                    ObservedCheckpoint = checkpoint,
                    CheckpointBindings = boundary.CheckpointBindings.Select(value =>
                        value.CheckpointId == checkpoint.CheckpointId ? checkpoint : value).ToArray()
                }
            }
        };
    }
}
