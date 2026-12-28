using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Short-lived original authority rows read inside the backend closure guard.
/// Never persisted, exposed to the Host, or treated as a detached permission token.</summary>
internal sealed record ExecutionTerminalizationApprovalAuthority(
    ApprovalRequest Request, ApprovalResolution? Resolution, ApprovalContinuation? Continuation);

internal sealed record ExecutionTerminalizationAuthorityView(
    WorkflowCheckpoint? Checkpoint,
    IReadOnlyList<AgentRunJobDescriptor> Jobs,
    IReadOnlyDictionary<string, AgentRunResult?> JobResults,
    IReadOnlyList<ExecutionTerminalizationApprovalAuthority> Approvals,
    IReadOnlyList<ToolExecutionState> Tools);

internal static class ExecutionTerminalizationValidator
{
    internal const int QueryLimit = 1000;

    internal static bool IsIdentity(string? value) => value is { Length: > 0 and <= 512 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal static AgentExecutionTerminalizationResult? ValidateIdentity(AgentExecutionTerminalizationRequest request) =>
        request is null || !IsIdentity(request.Scope?.SessionId) || !IsIdentity(request.Scope?.AgentId) ||
        !IsIdentity(request.AgentExecutionId) || !IsIdentity(request.RequestId)
            ? new(AgentExecutionTerminalizationDisposition.Conflict, ["terminalization.identity_invalid"])
            : null;

    internal static AgentExecutionTerminalizationResult? ValidateRequest(AgentExecutionTerminalizationRequest request)
    {
        if (ValidateIdentity(request) is { } invalid) return invalid;
        if (request.ExpectedExecutionVersion < 1 || request.ExpectedExecutionVersion == long.MaxValue ||
            !IsIdentity(request.AcceptedExitReceiptId))
            return new(AgentExecutionTerminalizationDisposition.Conflict, ["terminalization.version_or_exit_invalid"]);
        AgentExecutionHostVerdict? verdict = request.HostVerdict;
        AgentExecutionVerificationReference? verification = verdict?.VerificationRef;
        if (verdict is null || !Enum.IsDefined(verdict.Outcome) || !IsIdentity(verdict.GoalAnchorRef) ||
            !IsCode(verdict.ReasonCode) || verification is null ||
            !IsIdentity(verification.Authority) || !IsIdentity(verification.Id) || !IsIdentity(verification.Revision) ||
            verification.Schema != AgentExecutionVerificationReference.SupportedSchema ||
            !IsDigest(verification.ContentIdentity))
            return new(AgentExecutionTerminalizationDisposition.NeedVerification, ["terminalization.verification_invalid"]);
        return null;
    }

    // Called before reading any mutable authority rows. Exact replay reads the committed
    // decision, not today's external evidence. Changed payload can never overwrite it.
    internal static AgentExecutionTerminalizationResult? EvaluateExisting(
        AgentExecutionSnapshot current, AgentExecutionTerminalizationRequest request)
    {
        if (ValidateIdentity(request) is { } invalid) return invalid;
        if (current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId)
            return new(AgentExecutionTerminalizationDisposition.NotFound, []);
        if (current.Terminalization is { } terminal)
        {
            if (terminal.Request != request)
                return Fail(current, AgentExecutionTerminalizationDisposition.Conflict, "terminalization.request_conflict");
            if (ValidateRequest(terminal.Request) is not null ||
                terminal.CommittedExecutionVersion != current.Record.Version ||
                terminal.CommittedExecutionVersion != request.ExpectedExecutionVersion + 1 ||
                terminal.CommittedAt != current.Record.UpdatedAt ||
                current.Record.LifecycleState != Lifecycle(request.HostVerdict.Outcome) ||
                current.Record.GoalAnchorRef != request.HostVerdict.GoalAnchorRef || current.Abandon is not null ||
                current.AcceptedExitReceipt?.ExitReceiptId != request.AcceptedExitReceiptId ||
                current.AcceptedExitReceipt.CommittedExecutionVersion != request.ExpectedExecutionVersion)
                return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.record_inconsistent");
            // The frozen aggregate still has to agree with its receipt. This does not
            // re-read Tool/Approval/business evidence or grant new permission.
            if (ValidateBoundary(current, readingTerminalReceipt: true) is not null)
                return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.record_inconsistent");
            return new(AgentExecutionTerminalizationDisposition.Idempotent, [], current);
        }
        if (ValidateRequest(request) is { } badRequest) return badRequest;
        if (current.Record.Version != request.ExpectedExecutionVersion ||
            AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) || current.Abandon is not null)
            return Fail(current, AgentExecutionTerminalizationDisposition.Conflict, "terminalization.version_or_terminal_conflict");
        if (current.Record.GoalAnchorRef != request.HostVerdict.GoalAnchorRef ||
            current.AcceptedExitReceipt is { } exit && exit.ExitReceiptId != request.AcceptedExitReceiptId)
            return Fail(current, AgentExecutionTerminalizationDisposition.Conflict, "terminalization.goal_or_exit_conflict");
        return null;
    }

