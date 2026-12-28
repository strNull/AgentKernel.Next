using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal enum ExecutionContinuationStage { Bound, Accepted, Reserved, Ready, Activated, Entered, Submitting, JobSubmitted }

/// <summary>Explicit orchestration of existing authorities, not an execution/recovery engine.</summary>
internal sealed class AgentExecutionContinuationCoordinator(
    IAgentExecutionContinuationStore store, AgentExecutionBoundaryCoordinator boundary,
    AgentExecutionAdmissionCoordinator admission, IAgentRunJobStore jobs,
    IAgentRunJobRunner runner, IApprovalStore approvals, IToolExecutionStateStore? tools,
    ExecutionBudgetAuthority? budgetAuthority = null, bool managedInputAvailable = false)
{
    private const string Schema = "execution-continuation-v1";
    internal Func<ExecutionContinuationStage, Task>? Observer { get; set; }

    public async Task<AgentExecutionContinuationResult> ContinueAsync(
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.automatic_origin_requires_budget_entry");
        try { return await ContinueCoreAsync(request, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException && exception is not ArgumentException)
        {
            return Failure(exception is InvalidOperationException ? AgentExecutionContinuationDisposition.Conflict
                : AgentExecutionContinuationDisposition.Unknown, "continuation.operation_unproven");
        }
    }

    internal async Task<AgentExecutionContinuationResult> ContinueBudgetSegmentAsync(
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Intent != ExecutionContinuationIntent.BudgetSegment)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.automatic_origin_required");
        try { return await ContinueCoreAsync(request, cancellationToken, automatic: true); }
        catch (Exception exception) when (exception is not OperationCanceledException && exception is not ArgumentException &&
            exception is not ExecutionBudgetAuthorizationException)
        {
            return Failure(exception is InvalidOperationException ? AgentExecutionContinuationDisposition.Conflict
                : AgentExecutionContinuationDisposition.Unknown, "continuation.automatic_operation_unproven");
        }
    }

    internal async Task<AgentExecutionContinuationResult> ContinueVerificationFeedbackAsync(
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Intent != ExecutionContinuationIntent.VerificationFeedback || request.VerificationFeedback is null)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.verification_origin_required");
        try { return await ContinueCoreAsync(request, cancellationToken, automatic: true); }
        catch (Exception exception) when (exception is not OperationCanceledException && exception is not ArgumentException &&
            exception is not ExecutionBudgetAuthorizationException)
        {
            return Failure(exception is InvalidOperationException ? AgentExecutionContinuationDisposition.Conflict
                : AgentExecutionContinuationDisposition.Unknown, "continuation.verification_operation_unproven");
        }
    }

    private async Task<AgentExecutionContinuationResult> ContinueCoreAsync(
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken, bool automatic = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        // Freeze caller-owned lists/dictionaries before the first asynchronous boundary.
        string? invalid = ValidateRequest(request, automatic);
        if (invalid is not null) return Failure(AgentExecutionContinuationDisposition.Conflict, invalid);
        var frozen = JsonSerializer.Deserialize<ExecutionContinuationPayload>(JsonSerializer.Serialize(
            new ExecutionContinuationPayload(request.ContinuationRequestId, new AgentRunJobPayload(
                request.ContinuationRequestId, JobKind(request.Intent),
                request.Agent, request.RunRequest, request.ApprovalRequest))))!.Payload;
        request = request with
        {
            Agent = frozen.Agent, RunRequest = frozen.RunRequest, ApprovalRequest = frozen.ApprovalResumeRequest,
            VerificationFeedback = request.VerificationFeedback is null ? null :
                JsonSerializer.Deserialize<ExecutionVerificationFeedback>(JsonSerializer.Serialize(request.VerificationFeedback))
        };
        AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (current is null) return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.execution_unavailable");
        if (!ExecutionIterationBudgetRules.ValidateSnapshot(current))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.budget_state_invalid");
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "execution.terminal");
        if (IsRunIntent(request.Intent) && request.RunRequest is { } run)
        {
            GoalContinuityOptions? policy = null;
            if (current.Start is { } start)
            {
                if (!AgentExecutionStartCoordinator.PayloadIsValid(current, start))
                    return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.start_payload_changed");
                policy = current.StartPayload!.Payload.RunRequest!.Options?.GoalContinuity;
            }
            if (run.Options?.GoalContinuity is { } requestedPolicy && requestedPolicy != policy)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.goal_continuity_policy_conflict");
            ExecutionIterationBudgetPolicy? budgetPolicy = current.IterationBudget?.Policy;
            ManagedExternalInputPolicy? inputPolicy = current.ManagedExternalInputs?.Policy;
            ExecutionStageHandoffPolicy? stageHandoffPolicy = ExecutionStageHandoffRules.GetPolicy(current);
            if (run.Options?.StageHandoff is { } requestedHandoff && requestedHandoff != stageHandoffPolicy)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.stage_handoff_enrollment_conflict");
            if (run.Options?.ManagedExternalInput is { } requestedInput && requestedInput != inputPolicy)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.external_input_enrollment_conflict");
            if (run.Options?.ExecutionIterationBudget is { } requestedBudget && requestedBudget != budgetPolicy)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.iteration_budget_policy_conflict");
            if (policy is not null || budgetPolicy is not null || inputPolicy is not null || stageHandoffPolicy is not null)
            {
                // Normalize before fingerprinting so an omitted policy retries the exact
                // immutable Start policy. Do not materialize Options for legacy opt-out.
                request = request with
                {
                    RunRequest = run with { Options = (run.Options ?? new()) with
                        { GoalContinuity = policy, ExecutionIterationBudget = budgetPolicy, ManagedExternalInput = inputPolicy,
                          StageHandoff = stageHandoffPolicy } }
                };
            }
            if (request.Intent == ExecutionContinuationIntent.VerificationFeedback)
            {
                ExecutionVerificationFeedbackRef reference = ExecutionVerificationFeedbackRules.CreateFeedbackRef(request.VerificationFeedback!);
                if (request.RunRequest!.Options?.VerificationFeedbackRef is { } supplied && supplied != reference)
                    return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.feedback_reference_conflict");
                request = request with { RunRequest = request.RunRequest with
                    { Options = (request.RunRequest.Options ?? new()) with { VerificationFeedbackRef = reference } } };
            }
        }
        if (request.Intent == ExecutionContinuationIntent.ApprovalContinuation && request.ApprovalRequest is { } approval)
        {
            RunExitReceipt? predecessor = current.ExitReceipts.SingleOrDefault(x => x.ExitReceiptId == request.PredecessorExitReceiptId);
            ExecutionVerificationFeedback? feedback = predecessor is null ? null :
                ExecutionVerificationFeedbackRules.GetFeedback(current, predecessor.AdmissionId);
            ExecutionVerificationFeedbackRef? reference = feedback is null ? null : ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
            ExecutionVerificationFeedbackPolicy? policy = current.IterationBudget?.Policy.VerificationFeedbackPolicy;
            if ((approval.VerificationFeedbackRef is { } supplied && supplied != reference) ||
                (approval.VerificationFeedbackPolicy is { } suppliedPolicy && suppliedPolicy != policy))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.approval_feedback_conflict");
            request = request with { ApprovalRequest = approval with
                { VerificationFeedbackRef = reference, VerificationFeedbackPolicy = policy } };
        }
        if (request.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
        {
            if (!managedInputAvailable || current.ManagedExternalInputs?.Policy != ManagedExternalInputPolicy.TextV1 ||
                store is not IAgentExecutionExternalInputStore || !ReferenceEquals(store, jobs) ||
                runner is not IManagedExternalInputJobRunner)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.external_input_capability_unavailable");
            ManagedExternalInputRecord? sourceInput = ManagedExternalInputRules.Find(current, request.ExternalInput!.RequestId);
            AgentProfile? originalAgent = sourceInput?.SourceAdmissionId == current.Start?.Plan.AdmissionId
                ? current.StartPayload?.Payload.Agent
                : current.ContinuationPayloads.SingleOrDefault(p => p.RequestId ==
                    current.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == sourceInput?.SourceAdmissionId)?.RequestId)?.Payload.Agent;
            if (current.Start is not { } start || !AgentExecutionStartCoordinator.PayloadIsValid(current, start) ||
                originalAgent is null || sourceInput is null || !ExternalInputSourceIsValid(current, sourceInput) ||
                ExecutionIterationBudgetRules.AgentProfileIdentity(request.Agent) != ExecutionIterationBudgetRules.AgentProfileIdentity(originalAgent))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.external_input_profile_conflict");
            RunExitReceipt? predecessor = current.ExitReceipts.SingleOrDefault(x => x.ExitReceiptId == request.PredecessorExitReceiptId);
            ExecutionVerificationFeedback? feedback = predecessor is null ? null :
                ExecutionVerificationFeedbackRules.GetFeedback(current, predecessor.AdmissionId);
            request = request with { ManagedInputDelivery = new(request.Scope.SessionId, current.Record.PrimaryThreadId, request.ExternalInput!)
                { VerificationFeedbackRef = feedback is null ? null : ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback),
                  VerificationFeedbackPolicy = current.IterationBudget?.Policy.VerificationFeedbackPolicy } };
        }
        string fingerprint = Fingerprint(request);
        ExecutionContinuationRecord? operation = current.Continuations.SingleOrDefault(x => x.RequestId == request.ContinuationRequestId);
        if (operation is not null && operation.Fingerprint != fingerprint)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.request_content_conflict", operation);
        if (operation is null)
        {
            if (current.Record.Version != request.ExpectedExecutionVersion)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.version_conflict");
            AgentExecutionContinuationResult? blocker = await InspectPredecessorAsync(current, request, cancellationToken);
            if (blocker is not null) return blocker;
            string runId = request.Intent is ExecutionContinuationIntent.ApprovalContinuation or ExecutionContinuationIntent.ExternalInputContinuation
                ? current.AcceptedExitReceipt!.RunId : Guid.NewGuid().ToString("N");
            ExecutionContinuationPlan plan = new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), runId)
            {
                ActivationPayloadIdentity = request.RunRequest is { } normal
                    ? AgentExecutionActivationPayloadIdentity.ForRun(request.Agent, normal with
                        { Options = (normal.Options ?? new()) with { RunId = runId } })
                    : request.ManagedInputDelivery is { } external
                        ? AgentExecutionActivationPayloadIdentity.ForExternalInputResume(request.Agent, external)
                        : AgentExecutionActivationPayloadIdentity.ForApprovalResume(request.Agent, request.ApprovalRequest!)
            };
            AgentRunJobPayload payload = new(request.ContinuationRequestId,
                JobKind(request.Intent),
                request.Agent, request.RunRequest, request.ApprovalRequest)
            { VerificationFeedbackRef = request.RunRequest?.Options?.VerificationFeedbackRef ?? request.ApprovalRequest?.VerificationFeedbackRef ??
                request.ManagedInputDelivery?.VerificationFeedbackRef,
              ExternalInputResumeRequest = request.ManagedInputDelivery };
            if ((current.IterationBudget is not null || automatic) &&
                (budgetAuthority is null || store is not IAgentExecutionIterationBudgetStore))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.budget_authority_unavailable");
            ExecutionBudgetBinding? budgetBinding = budgetAuthority is null ? null :
                await budgetAuthority.BindContinuationAsync(current, request, plan, fingerprint, cancellationToken);
            var bind = new ExecutionContinuationBindRequest(
                request.ContinuationRequestId, request.Scope, request.AgentExecutionId,
                request.ExpectedExecutionVersion, request.PredecessorExitReceiptId, fingerprint,
                GoalContinuityObservationProjectionRules.ContinuationSchema(ExecutionStageHandoffRules.ContinuationSchema(ManagedExternalInputRules.ContinuationSchema(
                    current.IterationBudget is null ? Schema : ExecutionIterationBudgetRules.GetContinuationSchema(current.IterationBudget.Policy),
                    current.ManagedExternalInputs?.Policy), ExecutionStageHandoffRules.GetPolicy(current)),
                    GoalContinuityObservationProjectionRules.GetPolicy(current)),
                request.Intent, plan, payload) { BudgetBinding = budgetBinding, VerificationFeedback = request.VerificationFeedback };
            var bound = request.Intent == ExecutionContinuationIntent.ExternalInputContinuation
                ? await ((IAgentExecutionExternalInputStore)store).TryBindManagedExternalInputContinuationAsync(bind, cancellationToken)
                : await store.TryBindContinuationAsync(bind, cancellationToken);
            current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            operation = current?.Continuations.SingleOrDefault(x => x.RequestId == request.ContinuationRequestId);
            if (operation is null || operation.Fingerprint != fingerprint)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.bind_conflict");
            await ObserveAsync(ExecutionContinuationStage.Bound);
        }
        if (operation.Intent != ExecutionContinuationIntent.ExternalInputContinuation)
            return await AdvanceAsync(current!, operation, cancellationToken);

        // An exact concurrent owner can advance between the admission read and preflight,
        // or submit while this caller is entering the same delivery. Never retry a write.
        AgentExecutionContinuationResult result;
        try { result = await AdvanceAsync(current!, operation, cancellationToken); }
        catch (InvalidOperationException ex) when (ex is not ExecutionBudgetAuthorizationException)
        {
            result = Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.operation_unproven");
        }
        if (result.Issues.Count == 0 || !result.Issues.All(issue => issue is
            "execution.version_conflict" or "execution.changed_during_preflight" or "execution.admission_cas_conflict" or "job.active_delivery" or
            "continuation.delivery_unproven" or "continuation.job_identity_conflict" or
            "continuation.job_incomplete" or "continuation.operation_unproven" or "delivery.work_without_job"))
            return result;

        AgentExecutionSnapshot? fresh = await store.GetAsync(operation.Scope, operation.AgentExecutionId, cancellationToken);
        if (fresh?.Admission is not { } claim || claim.AdmissionId != operation.Plan.AdmissionId ||
            claim.RunId != operation.Plan.RunId || !PayloadIsValid(fresh, operation))
            return result;

        // Reuse the full fence, payload, Job and tool-effect checks. A partial delivery,
        // an absent Job or a different owner is never evidence of successful submission.
        var observed = await ReadSubmittedAsync(fresh, operation, cancellationToken);
        if (observed is not null) return observed;
        if (fresh.Record.Version > current!.Record.Version &&
            claim.Phase is ExecutionAdmissionPhase.Reserved or ExecutionAdmissionPhase.Ready or ExecutionAdmissionPhase.Activated &&
            claim.Boundary?.WorkItems.Count is null or 0 &&
            result.Issues.All(issue => issue is "execution.version_conflict" or "execution.changed_during_preflight" or
                "execution.admission_cas_conflict" or "continuation.delivery_unproven"))
            return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.explicit_reentry_required", operation);
        return result;
    }

    public async Task<AgentExecutionContinuationResult> DiagnoseAsync(AgentExecutionScope scope,
        string executionId, string requestId, CancellationToken cancellationToken)
    {
        try { return await DiagnoseCoreAsync(scope, executionId, requestId, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException && exception is not ArgumentException)
        { return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.diagnosis_unavailable"); }
    }

    private async Task<AgentExecutionContinuationResult> DiagnoseCoreAsync(AgentExecutionScope scope,
        string executionId, string requestId, CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        AgentExecutionSnapshot? current = await store.GetAsync(scope, executionId, cancellationToken);
        ExecutionContinuationRecord? operation = current?.Continuations.SingleOrDefault(x => x.RequestId == requestId);
        if (operation is null) return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.request_unavailable");
        AgentExecutionContinuationResult? submitted = await ReadSubmittedAsync(current!, operation, cancellationToken);
        return submitted ?? Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.explicit_reentry_required", operation);
    }

    private async Task<AgentExecutionContinuationResult> AdvanceAsync(AgentExecutionSnapshot current,
        ExecutionContinuationRecord operation, CancellationToken cancellationToken)
    {
        AgentExecutionContinuationResult? submitted = await ReadSubmittedAsync(current, operation, cancellationToken);
        if (submitted is not null) return submitted;
        if (!PayloadIsValid(current, operation))
            return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.schema_unsupported", operation);
        if (current.IterationBudget is not null)
        {
            if (budgetAuthority is null)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.budget_authority_unavailable", operation);
            await budgetAuthority.VerifyOperationAsync(current, operation.RequestId, cancellationToken);
        }
        AgentRunJobPayload? payload = current.ContinuationPayloads.SingleOrDefault(x => x.RequestId == operation.RequestId)?.Payload;
        if (payload is null) return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.payload_unavailable", operation);
        var original = new AgentExecutionContinuationRequest(operation.Scope, operation.AgentExecutionId,
            operation.RequestId, operation.ExpectedExecutionVersion, operation.PredecessorExitReceiptId,
            operation.Intent, payload.Agent, payload.RunRequest, payload.ApprovalResumeRequest)
        { VerificationFeedback = operation.VerificationFeedback,
          ExternalInput = payload.ExternalInputResumeRequest?.Submission, ManagedInputDelivery = payload.ExternalInputResumeRequest };
        if (Fingerprint(original) != operation.Fingerprint)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.persisted_payload_changed", operation);
        if (current.Admission?.AdmissionId != operation.Plan.AdmissionId)
        {
            AgentExecutionContinuationResult? blocker = await InspectPredecessorAsync(current, original, cancellationToken);
            if (blocker is not null) return blocker with { Request = operation };
            if (current.Admission!.Phase == ExecutionAdmissionPhase.Yielded)
            {
                var accepted = await boundary.AcceptAsync(new(
                    ExecutionBoundaryRules.CreateFence(current), operation.PredecessorExitReceiptId,
                    new(ExecutionControlReferenceKind.Approval, payload.ApprovalResumeRequest!.ApprovalId))
                    { ContinuationRequestId = operation.RequestId }, cancellationToken);
                if (accepted.Write.Outcome is not (ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent))
                    return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.accept_conflict", operation);
                current = accepted.Write.Snapshot!;
                await ObserveAsync(ExecutionContinuationStage.Accepted);
            }
            var reserved = await boundary.ReserveSuccessorAsync(new(current.Scope, operation.AgentExecutionId,
                current.Record.Version, operation.Plan.AdmissionId, operation.Plan.RunId)
                { PredecessorExitReceiptId = operation.PredecessorExitReceiptId, ContinuationRequestId = operation.RequestId }, cancellationToken);
            if (reserved.Write.Outcome is not (ExecutionAdmissionWriteOutcome.Reserved or ExecutionAdmissionWriteOutcome.Idempotent))
            {
                // Another caller of this exact operation may already have reserved the same plan.
                // Reobserve only; do not retry writes or start another delivery.
                if (operation.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
                {
                    AgentExecutionSnapshot? concurrent = await store.GetAsync(current.Scope, operation.AgentExecutionId, cancellationToken);
                    if (concurrent?.Admission?.AdmissionId == operation.Plan.AdmissionId &&
                        concurrent.Admission.RunId == operation.Plan.RunId &&
                        PayloadIsValid(concurrent, operation))
                        return await ReadSubmittedAsync(concurrent, operation, cancellationToken) ??
                            Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.explicit_reentry_required", operation);
                }
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.reserve_conflict", operation);
            }
            current = reserved.Write.Snapshot!;
            await ObserveAsync(ExecutionContinuationStage.Reserved);
        }
        var delivery = await new AgentExecutionDeliveryPipeline(store, admission, runner).DeliverAsync(
            current, operation.Plan, payload, operation.RequestId, null,
            async (snapshot, token) =>
            {
                var found = await ReadSubmittedAsync(snapshot, operation, token);
                return found is null ? null : new ExecutionDeliveryResult(found.Disposition, found.Issues, found.Job);
            }, ObserveAsync, cancellationToken);
        return new(delivery.Disposition, delivery.Issues, operation, delivery.Job);
    }

    private async Task<AgentExecutionContinuationResult?> InspectPredecessorAsync(AgentExecutionSnapshot current,
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken)
    {
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "execution.terminal");
        if (current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation ||
            current.Admission?.Phase == ExecutionAdmissionPhase.NeedsReconciliation)
            return Failure(AgentExecutionContinuationDisposition.NeedReconciliation, "execution.reconciliation_required");
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        if (exit?.ExitReceiptId != request.PredecessorExitReceiptId ||
            current.Admission?.Boundary?.ExitReceipt?.ExitReceiptId != exit.ExitReceiptId ||
            current.Admission.Phase is not (ExecutionAdmissionPhase.Yielded or ExecutionAdmissionPhase.Closed) ||
            !await boundary.VerifyAcceptedCheckpointAsync(current, cancellationToken))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.predecessor_unverified");
        if (request.Agent.AgentId != current.Scope.AgentId ||
            (request.RunRequest?.ThreadId ?? request.ApprovalRequest?.ThreadId ?? request.ManagedInputDelivery?.ThreadId) != current.Record.PrimaryThreadId)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.payload_scope_conflict");
        string? approvalId = null;
        if (IsRunIntent(request.Intent))
        {
            if (exit.Classification != ExecutionExitClassification.Returned || current.Admission.Phase != ExecutionAdmissionPhase.Closed)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.intent_boundary_conflict");
            if (current.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification ==
                ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1)
            {
                // This projection is bound to the original checkpoint, not a caller's intent.
                // An ordinary explicit next stage remains available at other Returned boundaries.
                ExecutionVerificationBoundaryKind? kind = exit.CheckpointBinding?.VerificationBoundary;
                if (kind is null || !Enum.IsDefined(kind.Value) ||
                    kind == ExecutionVerificationBoundaryKind.BudgetExhausted &&
                    request.Intent != ExecutionContinuationIntent.VerificationFeedback)
                    return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.verification_required");
            }
            if (request.Intent == ExecutionContinuationIntent.BudgetSegment &&
                !await IsBudgetBoundaryAsync(current, cancellationToken))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.budget_boundary_unverified");
            if (request.Intent == ExecutionContinuationIntent.VerificationFeedback &&
                !await IsVerificationContinuationBoundaryAsync(current, cancellationToken))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.verification_boundary_unverified");
        }
        else if (request.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
        {
            ManagedExternalInputRecord? input = current.ManagedExternalInputs?.Requests.SingleOrDefault(
                item => item.Request.RequestId == request.ExternalInput?.RequestId);
            if (input is null || request.ExternalInput is null ||
                exit.Classification != ExecutionExitClassification.WaitingForHumanInput ||
                exit.ControlReference != new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, input.Request.RequestId) ||
                input.CheckpointDigest != exit.CheckpointBinding?.CanonicalDigest ||
                input.Request.Checkpoint.CheckpointId != request.ExternalInput.CheckpointId ||
                input.CheckpointDigest != request.ExternalInput.CheckpointDigest ||
                input.Request.SourceToolCallId != request.ExternalInput.SourceToolCallId ||
                input.Request.RunId != exit.RunId ||
                !ManagedExternalInputRules.CanContinueIteration(input.Request.Checkpoint.Iteration, request.Agent.ExecutionPolicy.MaxToolIterations) ||
                input.Response is { } response && response.ContinuationRequestId != request.ContinuationRequestId)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.external_input_boundary_conflict");
        }
        else
        {
            approvalId = request.ApprovalRequest!.ApprovalId;
            if (exit.Classification != ExecutionExitClassification.WaitingForApproval || exit.ControlReference?.Id != approvalId)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.approval_boundary_conflict");
            ApprovalResolution? resolution = await approvals.GetResolutionAsync(approvalId, cancellationToken);
            if (resolution is null) return Failure(AgentExecutionContinuationDisposition.NeedApproval, "approval.pending");
            if (resolution.Decision != request.ApprovalRequest.Decision)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "approval.decision_conflict");
            ApprovalContinuation? continuation = await approvals.GetContinuationAsync(approvalId, cancellationToken);
            if (continuation is not null)
                return Failure(AgentExecutionContinuationDisposition.NeedReconciliation, "approval.continuation_already_owned");
        }
        var observed = await new ExecutionBoundaryAuthorityReader(jobs, approvals, tools)
            .InspectAsync(current, current.References, approvalId, true, cancellationToken);
        return observed.IsSafe ? null : new(AgentExecutionContinuationDisposition.NeedReconciliation, observed.Issues);
    }

    private async Task<AgentExecutionContinuationResult?> ReadSubmittedAsync(AgentExecutionSnapshot current,
        ExecutionContinuationRecord operation, CancellationToken cancellationToken)
    {
        ExecutionAdmissionClaim? claim = current.Admission?.AdmissionId == operation.Plan.AdmissionId ? current.Admission : null;
        RunExitReceipt? history = current.ExitReceipts.SingleOrDefault(x => x.AdmissionId == operation.Plan.AdmissionId);
        long? generation = claim?.ExecutionVersion ?? history?.AdmissionGeneration;
        if (generation is null)
        {
            if (!PayloadIsValid(current, operation))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.persisted_payload_changed", operation);
            return await SubmittedExecutionDeliveryObservation.ProvesNoEarlyDeliveryAsync(current, operation.Plan,
                operation.RequestId, operation.BoundExecutionVersion, operation.PredecessorExitReceiptId,
                ActivationKind(operation.Intent),
                jobs, token => store.GetAsync(current.Scope, operation.AgentExecutionId, token), cancellationToken)
                ? null : Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.delivery_unproven", operation);
        }
        AgentExecutionActivationFence expected = new(operation.AgentExecutionId, operation.Plan.AdmissionId,
            generation.Value, 0, operation.Plan.RunId, operation.Plan.ActivationId, "", current.Record.PrimaryThreadId,
            ActivationKind(operation.Intent));
        string jobId = JobId(operation, expected);
        AgentRunJobDescriptor? job;
        AgentRunJobPayload? actual;
        try
        {
            job = await jobs.GetAsync(jobId, cancellationToken);
            actual = await jobs.GetPayloadAsync(jobId, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.job_unreadable", operation); }
        if (job is null && actual is null) return null;
        AgentRunJobPayload? source = current.ContinuationPayloads.SingleOrDefault(x => x.RequestId == operation.RequestId)?.Payload;
        if (job is null || actual is null || source is null)
            return Failure(AgentExecutionContinuationDisposition.Unknown, "continuation.job_incomplete", operation);
        if (!PayloadIsValid(current, operation))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.persisted_payload_changed", operation);
        AgentExecutionActivationFence? actualFence = actual.RunRequest?.Options?.ExecutionAdmission ?? actual.ApprovalResumeRequest?.ExecutionAdmission ??
            actual.ExternalInputResumeRequest?.ExecutionAdmission;
        AgentRunRequest? expectedRun = source.RunRequest is null ? null : source.RunRequest with
            { Options = (source.RunRequest.Options ?? new()) with { RunId = operation.Plan.RunId } };
        string expectedIdentity = expectedRun is not null ? AgentExecutionActivationPayloadIdentity.ForRun(source.Agent, expectedRun)
            : source.ExternalInputResumeRequest is { } external
                ? AgentExecutionActivationPayloadIdentity.ForExternalInputResume(source.Agent, external)
                : AgentExecutionActivationPayloadIdentity.ForApprovalResume(source.Agent, source.ApprovalResumeRequest!);
        if (job.JobId != jobId || actual.JobId != jobId || job.Kind != source.Kind || actual.Kind != source.Kind ||
            job.AgentId != operation.Scope.AgentId || job.SessionId != operation.Scope.SessionId || job.ThreadId != current.Record.PrimaryThreadId ||
            actualFence is null || actualFence.AgentExecutionId != operation.AgentExecutionId ||
            actualFence.AdmissionId != operation.Plan.AdmissionId || actualFence.AdmissionGeneration != generation ||
            actualFence.ActivationId != operation.Plan.ActivationId || actualFence.RunId != operation.Plan.RunId ||
            actualFence.PrimaryThreadId != current.Record.PrimaryThreadId || actualFence.Kind != expected.Kind ||
            actualFence.ApprovalId != source.ApprovalResumeRequest?.ApprovalId ||
            actualFence.ContinuationRequestId != operation.RequestId || actualFence.PayloadIdentity != expectedIdentity ||
            expectedIdentity != operation.Plan.ActivationPayloadIdentity ||
            !PayloadMatches(source, actual) ||
            (actual.RunRequest is not null ? AgentExecutionActivationPayloadIdentity.ForRun(actual.Agent, actual.RunRequest)
                : actual.ApprovalResumeRequest is not null ? AgentExecutionActivationPayloadIdentity.ForApprovalResume(actual.Agent, actual.ApprovalResumeRequest)
                : actual.ExternalInputResumeRequest is not null ? AgentExecutionActivationPayloadIdentity.ForExternalInputResume(actual.Agent, actual.ExternalInputResumeRequest) : "") != expectedIdentity ||
            (claim is not null && (claim.EntryReceipt?.DeliveryId != jobId ||
                claim.EntryReceipt.DeliveryKind != ExecutionActivationDeliveryKind.Job ||
                claim.EntryReceipt.PayloadIdentity != expectedIdentity ||
                claim.ActivationReceipt?.ActivationId != operation.Plan.ActivationId ||
                claim.ActivationReceipt.PayloadIdentity != expectedIdentity ||
                claim.ActivationReceipt.ExecutionVersion != actualFence.ExecutionVersion)) ||
            (history is not null && (history.ActivationId != operation.Plan.ActivationId || history.RunId != operation.Plan.RunId)))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "continuation.job_identity_conflict", operation);
        ExecutionDeliveryResult observation = await SubmittedExecutionDeliveryObservation.ReadAsync(
            current, operation.Plan.AdmissionId, operation.PredecessorExitReceiptId, job, tools,
            token => store.GetAsync(current.Scope, operation.AgentExecutionId, token),
            token => jobs.GetAsync(jobId, token), cancellationToken);
        return new(observation.Disposition, observation.Issues, operation, observation.Job);
    }

    internal async Task<bool> IsBudgetBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken)
        => await IsSettledAutomaticBoundaryAsync(current, GoalContinuityStopReason.BudgetExhausted, cancellationToken);

    internal Task<bool> IsVerificationBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        VerifySettledVerificationBoundaryAsync(current, GoalContinuityStopReason.NeedVerification, cancellationToken);

    internal Task<bool> IsVerifiedBudgetContinuationBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        current.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification ==
            ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 &&
        current.AcceptedExitReceipt?.CheckpointBinding?.VerificationBoundary == ExecutionVerificationBoundaryKind.BudgetExhausted
            ? VerifySettledVerificationBoundaryAsync(current, GoalContinuityStopReason.BudgetExhausted, cancellationToken)
            : Task.FromResult(false);

    private async Task<bool> IsVerificationContinuationBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        await IsVerificationBoundaryAsync(current, cancellationToken) ||
        await IsVerifiedBudgetContinuationBoundaryAsync(current, cancellationToken);

    // This proof permits stored-evidence terminalization only. It is deliberately separate
    // from the original VerificationFeedback continuation gate above.
    internal Task<bool> IsTerminalOnlyVerificationBoundaryAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        current.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification is
            { Schema: ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema }
            ? VerifySettledVerificationBoundaryAsync(current, GoalContinuityStopReason.BudgetExhausted, cancellationToken)
            : Task.FromResult(false);

    private async Task<bool> VerifySettledVerificationBoundaryAsync(AgentExecutionSnapshot current,
        GoalContinuityStopReason stopReason, CancellationToken cancellationToken)
    {
        if (!await IsSettledAutomaticBoundaryAsync(current, stopReason, cancellationToken, requireVerificationProof: true) ||
            !await boundary.VerifyAcceptedCheckpointAsync(current, cancellationToken)) return false;
        var observed = await new ExecutionBoundaryAuthorityReader(jobs, approvals, tools)
            .InspectAsync(current, current.References, null, true, cancellationToken);
        if (!observed.IsSafe) return false;
        AgentExecutionSnapshot? latest = await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
        return JsonSerializer.Serialize(current) == JsonSerializer.Serialize(latest);
    }

    private async Task<bool> IsSettledAutomaticBoundaryAsync(AgentExecutionSnapshot current,
        GoalContinuityStopReason stopReason, CancellationToken cancellationToken, bool requireVerificationProof = false)
    {
        if (current.IterationBudget is null || !ExecutionIterationBudgetRules.ValidateSnapshot(current) ||
            current.AcceptedExitReceipt is not { Classification: ExecutionExitClassification.Returned } exit ||
            exit.CheckpointBinding is not { } checkpointBinding ||
            current.Admission is not { Phase: ExecutionAdmissionPhase.Closed, ActivationReceipt: { } activation,
                Boundary: { } boundaryState, EntryReceipt: { DeliveryKind: ExecutionActivationDeliveryKind.Job } entry } claim ||
            boundaryState.ExitReceipt?.ExitReceiptId != exit.ExitReceiptId ||
            boundaryState.WorkItems.Any(x => x.Outcome != ExecutionWorkOutcome.Settled) ||
            claim.AdmissionId != exit.AdmissionId || claim.ExecutionVersion != exit.AdmissionGeneration ||
            activation.ActivationId != exit.ActivationId ||
            ExecutionBoundaryRules.EntryFingerprint(entry) != exit.EntryFingerprint)
            return false;
        if (requireVerificationProof &&
            (current.Record.LifecycleState != AgentExecutionLifecycleState.Active ||
                boundaryState.HandoffIntent is not null || claim.RunId != exit.RunId ||
                entry.ExecutionVersion != exit.EntryVersion || boundaryState.ObservedCheckpoint != checkpointBinding ||
                boundaryState.WorkItems.Count(x => x.Kind == ExecutionWorkKind.Runtime) != 1 ||
                !exit.AuthoritySeal.References.AssociationsComplete || exit.AuthoritySeal.BlockingReferenceIds.Count != 0 ||
                JsonSerializer.Serialize(boundaryState.ExitReceipt) != JsonSerializer.Serialize(exit) ||
                current.ExitReceipts.Count(x => x.ExitReceiptId == exit.ExitReceiptId &&
                    JsonSerializer.Serialize(x) == JsonSerializer.Serialize(exit)) != 1)) return false;
        AgentRunJobDescriptor? job = await jobs.GetAsync(entry.DeliveryId, cancellationToken);
        AgentRunJobPayload? payload = await jobs.GetPayloadAsync(entry.DeliveryId, cancellationToken);
        AgentRunResult? result = await jobs.GetResultAsync(entry.DeliveryId, cancellationToken);
        AgentExecutionActivationFence? fence = payload?.RunRequest?.Options?.ExecutionAdmission ??
            payload?.ApprovalResumeRequest?.ExecutionAdmission ?? payload?.ExternalInputResumeRequest?.ExecutionAdmission;
        if (job is null || payload is null || fence is null || result is null || job.JobId != entry.DeliveryId ||
            payload.JobId != entry.DeliveryId || job.Kind != payload.Kind || !Enum.IsDefined(job.Kind) ||
            !PayloadKindMatches(payload) ||
            job.Status is not (AgentRunJobStatus.Failed or AgentRunJobStatus.Completed) || job.Error is not null ||
            // A settled Job retains its historical owner/attempt receipt. Only an extant lease
            // or scheduled retry represents future worker ownership here.
            job.CompletedAtUtc is null || job.LeaseUntilUtc is not null || job.NextAttemptAtUtc is not null ||
            job.SessionId != current.Scope.SessionId || job.AgentId != current.Scope.AgentId ||
            job.ThreadId != current.Record.PrimaryThreadId || payload.Agent.AgentId != current.Scope.AgentId ||
            fence.AgentExecutionId != current.Record.AgentExecutionId || fence.AdmissionId != exit.AdmissionId ||
            fence.AdmissionGeneration != exit.AdmissionGeneration || fence.ActivationId != exit.ActivationId ||
            fence.RunId != exit.RunId || fence.PrimaryThreadId != current.Record.PrimaryThreadId ||
            fence.PayloadIdentity != entry.PayloadIdentity ||
            fence.ExecutionVersion != activation.ExecutionVersion ||
            fence.Kind != (job.Kind switch { AgentRunJobKind.Run => ExecutionActivationKind.Run,
                AgentRunJobKind.ResumeExternalInput => ExecutionActivationKind.ExternalInputResume,
                _ => ExecutionActivationKind.ApprovalResume }) ||
            (payload.RunRequest is not null ? AgentExecutionActivationPayloadIdentity.ForRun(payload.Agent, payload.RunRequest)
                : payload.ApprovalResumeRequest is not null ? AgentExecutionActivationPayloadIdentity.ForApprovalResume(payload.Agent, payload.ApprovalResumeRequest)
                : payload.ExternalInputResumeRequest is not null ? AgentExecutionActivationPayloadIdentity.ForExternalInputResume(payload.Agent, payload.ExternalInputResumeRequest) : "") != entry.PayloadIdentity ||
            result.IsCompleted || result.PendingApproval is not null || result.PendingExternalInput is not null ||
            result.GoalContinuity?.StopReason != stopReason ||
            result.Session.SessionId != current.Scope.SessionId || result.Thread.ThreadId != current.Record.PrimaryThreadId ||
            result.Checkpoint is not { } checkpoint ||
            checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) != exit.RunId ||
            checkpoint.SessionId != current.Scope.SessionId || checkpoint.AgentId != current.Scope.AgentId ||
            checkpoint.ThreadId != current.Record.PrimaryThreadId ||
            checkpoint.CheckpointId != checkpointBinding.CheckpointId ||
            ExecutionCheckpointIdentity.Compute(checkpoint) != checkpointBinding.CanonicalDigest)
            return false;
        if (requireVerificationProof)
        {
            // A changed Job result alone cannot turn an earlier candidate checkpoint into
            // a genuine exhaustion boundary. Verify the original sealed checkpoint too.
            if (stopReason == GoalContinuityStopReason.BudgetExhausted &&
                (checkpoint.Metadata?.GetValueOrDefault("goalContinuityStopReason") != nameof(GoalContinuityStopReason.BudgetExhausted) ||
                 (long)checkpoint.Iteration + 1 < current.IterationBudget.RunIterationLimit ||
                 checkpoint.Iteration > current.IterationBudget.RunIterationLimit)) return false;
            bool initial = current.Start?.Plan.AdmissionId == exit.AdmissionId;
            ExecutionContinuationRecord? owner = initial ? null :
                current.Continuations.SingleOrDefault(x => x.Plan.AdmissionId == exit.AdmissionId);
            AgentRunJobPayload? source = initial ? current.StartPayload?.Payload :
                current.ContinuationPayloads.SingleOrDefault(x => x.RequestId == owner?.RequestId)?.Payload;
            if (source is null || !PayloadMatches(source, payload) ||
                (initial ? !AgentExecutionStartCoordinator.PayloadIsValid(current, current.Start!) :
                    owner is null || !PayloadIsValid(current, owner)) ||
                fence.StartRequestId != (initial ? current.Start!.RequestId : null) ||
                fence.ContinuationRequestId != owner?.RequestId ||
                fence.ApprovalId != payload.ApprovalResumeRequest?.ApprovalId) return false;
        }
        // No stale Job/result may authorize a new Run after a concurrent authority change.
        AgentRunJobDescriptor? refreshedJob = await jobs.GetAsync(entry.DeliveryId, cancellationToken);
        AgentRunResult? refreshedResult = await jobs.GetResultAsync(entry.DeliveryId, cancellationToken);
        AgentExecutionSnapshot? refreshed = await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
        return JsonSerializer.Serialize(job) == JsonSerializer.Serialize(refreshedJob) &&
            JsonSerializer.Serialize(result) == JsonSerializer.Serialize(refreshedResult) &&
            JsonSerializer.Serialize(current) == JsonSerializer.Serialize(refreshed);
    }

    private static string JobId(ExecutionContinuationRecord operation, AgentExecutionActivationFence fence) =>
        IsRunIntent(operation.Intent) ? operation.Plan.RunId
            : operation.Intent == ExecutionContinuationIntent.ExternalInputContinuation
                ? ExecutionContinuationRules.CreateExternalInputResumeJobId(fence, operation.Scope.SessionId, operation.Scope.AgentId, fence.PrimaryThreadId)
            : DefaultAgentRunJobRunner.CreateApprovalResumeJobId(fence, operation.Scope.SessionId,
                operation.Scope.AgentId, fence.PrimaryThreadId);

    internal static bool ExternalInputSourceIsValid(AgentExecutionSnapshot snapshot, ManagedExternalInputRecord input)
    {
        if (snapshot.Start?.Plan.AdmissionId == input.SourceAdmissionId)
            return AgentExecutionStartCoordinator.PayloadIsValid(snapshot, snapshot.Start);
        ExecutionContinuationRecord? owner = snapshot.Continuations.SingleOrDefault(
            operation => operation.Plan.AdmissionId == input.SourceAdmissionId);
        return owner is not null && PayloadIsValid(snapshot, owner);
    }

    private static string? ValidateRequest(AgentExecutionContinuationRequest request, bool automatic = false)
    {
        if (string.IsNullOrWhiteSpace(request.ContinuationRequestId) || string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            string.IsNullOrWhiteSpace(request.PredecessorExitReceiptId) || request.ExpectedExecutionVersion < 1 || request.Agent is null)
            return "continuation.identity_invalid";
        if (request.Intent != ExecutionContinuationIntent.ExternalInputContinuation && request.ExternalInput is not null)
            return "continuation.external_input_intent_mismatch";
        if (request.Intent == ExecutionContinuationIntent.VerificationFeedback
            ? !automatic || !ExecutionVerificationFeedbackRules.ValidateFeedback(request.VerificationFeedback) ||
                request.VerificationFeedback!.Conclusion != ExecutionVerificationConclusion.NotSatisfied
            : request.VerificationFeedback is not null || request.RunRequest?.Options?.VerificationFeedbackRef is not null)
            return "continuation.feedback_source_invalid";
        if (request.Intent == ExecutionContinuationIntent.NormalResume ||
            automatic && request.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback)
            return request.RunRequest is null || request.ApprovalRequest is not null ||
                request.RunRequest.Options?.ExecutionAdmission is not null || request.RunRequest.Options?.RunId is not null ||
                request.RunRequest.ContextRequest is not null || request.RunRequest.UserMessage.Parts.Any(p => p is not TextMessagePart) ||
                request.RunRequest.SessionId != request.Scope.SessionId ? "continuation.run_payload_invalid" : null;
        if (request.Intent == ExecutionContinuationIntent.ApprovalContinuation)
            return request.ApprovalRequest is null || request.RunRequest is not null ||
                request.ApprovalRequest.ExecutionAdmission is not null ||
                request.ApprovalRequest.UserMessage?.Parts.Any(p => p is not TextMessagePart) == true ||
                request.ApprovalRequest.SessionId != request.Scope.SessionId
                ? "continuation.approval_payload_invalid" : null;
        if (request.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
            return request.RunRequest is not null || request.ApprovalRequest is not null ||
                !ManagedExternalInputRules.ValidateSubmission(request.ExternalInput)
                ? "continuation.external_input_payload_invalid" : null;
        return "continuation.intent_unsupported";
    }

    internal static bool PayloadIsValid(AgentExecutionSnapshot snapshot, ExecutionContinuationRecord operation)
    {
        if (snapshot is null || operation is null || !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot) ||
            !ManagedExternalInputRules.ValidateState(snapshot) ||
            operation.Schema != GoalContinuityObservationProjectionRules.ContinuationSchema(ExecutionStageHandoffRules.ContinuationSchema(ManagedExternalInputRules.ContinuationSchema(
                snapshot.IterationBudget is null ? Schema : ExecutionIterationBudgetRules.GetContinuationSchema(snapshot.IterationBudget.Policy),
                snapshot.ManagedExternalInputs?.Policy), ExecutionStageHandoffRules.GetPolicy(snapshot)),
                GoalContinuityObservationProjectionRules.GetPolicy(snapshot)) ||
            string.IsNullOrWhiteSpace(operation.RequestId) || string.IsNullOrWhiteSpace(operation.Fingerprint) ||
            snapshot.Scope != operation.Scope || snapshot.Record.AgentExecutionId != operation.AgentExecutionId)
            return false;
        ExecutionContinuationRecord[] owners = snapshot.Continuations
            .Where(value => value.RequestId == operation.RequestId).Take(2).ToArray();
        ExecutionContinuationPayload[] sources = snapshot.ContinuationPayloads
            .Where(value => value.RequestId == operation.RequestId).Take(2).ToArray();
        // Feedback manifests contain lists. Reopening the same immutable record creates new list
        // instances, so ownership must compare durable content rather than CLR record equality.
        if (owners.Length != 1 || JsonSerializer.Serialize(owners[0]) != JsonSerializer.Serialize(operation) || sources.Length != 1)
            return false;
        AgentRunJobPayload payload = sources[0].Payload;
        if (payload is null || payload.Agent is null || payload.JobId != operation.RequestId ||
            payload.Agent.AgentId != operation.Scope.AgentId ||
            payload.Kind != JobKind(operation.Intent) ||
            (payload.RunRequest?.ThreadId ?? payload.ApprovalResumeRequest?.ThreadId ?? payload.ExternalInputResumeRequest?.ThreadId) != snapshot.Record.PrimaryThreadId)
            return false;
        AgentExecutionContinuationRequest original = new(operation.Scope, operation.AgentExecutionId,
            operation.RequestId, operation.ExpectedExecutionVersion, operation.PredecessorExitReceiptId,
            operation.Intent, payload.Agent, payload.RunRequest, payload.ApprovalResumeRequest)
        { VerificationFeedback = operation.VerificationFeedback,
          ExternalInput = payload.ExternalInputResumeRequest?.Submission, ManagedInputDelivery = payload.ExternalInputResumeRequest };
        try
        {
            return ValidateRequest(original, automatic: operation.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback) is null &&
                Fingerprint(original) == operation.Fingerprint;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Fingerprint(AgentExecutionContinuationRequest request)
    {
        // The scoped payload codec retains concrete part contents; base MessagePart JSON does not.
        var payload = new ExecutionContinuationPayload(request.ContinuationRequestId,
            new(request.ContinuationRequestId, JobKind(request.Intent),
                request.Agent, request.RunRequest, request.ApprovalRequest)
            { VerificationFeedbackRef = request.RunRequest?.Options?.VerificationFeedbackRef ?? request.ApprovalRequest?.VerificationFeedbackRef ??
                request.ManagedInputDelivery?.VerificationFeedbackRef, ExternalInputResumeRequest = request.ManagedInputDelivery });
        var node = JsonSerializer.SerializeToNode(new {
            request.Scope, request.AgentExecutionId, request.ContinuationRequestId,
            request.ExpectedExecutionVersion, request.PredecessorExitReceiptId, request.Intent, Payload = payload })!;
        if (request.VerificationFeedback is not null)
            node["VerificationFeedback"] = JsonSerializer.SerializeToNode(request.VerificationFeedback);
        using var document = JsonDocument.Parse(node.ToJsonString());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
    internal static bool PayloadMatches(AgentRunJobPayload expected, AgentRunJobPayload actual)
    {
        // Activation's identity deliberately omits some operational fields (for example timeout).
        // Delivery confirmation compares the entire reconstructable request, not only that identity.
        static AgentRunJobPayload Normalize(AgentRunJobPayload payload) => payload with
        {
            JobId = "",
            Metadata = null,
            RunRequest = payload.RunRequest is null ? null : payload.RunRequest with
            {
                Options = (payload.RunRequest.Options ?? new()) with { RunId = null, ExecutionAdmission = null }
            },
            ApprovalResumeRequest = payload.ApprovalResumeRequest is null ? null
                : payload.ApprovalResumeRequest with { ExecutionAdmission = null },
            ExternalInputResumeRequest = payload.ExternalInputResumeRequest is null ? null
                : payload.ExternalInputResumeRequest with { ExecutionAdmission = null }
        };
        static string Identity(AgentRunJobPayload payload)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new ExecutionContinuationPayload("", Normalize(payload))));
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, document.RootElement);
            return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
        }
        return Identity(expected) == Identity(actual);
    }
    internal static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(p.Name); WriteCanonical(writer, p.Value); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (var v in value.EnumerateArray()) WriteCanonical(writer, v); writer.WriteEndArray(); }
        else value.WriteTo(writer);
    }
    private Task ObserveAsync(ExecutionContinuationStage stage) => Observer?.Invoke(stage) ?? Task.CompletedTask;
    private static bool IsRunIntent(ExecutionContinuationIntent intent) =>
        intent is ExecutionContinuationIntent.NormalResume or ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback;
    private static bool PayloadKindMatches(AgentRunJobPayload payload) => payload.Kind switch
    {
        AgentRunJobKind.Run => payload.RunRequest is not null && payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is null,
        AgentRunJobKind.ResumeApproval => payload.RunRequest is null && payload.ApprovalResumeRequest is not null && payload.ExternalInputResumeRequest is null,
        AgentRunJobKind.ResumeExternalInput => payload.RunRequest is null && payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is not null,
        _ => false
    };
    private static AgentRunJobKind JobKind(ExecutionContinuationIntent intent) => IsRunIntent(intent)
        ? AgentRunJobKind.Run : intent == ExecutionContinuationIntent.ExternalInputContinuation
            ? AgentRunJobKind.ResumeExternalInput : AgentRunJobKind.ResumeApproval;
    private static ExecutionActivationKind ActivationKind(ExecutionContinuationIntent intent) => IsRunIntent(intent)
        ? ExecutionActivationKind.Run : intent == ExecutionContinuationIntent.ExternalInputContinuation
            ? ExecutionActivationKind.ExternalInputResume : ExecutionActivationKind.ApprovalResume;
    private static AgentExecutionContinuationResult Failure(AgentExecutionContinuationDisposition disposition,
        string code, ExecutionContinuationRecord? operation = null) => new(disposition, [code], operation);
}
