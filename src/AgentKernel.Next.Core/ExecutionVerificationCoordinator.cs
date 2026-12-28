using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>One bounded stored-evidence decision, dispatched only by the existing execution driver.
/// Host callbacks run outside Kernel locks; they never receive an execution capability.</summary>
internal sealed class ExecutionVerificationCoordinator(IAgentExecutionIterationBudgetStore store,
    AgentExecutionContinuationCoordinator continuation, AgentExecutionBoundaryCoordinator boundary,
    ExecutionBudgetAuthority authority, IAgentRunJobStore jobs, IApprovalStore approvals,
    IToolExecutionStateStore tools, IExecutionOutcomeVerificationProvider provider,
    IExecutionVerifiedOutcomeHost outcomeHost,
    Func<AgentExecutionTerminalizationRequest, CancellationToken, Task<AgentExecutionTerminalizationResult>> terminalize,
    Func<AgentExecutionScope, string, string, CancellationToken, Task<AgentExecutionTerminalizationResult>> diagnose,
    ExecutionEvaluationAdviceProducer? adviceProducer = null)
{
    private readonly ConcurrentDictionary<(AgentExecutionScope Scope, string ExecutionId), byte> _inFlight = new();

    internal async Task<ExecutionVerificationAdvanceResult> AdvanceAsync(ExecutionVerificationAdvanceRequest request,
        CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) || request.ExpectedExecutionVersion < 1 ||
            string.IsNullOrWhiteSpace(request.PredecessorExitReceiptId))
            throw new ArgumentException("An exact verification boundary is required.", nameof(request));
        var key = (request.Scope, request.AgentExecutionId);
        if (!_inFlight.TryAdd(key, 0)) return Result(ExecutionVerificationAdvanceDisposition.Unknown, "verification.in_flight");
        try
        {
            AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (current is null || current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId ||
                !ExecutionIterationBudgetRules.ValidateSnapshot(current))
                return Result(ExecutionVerificationAdvanceDisposition.Unknown, "verification.execution_unavailable");
            if (current.IterationBudget?.Policy.VerificationFeedbackPolicy is null)
                return Result(ExecutionVerificationAdvanceDisposition.NotOptedIn, "verification.not_enrolled");
            if (store is not IAgentExecutionVerificationFeedbackStore)
                return Result(ExecutionVerificationAdvanceDisposition.Unknown, "verification.store_unavailable");

            // Bound delivery is recovered before consulting the Host. Its immutable feedback, plan,
            // original version and reservation are already durable, including after ReserveSuccessor.
            ExecutionContinuationRecord[] owners = current.Continuations.Where(x =>
                x.PredecessorExitReceiptId == request.PredecessorExitReceiptId).ToArray();
            if (owners.Length > 0)
            {
                if (owners.Length != 1 || owners[0].Intent != ExecutionContinuationIntent.VerificationFeedback ||
                    owners[0].ExpectedExecutionVersion != request.ExpectedExecutionVersion ||
                    owners[0].VerificationFeedback is not { } existingFeedback ||
                    !ExecutionVerificationFeedbackRules.ValidateFeedback(existingFeedback) ||
                    !AgentExecutionContinuationCoordinator.PayloadIsValid(current, owners[0]))
                    return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.operation_conflict");
                AgentRunJobPayload source = current.ContinuationPayloads.Single(x => x.RequestId == owners[0].RequestId).Payload;
                return await ContinueAsync(new(request.Scope, request.AgentExecutionId, owners[0].RequestId,
                    owners[0].ExpectedExecutionVersion, owners[0].PredecessorExitReceiptId,
                    owners[0].Intent, source.Agent, source.RunRequest) { VerificationFeedback = existingFeedback }, cancellationToken);
            }

            ExecutionVerificationRequest? verification = ExecutionVerificationFeedbackRules.CreateRequest(
                current, request.ExpectedExecutionVersion, request.PredecessorExitReceiptId);
            if (verification is null)
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.request_invalid");
            // This read MUST precede the general authorization/GoalContext providers: the original
            // prepared outcome is itself a pending terminal intent and intentionally blocks those gates.
            ExecutionVerificationPreparedOutcomeResult prepared = Freeze(await BoundedAsync(
                token => outcomeHost.GetPreparedOutcomeAsync(verification, token), cancellationToken));
            if (prepared.Disposition == ExecutionVerificationPreparedOutcomeDisposition.Prepared)
                return await SubmitPreparedAsync(current, verification, prepared.Outcome, cancellationToken);
            if (prepared.Disposition != ExecutionVerificationPreparedOutcomeDisposition.Absent || prepared.Outcome is not null)
                return Result(prepared.Disposition == ExecutionVerificationPreparedOutcomeDisposition.Conflict
                    ? ExecutionVerificationAdvanceDisposition.Conflict : ExecutionVerificationAdvanceDisposition.Unknown,
                    "verification.prepared_lookup_unavailable");

            if (!MatchesBoundary(current, verification))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.boundary_changed");
            if (!await IsSafeBoundaryAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.IneligibleBoundary, "verification.boundary_ineligible");
            await authority.VerifyVerificationAsync(current, verification, cancellationToken);
            if (!await IsUnchangedAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.boundary_changed");

            AdviceProductionCheck? adviceCheck = null;
            if (current.IterationBudget.EvaluationAdviceSlot is { State: not ExecutionEvaluationAdviceState.Unused } existingAdvice)
                adviceCheck = ExecutionEvaluationAdviceProducer.Existing(existingAdvice, verification);
            else if (current.IterationBudget.Policy.EvaluationAdvicePolicy is not null && adviceProducer is not null)
            {
                adviceCheck = await adviceProducer.ProduceAsync(current, verification, ReadAuthorizedAdviceBoundaryAsync, cancellationToken);
                if (adviceCheck.Conflict)
                    return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.evaluation_input_conflict");
                current = await ReadAuthorizedAdviceBoundaryAsync(verification, cancellationToken);
                if (current is null)
                    return Result(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, "verification.boundary_changed");
            }
            if (adviceCheck?.Conflict == true)
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.evaluation_input_conflict");
            ExecutionVerificationEvaluationResult evaluated = await BoundedAsync(
                token => provider.GetOrEvaluateStoredEvidenceAsync(verification, token), cancellationToken);
            if (evaluated.Disposition != ExecutionVerificationEvaluationDisposition.Available || evaluated.Feedback is not { } feedback)
                return Result(evaluated.Disposition == ExecutionVerificationEvaluationDisposition.Conflict
                    ? ExecutionVerificationAdvanceDisposition.Conflict : ExecutionVerificationAdvanceDisposition.Unknown,
                    "verification.record_unavailable");
            if (adviceCheck?.Conflict == true || !Same(feedback.Request, verification) || !ExecutionVerificationFeedbackRules.ValidateFeedback(feedback) ||
                adviceCheck?.ExpectedManifestIdentity is { } expectedManifest && feedback.Manifest.ManifestIdentity != expectedManifest)
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.record_invalid");
            // Validate the Host's available envelope before invoking its strict deserializer; a
            // contradictory record is a conflict, rather than an unavailable observation source.
            feedback = Freeze(feedback);
            // The callback may race pause, control, environment and original authority changes.
            if (!await IsUnchangedAsync(current, cancellationToken) || !await IsSafeBoundaryAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.boundary_changed");
            await authority.VerifyVerificationAsync(current, verification, cancellationToken);
            if (!await IsUnchangedAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.boundary_changed");

            var latestAdviceBoundary = await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
            if (latestAdviceBoundary is null || !ExecutionIterationBudgetRules.ValidateSnapshot(latestAdviceBoundary) ||
                !MatchesBoundary(latestAdviceBoundary, verification) ||
                !AdviceManifestMatches(latestAdviceBoundary, verification, feedback.Manifest.ManifestIdentity))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.evaluation_input_conflict");

            if (feedback.Conclusion == ExecutionVerificationConclusion.Indeterminate)
                return Result(ExecutionVerificationAdvanceDisposition.Indeterminate, "verification.indeterminate");
            if (feedback.Conclusion == ExecutionVerificationConclusion.Satisfied)
            {
                prepared = Freeze(await BoundedAsync(token => outcomeHost.PrepareAsync(Freeze(feedback), token), cancellationToken));
                if (prepared.Disposition != ExecutionVerificationPreparedOutcomeDisposition.Prepared || prepared.Outcome is null ||
                    !Same(prepared.Outcome.Feedback, feedback))
                    return Result(prepared.Disposition == ExecutionVerificationPreparedOutcomeDisposition.Unavailable
                        ? ExecutionVerificationAdvanceDisposition.Unknown : ExecutionVerificationAdvanceDisposition.Conflict,
                        "verification.prepare_invalid");
                return await SubmitPreparedAsync(current, verification, prepared.Outcome, cancellationToken);
            }

            // Existing enrollment remains terminal-only even with spare total budget.
            if (await continuation.IsTerminalOnlyVerificationBoundaryAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.NotSatisfied, "verification.terminal_only_not_satisfied");
            bool verifiedBudgetBoundary = await continuation.IsVerifiedBudgetContinuationBoundaryAsync(current, cancellationToken);
            if (!verifiedBudgetBoundary && !await continuation.IsVerificationBoundaryAsync(current, cancellationToken))
                return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.boundary_changed");

            // Absence of evidence is not permission to gather more. The trusted Host must
            // positively attest same-stage readiness; the Kernel still proves actual novelty.
            if (verifiedBudgetBoundary && feedback.ContinuationReadiness !=
                ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue)
                return Result(ExecutionVerificationAdvanceDisposition.NotSatisfied, "verification.continuation_not_ready");

            ExecutionIterationBudgetState budget = current.IterationBudget!;
            if ((long)ExecutionIterationBudgetRules.ReservedIterationSlots(budget) + budget.RunIterationLimit > budget.Policy.MaxTotalIterationSlots)
                return Result(ExecutionVerificationAdvanceDisposition.BudgetLimitReached, "verification.limit_reached");
            if (!ExecutionVerificationFeedbackRules.HasNovelFeedback(current, feedback))
                return Result(ExecutionVerificationAdvanceDisposition.NoProgress, "verification.no_progress");
            if (verifiedBudgetBoundary &&
                (await authority.ReadVerificationContinuationObservationsAsync(current, cancellationToken)).Count == 0)
                return Result(ExecutionVerificationAdvanceDisposition.NoProgress, "verification.no_new_observation");
            ExecutionRunBudgetReservation prior = budget.Reservations.Single(x => x.RunId == verification.RunId);
            AgentRunJobPayload anchor = prior.RealControl.SourceRequestId == current.Start!.RequestId ? current.StartPayload!.Payload :
                current.ContinuationPayloads.Single(x => x.RequestId == prior.RealControl.SourceRequestId).Payload;
            AgentRunJobPayload initial = current.StartPayload!.Payload;
            AgentRunRequest original = initial.RunRequest!;
            AgentRunRequest next = original with
            {
                UserMessage = anchor.RunRequest!.UserMessage,
                Options = original.Options! with { RunId = null, ExecutionAdmission = null }
            };
            return await ContinueAsync(new(request.Scope, request.AgentExecutionId,
                ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(verification), verification.ExpectedExecutionVersion,
                verification.AcceptedExitReceiptId, ExecutionContinuationIntent.VerificationFeedback, initial.Agent, next)
                { VerificationFeedback = feedback }, cancellationToken);
        }
        catch (ExecutionBudgetAuthorizationException exception)
        {
            return Result(exception.Disposition == ExecutionContinuationAuthorizationDisposition.Conflict
                ? ExecutionVerificationAdvanceDisposition.Conflict : ExecutionVerificationAdvanceDisposition.AuthorizationDenied,
                "verification.authorization_blocked");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(ExecutionVerificationAdvanceDisposition.Unknown, "verification.callback_timeout");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Writes may already have committed. Never generate a replacement request or expose source content.
            return Result(ExecutionVerificationAdvanceDisposition.Unknown, "verification.unavailable");
        }
        finally { _inFlight.TryRemove(key, out _); }
    }

    private async Task<ExecutionVerificationAdvanceResult> SubmitPreparedAsync(AgentExecutionSnapshot original,
        ExecutionVerificationRequest verification, ExecutionVerificationPreparedOutcome? outcome, CancellationToken cancellationToken)
    {
        if (!ValidPrepared(original, verification, outcome))
            return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.prepared_identity_invalid");
        AgentExecutionTerminalizationRequest request = outcome!.Request;
        AgentExecutionTerminalizationResult result = await diagnose(request.Scope, request.AgentExecutionId, request.RequestId, cancellationToken);
        if (result.Disposition is AgentExecutionTerminalizationDisposition.Committed or AgentExecutionTerminalizationDisposition.Idempotent)
            return await ConfirmAsync(outcome, result, cancellationToken);
        if (result.Disposition != AgentExecutionTerminalizationDisposition.NotFound)
            return new(ExecutionVerificationAdvanceDisposition.Unknown, Terminalization: result, Issues: ["verification.terminal_receipt_unknown"]);

        AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (current is null || !MatchesBoundary(current, verification) || !await IsSafeBoundaryAsync(current, cancellationToken))
            return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.prepared_boundary_changed");
        if (!AdviceManifestMatches(current, verification, outcome.Feedback.Manifest.ManifestIdentity))
            return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.prepared_evaluation_input_conflict");
        // Only configuration checks here. Neither this path nor its purpose-limited Host authorization
        // calls the general continuation/GoalContext provider or grants permission to execute work.
        authority.RequireVerificationConfiguration(current);
        PreparedTerminalizationAuthorizationContext context = new(outcome);
        string contextIdentity = context.ContextIdentity;
        PreparedTerminalizationAuthorizationResult authorized = await BoundedAsync(
            token => outcomeHost.AuthorizePreparedSubmissionAsync(Freeze(context), token), cancellationToken);
        if (authorized.ContextIdentity != contextIdentity ||
            authorized.Disposition != PreparedTerminalizationAuthorizationDisposition.Allowed)
            return Result(authorized.Disposition == PreparedTerminalizationAuthorizationDisposition.Conflict
                ? ExecutionVerificationAdvanceDisposition.Conflict : ExecutionVerificationAdvanceDisposition.AuthorizationDenied,
                "verification.prepared_authorization_blocked");
        authority.RequireVerificationConfiguration(current);
        if (!await IsUnchangedAsync(current, cancellationToken) || !await IsSafeBoundaryAsync(current, cancellationToken))
            return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.prepared_boundary_changed");
        var latest = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (latest is null || !ExecutionIterationBudgetRules.ValidateSnapshot(latest) ||
            !MatchesBoundary(latest, verification) ||
            !AdviceManifestMatches(latest, verification, outcome.Feedback.Manifest.ManifestIdentity))
            return Result(ExecutionVerificationAdvanceDisposition.Conflict, "verification.prepared_evaluation_input_conflict");
        result = await terminalize(request, cancellationToken);
        if (result.Disposition is AgentExecutionTerminalizationDisposition.Committed or AgentExecutionTerminalizationDisposition.Idempotent)
        {
            // A positive submit response alone is not a durable receipt. Read the original operation.
            result = await diagnose(request.Scope, request.AgentExecutionId, request.RequestId, cancellationToken);
            return await ConfirmAsync(outcome, result, cancellationToken);
        }
        return new(result.Disposition switch
        {
            AgentExecutionTerminalizationDisposition.Conflict => ExecutionVerificationAdvanceDisposition.Conflict,
            AgentExecutionTerminalizationDisposition.NeedReconciliation => ExecutionVerificationAdvanceDisposition.NeedReconciliation,
            _ => ExecutionVerificationAdvanceDisposition.Unknown
        }, Terminalization: result, Issues: ["verification.terminalization_unconfirmed"]);
    }

    private async Task<ExecutionVerificationAdvanceResult> ConfirmAsync(ExecutionVerificationPreparedOutcome outcome,
        AgentExecutionTerminalizationResult result, CancellationToken cancellationToken)
    {
        if (result.Disposition is not (AgentExecutionTerminalizationDisposition.Committed or AgentExecutionTerminalizationDisposition.Idempotent) ||
            result.Snapshot?.Terminalization is not { } receipt || !Same(receipt.Request, outcome.Request) ||
            result.Snapshot.Scope != outcome.Request.Scope || result.Snapshot.Record.AgentExecutionId != outcome.Request.AgentExecutionId ||
            ExecutionTerminalizationValidator.EvaluateExisting(result.Snapshot, outcome.Request)?.Disposition != AgentExecutionTerminalizationDisposition.Idempotent)
            return new(ExecutionVerificationAdvanceDisposition.Unknown, Terminalization: result, Issues: ["verification.terminal_receipt_mismatch"]);
        await BoundedAsync(async token => { await outcomeHost.ConfirmCommittedAsync(Freeze(outcome), receipt, token); return true; }, cancellationToken);
        return new(ExecutionVerificationAdvanceDisposition.Succeeded, Terminalization: result);
    }

    private static bool ValidPrepared(AgentExecutionSnapshot current, ExecutionVerificationRequest verification,
        ExecutionVerificationPreparedOutcome? outcome) => outcome is not null &&
        !string.IsNullOrWhiteSpace(outcome.HostOperationRef) && outcome.HostOperationRef.Length <= 4096 &&
        !string.IsNullOrWhiteSpace(outcome.HostBindingIdentity) && outcome.HostBindingIdentity.Length <= 4096 &&
        ExecutionVerificationFeedbackRules.ValidateFeedback(outcome.Feedback) && Same(outcome.Feedback.Request, verification) &&
        outcome.Feedback.Conclusion == ExecutionVerificationConclusion.Satisfied &&
        ExecutionTerminalizationValidator.ValidateIdentity(outcome.Request) is null &&
        outcome.Request.Scope == verification.Scope && outcome.Request.AgentExecutionId == verification.AgentExecutionId &&
        outcome.Request.ExpectedExecutionVersion == verification.ExpectedExecutionVersion &&
        outcome.Request.AcceptedExitReceiptId == verification.AcceptedExitReceiptId &&
        outcome.Request.HostVerdict.Outcome == AgentExecutionTerminalOutcome.Succeeded &&
        outcome.Request.HostVerdict.GoalAnchorRef == current.Record.GoalAnchorRef &&
        outcome.Request.HostVerdict.VerificationRef == outcome.Feedback.VerificationRef;

    private async Task<ExecutionVerificationAdvanceResult> ContinueAsync(AgentExecutionContinuationRequest operation,
        CancellationToken cancellationToken)
    {
        AgentExecutionContinuationResult result = await continuation.ContinueVerificationFeedbackAsync(operation, cancellationToken);
        AgentExecutionSnapshot? final = await store.GetAsync(operation.Scope, operation.AgentExecutionId, cancellationToken);
        VerificationFeedbackActivationProof? proof = final is null || result.Request is null ? null :
            ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(final, result.Request.Plan.AdmissionId);
        return new(result.Disposition switch
        {
            AgentExecutionContinuationDisposition.JobSubmitted => ExecutionVerificationAdvanceDisposition.JobSubmitted,
            AgentExecutionContinuationDisposition.NeedReconciliation => ExecutionVerificationAdvanceDisposition.NeedReconciliation,
            AgentExecutionContinuationDisposition.Conflict => ExecutionVerificationAdvanceDisposition.Conflict,
            _ => ExecutionVerificationAdvanceDisposition.Unknown
        }, proof, result.Job, Issues: result.Issues);
    }

    private async Task<bool> IsSafeBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        (await continuation.IsVerificationBoundaryAsync(current, cancellationToken) ||
            await continuation.IsTerminalOnlyVerificationBoundaryAsync(current, cancellationToken) ||
            await continuation.IsVerifiedBudgetContinuationBoundaryAsync(current, cancellationToken)) &&
        await boundary.VerifyAcceptedCheckpointAsync(current, cancellationToken) &&
        (await new ExecutionBoundaryAuthorityReader(jobs, approvals, tools).InspectAsync(
            current, current.References, null, false, cancellationToken)).IsSafe;

    private async Task<bool> IsUnchangedAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        var latest = await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
        return latest is not null && ExecutionIterationBudgetRules.ValidateSnapshot(current) &&
            ExecutionIterationBudgetRules.ValidateSnapshot(latest) &&
            Same(ExecutionIterationBudgetRules.WithoutAdviceProgress(current), ExecutionIterationBudgetRules.WithoutAdviceProgress(latest));
    }

    internal Task<ExecutionEvaluationAdviceQueryResult> QueryAdviceAsync(ExecutionVerificationRequest request,
        string manifestIdentity, CancellationToken cancellationToken) =>
        ExecutionEvaluationAdviceProducer.QueryAsync(request, manifestIdentity, ReadAuthorizedAdviceBoundaryAsync, cancellationToken);

    private static bool AdviceManifestMatches(AgentExecutionSnapshot snapshot, ExecutionVerificationRequest request, string manifest)
    {
        var advice = snapshot.IterationBudget?.EvaluationAdviceSlot;
        if (advice is null || advice.State == ExecutionEvaluationAdviceState.Unused) return true;
        var check = ExecutionEvaluationAdviceProducer.Existing(advice, request);
        return !check.Conflict && (check.ExpectedManifestIdentity is null || check.ExpectedManifestIdentity == manifest);
    }

    private async Task<AgentExecutionSnapshot?> ReadAuthorizedAdviceBoundaryAsync(ExecutionVerificationRequest request,
        CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (current is null || !ExecutionIterationBudgetRules.ValidateSnapshot(current) || !MatchesBoundary(current, request) ||
            !Same(ExecutionVerificationFeedbackRules.CreateRequest(current, request.ExpectedExecutionVersion, request.AcceptedExitReceiptId), request) ||
            !await IsSafeBoundaryAsync(current, cancellationToken)) return null;
        await authority.VerifyVerificationAsync(current, request, cancellationToken);
        return await IsUnchangedAsync(current, cancellationToken) ? current : null;
    }

    private static bool MatchesBoundary(AgentExecutionSnapshot current, ExecutionVerificationRequest request) =>
        current.Scope == request.Scope && current.Record.AgentExecutionId == request.AgentExecutionId &&
        current.Record.Version == request.ExpectedExecutionVersion && current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
        current.AcceptedExitReceipt?.ExitReceiptId == request.AcceptedExitReceiptId &&
        current.AcceptedExitReceipt.CommittedExecutionVersion == request.ExpectedExecutionVersion &&
        current.Admission?.AdmissionId == request.AdmissionId && current.Admission.RunId == request.RunId &&
        current.Admission.ActivationReceipt?.ActivationId == request.ActivationId;

    private static bool Same<T>(T left, T right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static T Freeze<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> callback, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await callback(deadline.Token).WaitAsync(deadline.Token);
    }
    private static ExecutionVerificationAdvanceResult Result(ExecutionVerificationAdvanceDisposition disposition, string issue) =>
        new(disposition, Issues: [issue]);
}