    internal static Task<AgentExecutionTerminalizationResult> EvaluateAsync(
        AgentExecutionSnapshot current, AgentExecutionTerminalizationRequest request,
        ExecutionTerminalizationAuthorityView authorities, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { return Task.FromResult(Evaluate(current, request, authorities)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Task.FromResult(Fail(current, AgentExecutionTerminalizationDisposition.Unknown,
                "terminalization.authority_invalid"));
        }
    }

    private static AgentExecutionTerminalizationResult Evaluate(AgentExecutionSnapshot current,
        AgentExecutionTerminalizationRequest request, ExecutionTerminalizationAuthorityView authorities)
    {
        if (EvaluateExisting(current, request) is { } existing) return existing;
        if (ValidateBoundary(current) is { } boundaryFailure) return boundaryFailure;
        RunExitReceipt exit = current.AcceptedExitReceipt!;
        AgentExecutionReferences references = exit.AuthoritySeal.References;
        if (references.EvidenceIds.Count != 0)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.evidence_reader_unavailable");
        if (!CheckpointMatches(current, exit, authorities.Checkpoint))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.checkpoint_unverified");
        if (authorities.Jobs.Count >= QueryLimit || authorities.Approvals.Count >= QueryLimit || authorities.Tools.Count >= QueryLimit)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.authority_query_incomplete");
        if (!SameIds(references.JobIds, authorities.Jobs.Select(j => j.JobId)) ||
            !SameIds(references.ApprovalIds, authorities.Approvals.Select(a => a.Request.ApprovalId)) ||
            !SameIds(references.ToolExecutionIds, authorities.Tools.Select(t => t.ExecutionId)))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.authority_associations_unproven");

        HashSet<string> settledApprovals = new(StringComparer.Ordinal);
        foreach (ExecutionTerminalizationApprovalAuthority approval in authorities.Approvals)
        {
            if (ValidateApproval(current, approval) is { } failure) return failure;
            settledApprovals.Add(approval.Request.ApprovalId);
        }
        foreach (ToolExecutionState tool in authorities.Tools)
            if (ValidateTool(current, tool, authorities.Approvals) is { } failure) return failure;
        foreach (AgentRunJobDescriptor job in authorities.Jobs)
        {
            if (!InScope(current, job.SessionId, job.AgentId, job.ThreadId))
                return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.job_scope_unproven");
            if (job.LeaseUntilUtc is not null || job.NextAttemptAtUtc is not null ||
                job.Status is not (AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.Cancelled or
                    AgentRunJobStatus.WaitingForApproval or AgentRunJobStatus.WaitingForExternalInput or AgentRunJobStatus.Suspended))
                return Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.job_not_quiescent");
            if (job.CompletedAtUtc is null || job.Attempt < 1 || string.IsNullOrWhiteSpace(job.OwnerId) ||
                !AgentExecutionAbandonRules.HasJobExit(current, job))
                return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.job_exit_unproven");
            if (job.Status == AgentRunJobStatus.WaitingForApproval)
            {
                if (!authorities.JobResults.TryGetValue(job.JobId, out AgentRunResult? result) ||
                    result?.PendingApproval is not { } pending || !settledApprovals.Contains(pending.ApprovalId) ||
                    !SameValue(pending, authorities.Approvals.Single(a => a.Request.ApprovalId == pending.ApprovalId).Request))
                    return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.job_waiting_authority_unproven");
            }
            else if (job.Status == AgentRunJobStatus.WaitingForExternalInput &&
                !HasConsumedExternalInput(current, job, authorities.JobResults.GetValueOrDefault(job.JobId)))
                return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.job_input_authority_unproven");
        }
        if (!authorities.Jobs.Any(j => j.JobId == current.Admission!.EntryReceipt!.DeliveryId))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.delivery_unavailable");

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long committedVersion = current.Record.Version + 1;
        AgentExecutionSnapshot updated = current with
        {
            Terminalization = new(request, committedVersion, now),
            Record = current.Record with
            {
                LifecycleState = Lifecycle(request.HostVerdict.Outcome), Version = committedVersion, UpdatedAt = now
            }
        };
        return new(AgentExecutionTerminalizationDisposition.Committed, [], updated);
    }

    private static AgentExecutionTerminalizationResult? ValidateBoundary(AgentExecutionSnapshot current, bool readingTerminalReceipt = false)
    {
        if (!ManagedExternalInputRules.ValidateState(current))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.input_state_unproven");
        if (current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation ||
            current.AcceptedExitReceipt?.Classification == ExecutionExitClassification.UnsettledEffect)
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedReconciliation, "terminalization.effect_unsettled");
        ExecutionAdmissionClaim? claim = current.Admission;
        ExecutionBoundaryState? boundary = claim?.Boundary;
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        if ((!readingTerminalReceipt && current.Record.LifecycleState != AgentExecutionLifecycleState.Active) ||
            claim?.Phase != ExecutionAdmissionPhase.Closed || exit?.Classification != ExecutionExitClassification.Returned ||
            claim.EntryReceipt is not { DeliveryKind: ExecutionActivationDeliveryKind.Job } entry ||
            claim.ActivationReceipt is not { } activation || boundary is null)
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.returned_boundary_required");
        long boundaryVersion = readingTerminalReceipt
            ? current.Terminalization!.Request.ExpectedExecutionVersion : current.Record.Version;
        if (current.Continuations.Any(c => c.PredecessorExitReceiptId == exit.ExitReceiptId) ||
            boundaryVersion != exit.CommittedExecutionVersion || current.AcceptedHandoffReference is not null)
            return Fail(current, AgentExecutionTerminalizationDisposition.Conflict, "terminalization.successor_or_exit_conflict");
        if (current.ExitReceipts.Count >= QueryLimit || current.Continuations.Count >= QueryLimit ||
            current.ContinuationPayloads.Count >= QueryLimit ||
            boundary.WorkItems.Count >= QueryLimit)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.boundary_query_incomplete");
        if (boundary.HandoffIntent is not null || boundary.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled))
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.work_unsettled");
        if (claim.Scope != current.Scope || claim.AgentExecutionId != current.Record.AgentExecutionId ||
            activation.AgentExecutionId != current.Record.AgentExecutionId || activation.AdmissionId != claim.AdmissionId ||
            activation.AdmissionGeneration != claim.ExecutionVersion || activation.RunId != claim.RunId ||
            activation.PrimaryThreadId != current.Record.PrimaryThreadId || !Enum.IsDefined(activation.Kind) ||
            entry.AgentExecutionId != current.Record.AgentExecutionId || entry.AdmissionId != claim.AdmissionId ||
            entry.AdmissionGeneration != claim.ExecutionVersion || entry.RunId != claim.RunId ||
            entry.ActivationId != activation.ActivationId || entry.PayloadIdentity != activation.PayloadIdentity ||
            entry.ExecutionVersion != activation.ExecutionVersion + 1 ||
            exit.AgentExecutionId != current.Record.AgentExecutionId || exit.AdmissionId != claim.AdmissionId ||
            exit.AdmissionGeneration != claim.ExecutionVersion || exit.ActivationId != activation.ActivationId ||
            exit.RunId != claim.RunId || exit.EntryVersion != entry.ExecutionVersion ||
            exit.EntryFingerprint != ExecutionBoundaryRules.EntryFingerprint(entry) ||
            exit.ExpectedExecutionVersion < exit.EntryVersion || exit.ExpectedExecutionVersion == long.MaxValue ||
            exit.CommittedExecutionVersion != exit.ExpectedExecutionVersion + 1 ||
            exit.ControlReference is not null || boundary.AcceptanceReference is not null ||
            !SameValue(boundary.ExitReceipt, exit) || current.ExitReceipts.Count(e => e.ExitReceiptId == exit.ExitReceiptId) != 1 ||
            !current.ExitReceipts.Any(e => SameValue(e, exit)) ||
            current.ExitReceipts.Select(e => e.ExitReceiptId).Distinct(StringComparer.Ordinal).Count() != current.ExitReceipts.Count ||
            current.ExitReceipts.Select(e => e.AdmissionId).Distinct(StringComparer.Ordinal).Count() != current.ExitReceipts.Count ||
            boundary.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 ||
            boundary.WorkItems.Any(w => !Enum.IsDefined(w.Kind) || !IsIdentity(w.WorkId)) ||
            boundary.WorkItems.Select(w => w.WorkId).Distinct(StringComparer.Ordinal).Count() != boundary.WorkItems.Count ||
            exit.CheckpointBinding is not { } binding || boundary.ObservedCheckpoint != binding ||
            binding.SourceRunId != claim.RunId || binding.ActivationId != activation.ActivationId ||
            binding.PrimaryThreadId != current.Record.PrimaryThreadId ||
            !boundary.CheckpointBindings.Contains(binding) || !exit.AuthoritySeal.References.AssociationsComplete ||
            exit.AuthoritySeal.BlockingReferenceIds.Count != 0)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.boundary_identity_unproven");
        AgentExecutionStoreRules.ValidateReferences(current.References);
        AgentExecutionStoreRules.ValidateReferences(boundary.RuntimeReferences);
        AgentExecutionStoreRules.ValidateReferences(exit.AuthoritySeal.References);
        AgentExecutionReferences sealedReferences = exit.AuthoritySeal.References;
        if (!SameValue(current.References, sealedReferences with { WorkflowCheckpointId = binding.CheckpointId }) ||
            !ExecutionBoundaryRules.Contains(sealedReferences, boundary.RuntimeReferences) ||
            !sealedReferences.RunIds.Contains(claim.RunId, StringComparer.Ordinal) ||
            !sealedReferences.JobIds.Contains(entry.DeliveryId, StringComparer.Ordinal) ||
            new[] { sealedReferences.RunIds.Count, sealedReferences.JobIds.Count, sealedReferences.ApprovalIds.Count,
                sealedReferences.ToolExecutionIds.Count, sealedReferences.EvidenceIds.Count }.Any(n => n >= QueryLimit))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.seal_incomplete");
        return null;
    }

    private static bool CheckpointMatches(AgentExecutionSnapshot current, RunExitReceipt exit, WorkflowCheckpoint? checkpoint) =>
        exit.CheckpointBinding is { } binding && binding.Schema == ExecutionCheckpointIdentity.Schema &&
        checkpoint is not null && checkpoint.CheckpointId == binding.CheckpointId &&
        InScope(current, checkpoint.SessionId, checkpoint.AgentId, checkpoint.ThreadId) &&
        checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) == binding.SourceRunId &&
        checkpoint.Kind is WorkflowCheckpointKind.Completed or WorkflowCheckpointKind.ApprovalRejected &&
        ExecutionCheckpointIdentity.Compute(checkpoint) == binding.CanonicalDigest;

    private static bool HasConsumedExternalInput(AgentExecutionSnapshot current, AgentRunJobDescriptor job, AgentRunResult? result)
    {
        if (result?.PendingExternalInput is not { } pending || result.IsCompleted ||
            !ManagedExternalInputRules.ValidateState(current) ||
            ManagedExternalInputRules.Find(current, pending.RequestId) is not { Response: { InputApplied: true } } input ||
            !SameValue(pending, input.Request) || result.Checkpoint is not { Kind: WorkflowCheckpointKind.AwaitingExternalInput } checkpoint ||
            checkpoint.CheckpointId != pending.Checkpoint.CheckpointId ||
            ExecutionCheckpointIdentity.Compute(checkpoint) != input.CheckpointDigest)
            return false;
        RunExitReceipt[] waits = current.ExitReceipts.Where(exit =>
            exit.AdmissionId == input.SourceAdmissionId && exit.AdmissionGeneration == input.SourceAdmissionGeneration &&
            exit.ActivationId == input.SourceActivationId && exit.RunId == pending.RunId &&
            exit.Classification == ExecutionExitClassification.WaitingForHumanInput &&
            exit.ControlReference == new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, pending.RequestId) &&
            exit.CheckpointBinding?.CheckpointId == checkpoint.CheckpointId &&
            exit.CheckpointBinding.CanonicalDigest == input.CheckpointDigest &&
            exit.AuthoritySeal.References.JobIds.Contains(job.JobId, StringComparer.Ordinal)).ToArray();
        return waits.Length == 1 && current.Continuations.Count(operation =>
            operation.RequestId == input.Response.ContinuationRequestId &&
            operation.Intent == ExecutionContinuationIntent.ExternalInputContinuation &&
            operation.PredecessorExitReceiptId == waits[0].ExitReceiptId) == 1;
    }

    private static AgentExecutionTerminalizationResult? ValidateApproval(AgentExecutionSnapshot current,
        ExecutionTerminalizationApprovalAuthority authority)
    {
        ApprovalRequest approval = authority.Request;
        ApprovalResolution? resolution = authority.Resolution;
        ApprovalContinuation? continuation = authority.Continuation;
        string? sourceRunId = approval.Checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId);
        if (!InScope(current, approval.Session.SessionId, approval.Thread.AgentId, approval.Thread.ThreadId) ||
            approval.Thread.SessionId != current.Scope.SessionId ||
            !InScope(current, approval.Checkpoint.SessionId, approval.Checkpoint.AgentId, approval.Checkpoint.ThreadId) ||
            sourceRunId is null || !current.References.RunIds.Contains(sourceRunId, StringComparer.Ordinal) ||
            approval.Checkpoint.ApprovalId != approval.ApprovalId ||
            !current.ExitReceipts.Any(e => e.Classification == ExecutionExitClassification.WaitingForApproval &&
                e.RunId == sourceRunId && e.ControlReference == new ExecutionControlReference(ExecutionControlReferenceKind.Approval, approval.ApprovalId) &&
                e.CheckpointBinding?.CheckpointId == approval.Checkpoint.CheckpointId &&
                e.CheckpointBinding.CanonicalDigest == ExecutionCheckpointIdentity.Compute(approval.Checkpoint)))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.approval_identity_unproven");
        if (resolution is null)
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.approval_pending");
        if (resolution.ApprovalId != approval.ApprovalId || !Enum.IsDefined(resolution.Decision) ||
            resolution.Metadata?.GetValueOrDefault(ApprovalMetadataKeys.ContinuationProtocol) != ApprovalContinuationProtocols.DecisionClaimV1)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.approval_protocol_unproven");
        if (resolution.Decision is ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled)
            return continuation is null && AgentExecutionDeniedApprovalProvenance.HasSettled(current, approval.ApprovalId, resolution)
                ? null : Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.denial_unsettled");
        if (continuation is null || continuation.State == ApprovalContinuationState.Claimed)
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedStop, "terminalization.approval_continuation_unsettled");
        if (continuation.State != ApprovalContinuationState.Applied || continuation.AppliedAtUtc is null ||
            !IsIdentity(continuation.ClaimId) || continuation.ApprovalId != approval.ApprovalId ||
            !InScope(current, continuation.SessionId, continuation.AgentId, continuation.ThreadId) ||
            continuation.SourceRunId != sourceRunId || continuation.CheckpointId != approval.Checkpoint.CheckpointId ||
            continuation.ToolCallId != approval.ToolCall?.CallId)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.approval_claim_unproven");
        return null;
    }

    private static AgentExecutionTerminalizationResult? ValidateTool(AgentExecutionSnapshot current, ToolExecutionState tool,
        IReadOnlyList<ExecutionTerminalizationApprovalAuthority> approvals)
    {
        ToolExecutionPreparation preparation = tool.Preparation;
        if (!InScope(current, preparation.SessionId, preparation.AgentId, preparation.ThreadId) ||
            !current.References.RunIds.Contains(preparation.RunId, StringComparer.Ordinal) ||
            !Enum.IsDefined(preparation.SourceKind) || !Enum.IsDefined(tool.Lifecycle) || !Enum.IsDefined(tool.EffectKnowledge))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.tool_identity_unproven");
        if (tool.EffectKnowledge == ToolEffectKnowledge.Unknown || tool.Lifecycle != ToolExecutionLifecycleState.Terminal)
            return Fail(current, AgentExecutionTerminalizationDisposition.NeedReconciliation, "terminalization.tool_effect_unsettled");
        if (!ToolExecutionStateRules.IsCoherentTerminal(tool) ||
            tool.StartClaimId is not null && !IsIdentity(tool.StartClaimId))
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.tool_terminal_unproven");
        if (preparation.SourceKind == ToolExecutionSourceKind.Direct)
            return preparation.ApprovalClaim is null ? null :
                Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.tool_claim_unproven");
        ApprovalContinuationClaimIdentity? claim = preparation.ApprovalClaim;
        ExecutionTerminalizationApprovalAuthority? approval = claim is null ? null :
            approvals.SingleOrDefault(a => a.Request.ApprovalId == claim.ApprovalId);
        if (approval?.Resolution?.Decision != ApprovalDecisionKind.Approved ||
            approval.Continuation?.State != ApprovalContinuationState.Applied || approval.Continuation.Identity != claim ||
            approval.Request.ToolCall?.CallId != preparation.CallId || approval.Request.ToolDefinition?.ToolId != preparation.ToolId)
            return Fail(current, AgentExecutionTerminalizationDisposition.Unknown, "terminalization.tool_claim_unproven");
        return null;
    }

    private static bool IsCode(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    private static bool IsDigest(string? value) => value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value.AsSpan(7).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    private static bool SameValue<T>(T left, T right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static bool SameIds(IReadOnlyList<string> expected, IEnumerable<string> observed)
    {
        string[] ids = observed.ToArray();
        return ids.Length == ids.Distinct(StringComparer.Ordinal).Count() &&
            expected.Count == ids.Length && expected.All(id => ids.Contains(id, StringComparer.Ordinal));
    }
    private static bool InScope(AgentExecutionSnapshot current, string sessionId, string agentId, string threadId) =>
        current.Scope.SessionId == sessionId && current.Scope.AgentId == agentId && current.Record.PrimaryThreadId == threadId;
    private static AgentExecutionLifecycleState Lifecycle(AgentExecutionTerminalOutcome outcome) =>
        outcome == AgentExecutionTerminalOutcome.Succeeded ? AgentExecutionLifecycleState.Completed : AgentExecutionLifecycleState.Failed;
    private static AgentExecutionTerminalizationResult Fail(AgentExecutionSnapshot current,
        AgentExecutionTerminalizationDisposition disposition, string issue) => new(disposition, [issue], current);
}
