using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Classifies an already identity-checked durable delivery. This is a read-only observation,
/// never admission, recovery, or dispatch permission. In particular it never returns null:
/// callers use null exclusively to continue their not-yet-submitted delivery path.
/// </summary>
internal static class SubmittedExecutionDeliveryObservation
{
    /// <summary>
    /// A missing admission generation is not evidence that no Job was submitted. This guard
    /// only permits the original early-stage path; it never recovers a fence from Job payloads.
    /// Absence relies on the Job store's atomic descriptor/payload create contract.
    /// </summary>
    internal static async Task<bool> ProvesNoEarlyDeliveryAsync(
        AgentExecutionSnapshot current, ExecutionContinuationPlan plan, string requestId,
        long boundVersion, string? predecessorExitId, ExecutionActivationKind kind,
        IAgentRunJobStore jobs, Func<CancellationToken, Task<AgentExecutionSnapshot?>> readExecution,
        CancellationToken cancellationToken)
    {
        bool early = predecessorExitId is null
            ? current.Record.LifecycleState == AgentExecutionLifecycleState.Created && current.Admission is null &&
                current.Record.Version == boundVersion && current.AcceptedExitReceipt is null && current.ExitReceipts.Count == 0
            : current.Record.Version >= boundVersion && current.Record.Version <= boundVersion + 1 &&
                current.AcceptedExitReceipt?.ExitReceiptId == predecessorExitId &&
                current.Admission?.Boundary?.ExitReceipt?.ExitReceiptId == predecessorExitId &&
                current.Admission.Phase is ExecutionAdmissionPhase.Closed or ExecutionAdmissionPhase.Yielded &&
                current.Admission.Boundary.WorkItems.All(x => x.Outcome == ExecutionWorkOutcome.Settled);
        if (!early || !Enum.IsDefined(kind)) return false;
        try
        {
            if (kind == ExecutionActivationKind.Run)
            {
                if (await jobs.GetAsync(plan.RunId, cancellationToken) is not null ||
                    await jobs.GetPayloadAsync(plan.RunId, cancellationToken) is not null) return false;
            }
            else
            {
                // Approval JobId includes the unavailable generation. Do not guess it from a
                // version or mistake a rolled-back Execution record for an absent delivery.
                IReadOnlyList<AgentRunJobDescriptor> observed = await jobs.QueryAsync(
                    new(current.Scope.SessionId, current.Record.PrimaryThreadId, current.Scope.AgentId, Take: 1000), cancellationToken);
                if (observed.Count >= 1000 || observed.Select(x => x.JobId).Distinct(StringComparer.Ordinal).Count() != observed.Count)
                    return false;
                foreach (AgentRunJobDescriptor candidate in observed)
                {
                    if (candidate.SessionId != current.Scope.SessionId || candidate.ThreadId != current.Record.PrimaryThreadId ||
                        candidate.AgentId != current.Scope.AgentId) return false;
                    AgentRunJobPayload? payload = await jobs.GetPayloadAsync(candidate.JobId, cancellationToken);
                    if (payload is null || payload.JobId != candidate.JobId || payload.Kind != candidate.Kind ||
                        !Enum.IsDefined(payload.Kind) ||
                        !HasSinglePayload(payload) ||
                        payload.Agent.AgentId != current.Scope.AgentId ||
                        (payload.RunRequest?.SessionId ?? payload.ApprovalResumeRequest?.SessionId ?? payload.ExternalInputResumeRequest?.SessionId) != current.Scope.SessionId ||
                        (payload.RunRequest?.ThreadId ?? payload.ApprovalResumeRequest?.ThreadId ?? payload.ExternalInputResumeRequest?.ThreadId) != current.Record.PrimaryThreadId)
                        return false;
                    AgentExecutionActivationFence? fence = payload.RunRequest?.Options?.ExecutionAdmission ??
                        payload.ApprovalResumeRequest?.ExecutionAdmission ?? payload.ExternalInputResumeRequest?.ExecutionAdmission;
                    if (fence is not null &&
                        ((fence.AgentExecutionId == current.Record.AgentExecutionId && fence.ContinuationRequestId == requestId) ||
                         fence.AdmissionId == plan.AdmissionId || fence.ActivationId == plan.ActivationId)) return false;
                }
            }
            AgentExecutionSnapshot? refreshed = await readExecution(cancellationToken);
            return refreshed is not null && JsonSerializer.Serialize(current) == JsonSerializer.Serialize(refreshed);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    internal static async Task<ExecutionDeliveryResult> ReadAsync(
        AgentExecutionSnapshot current, string admissionId, string? predecessorExitId,
        AgentRunJobDescriptor job, IToolExecutionStateStore? tools,
        Func<CancellationToken, Task<AgentExecutionSnapshot?>> readExecution,
        Func<CancellationToken, Task<AgentRunJobDescriptor?>> readJob,
        CancellationToken cancellationToken)
    {
        if (tools is null) return Unknown("tool.store_unavailable", job);
        try
        {
            IReadOnlyList<ToolExecutionState> states = await tools.QueryToolExecutionStatesAsync(
                new(current.Scope.SessionId, current.Record.PrimaryThreadId, current.Scope.AgentId, Take: 1000), cancellationToken);
            if (states.Count >= 1000) return Unknown("tool.query_incomplete", job);
            if (states.Select(x => x.ExecutionId).Distinct(StringComparer.Ordinal).Count() != states.Count ||
                states.Any(x => x.Preparation.SessionId != current.Scope.SessionId ||
                    x.Preparation.ThreadId != current.Record.PrimaryThreadId || x.Preparation.AgentId != current.Scope.AgentId))
                return Unknown("tool.scope_unproven", job);
            // Unknown on a terminal record is unresolved, not a normal in-flight window.
            if (states.Any(x => x.Lifecycle == ToolExecutionLifecycleState.Terminal &&
                (x.EffectKnowledge == ToolEffectKnowledge.Unknown || !ToolExecutionStateRules.IsCoherentTerminal(x))))
                return Unsettled("tool.effect_unknown", job);
            ToolExecutionState[] pending = states.Where(x => x.Lifecycle != ToolExecutionLifecycleState.Terminal).ToArray();
            if (pending.Length == 0)
                return new(AgentExecutionContinuationDisposition.JobSubmitted, [], job);

            if (current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation ||
                current.Admission?.Phase == ExecutionAdmissionPhase.NeedsReconciliation ||
                current.Admission?.Boundary?.WorkItems.Any(x => x.Outcome == ExecutionWorkOutcome.Unknown) == true)
                return Unsettled("execution.reconciliation_required", job);

            if (!OwnsLiveDelivery(current, admissionId, job) || !HasSafePredecessor(current, predecessorExitId))
                return Unsettled("tool.effect_unknown", job);
            ExecutionAdmissionClaim claim = current.Admission!;
            ExecutionBoundaryState boundary = claim.Boundary!;
            // RuntimeReferences include historical references at dispatch. Only newly registered
            // identities under this exact entry may use the in-flight observation exception.
            HashSet<string> historical = current.References.ToolExecutionIds.ToHashSet(StringComparer.Ordinal);
            foreach (RunExitReceipt receipt in current.ExitReceipts)
                historical.UnionWith(receipt.AuthoritySeal.References.ToolExecutionIds);
            if (pending.Any(x => historical.Contains(x.ExecutionId) ||
                !boundary.RuntimeReferences.ToolExecutionIds.Contains(x.ExecutionId, StringComparer.Ordinal) ||
                x.Preparation.RunId != claim.RunId || !IsWellFormedPending(x, claim)))
                return Unsettled("tool.effect_unknown", job);

            // Stores are not one transaction. Do not bless a mixed-version or replaced-owner
            // observation. A normal heartbeat may extend the same lease, never replace it.
            AgentExecutionSnapshot? refreshed = await readExecution(cancellationToken);
            AgentRunJobDescriptor? refreshedJob = await readJob(cancellationToken);
            if (refreshed is null || refreshedJob is null ||
                JsonSerializer.Serialize(current) != JsonSerializer.Serialize(refreshed) ||
                !SameJobOwnerAndProjection(job, refreshedJob) || !OwnsLiveDelivery(refreshed, admissionId, refreshedJob))
                return Unknown("delivery.observation_changed", job);
            return new(AgentExecutionContinuationDisposition.JobSubmitted, [], refreshedJob);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Unknown("delivery.observation_unavailable", job);
        }
    }

    private static bool OwnsLiveDelivery(AgentExecutionSnapshot current, string admissionId, AgentRunJobDescriptor job)
    {
        // Runtime work stores the entry fingerprint, not an attempt/lease. Explicit managed
        // deliveries cannot use generic recovery; a later attempt cannot inherit old work.
        if (job.Status != AgentRunJobStatus.Running || job.Attempt != 1 || string.IsNullOrWhiteSpace(job.OwnerId) ||
            job.StartedAtUtc is null || job.CompletedAtUtc is not null || job.NextAttemptAtUtc is not null ||
            job.LeaseUntilUtc <= DateTimeOffset.UtcNow || job.LeaseUntilUtc is null ||
            job.SessionId != current.Scope.SessionId || job.AgentId != current.Scope.AgentId ||
            job.ThreadId != current.Record.PrimaryThreadId ||
            (current.Record.LifecycleState != AgentExecutionLifecycleState.Active &&
             (current.Record.LifecycleState != AgentExecutionLifecycleState.Created || current.Start?.Plan.AdmissionId != admissionId)) ||
            current.Admission is not { Phase: ExecutionAdmissionPhase.Activated,
                ActivationReceipt: { } activation, EntryReceipt: { } entry, Boundary: { } boundary } claim ||
            claim.AdmissionId != admissionId || claim.AgentExecutionId != current.Record.AgentExecutionId || claim.Scope != current.Scope ||
            activation.AgentExecutionId != claim.AgentExecutionId || activation.AdmissionId != claim.AdmissionId ||
            activation.AdmissionGeneration != claim.ExecutionVersion || activation.RunId != claim.RunId ||
            activation.PrimaryThreadId != current.Record.PrimaryThreadId ||
            entry.AgentExecutionId != claim.AgentExecutionId || entry.AdmissionId != claim.AdmissionId ||
            entry.AdmissionGeneration != claim.ExecutionVersion || entry.RunId != claim.RunId ||
            entry.ActivationId != activation.ActivationId || entry.PayloadIdentity != activation.PayloadIdentity ||
            entry.DeliveryKind != ExecutionActivationDeliveryKind.Job || entry.DeliveryId != job.JobId ||
            job.Kind != (activation.Kind switch { ExecutionActivationKind.Run => AgentRunJobKind.Run,
                ExecutionActivationKind.ApprovalResume => AgentRunJobKind.ResumeApproval,
                ExecutionActivationKind.ExternalInputResume => AgentRunJobKind.ResumeExternalInput, _ => (AgentRunJobKind)(-1) }) ||
            !Enum.IsDefined(activation.Kind) || boundary.HandoffIntent is not null || boundary.ExitReceipt is not null ||
            !boundary.RuntimeReferences.JobIds.Contains(job.JobId, StringComparer.Ordinal) ||
            !boundary.RuntimeReferences.RunIds.Contains(claim.RunId, StringComparer.Ordinal) ||
            boundary.WorkItems.Any(x => !Enum.IsDefined(x.Kind) || !Enum.IsDefined(x.Outcome) || x.Outcome == ExecutionWorkOutcome.Unknown) ||
            boundary.WorkItems.Select(x => x.WorkId).Distinct(StringComparer.Ordinal).Count() != boundary.WorkItems.Count)
            return false;
        ExecutionWorkRegistration[] runtime = boundary.WorkItems.Where(x => x.Kind == ExecutionWorkKind.Runtime).ToArray();
        return runtime.Length == 1 && runtime[0].Outcome == ExecutionWorkOutcome.InFlight &&
            runtime[0].WorkId == "runtime:" + ExecutionBoundaryRules.EntryFingerprint(entry);
    }

    private static bool HasSafePredecessor(AgentExecutionSnapshot current, string? predecessorExitId)
    {
        if (predecessorExitId is null)
            return current.AcceptedExitReceipt is null && current.ExitReceipts.Count == 0;
        RunExitReceipt? predecessor = current.AcceptedExitReceipt;
        if (predecessor is null || predecessor.ExitReceiptId != predecessorExitId ||
            predecessor.AgentExecutionId != current.Record.AgentExecutionId ||
            predecessor.AdmissionId == current.Admission!.AdmissionId ||
            predecessor.ActivationId == current.Admission.ActivationReceipt!.ActivationId ||
            predecessor.CheckpointBinding is not { } checkpoint ||
            checkpoint.PrimaryThreadId != current.Record.PrimaryThreadId || checkpoint.ActivationId != predecessor.ActivationId ||
            checkpoint.SourceRunId != predecessor.RunId || !predecessor.AuthoritySeal.References.AssociationsComplete ||
            predecessor.AuthoritySeal.BlockingReferenceIds.Count != 0 ||
            predecessor.CommittedExecutionVersion != predecessor.ExpectedExecutionVersion + 1 ||
            current.ExitReceipts.Count(x => x.ExitReceiptId == predecessorExitId) != 1 ||
            JsonSerializer.Serialize(current.ExitReceipts.Single(x => x.ExitReceiptId == predecessorExitId)) != JsonSerializer.Serialize(predecessor))
            return false;
        ExecutionActivationReceipt activation = current.Admission.ActivationReceipt;
        return activation.Kind switch
        {
            ExecutionActivationKind.Run => predecessor.Classification == ExecutionExitClassification.Returned && predecessor.RunId != activation.RunId,
            ExecutionActivationKind.ApprovalResume => predecessor.Classification == ExecutionExitClassification.WaitingForApproval && predecessor.RunId == activation.RunId &&
                predecessor.ControlReference is { Kind: ExecutionControlReferenceKind.Approval } control && control.Id == activation.ApprovalId,
            ExecutionActivationKind.ExternalInputResume => predecessor.Classification == ExecutionExitClassification.WaitingForHumanInput && predecessor.RunId == activation.RunId &&
                predecessor.ControlReference is { Kind: ExecutionControlReferenceKind.ExternalInput } input &&
                ManagedExternalInputRules.Find(current, input.Id)?.Response is { } inputResponse && inputResponse.ContinuationRequestId ==
                    current.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == activation.AdmissionId)?.RequestId,
            _ => false
        };
    }

    private static bool HasSinglePayload(AgentRunJobPayload payload) => payload.Kind switch
    {
        AgentRunJobKind.Run => payload.RunRequest is not null && payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is null,
        AgentRunJobKind.ResumeApproval => payload.RunRequest is null && payload.ApprovalResumeRequest is not null && payload.ExternalInputResumeRequest is null,
        AgentRunJobKind.ResumeExternalInput => payload.RunRequest is null && payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is not null,
        _ => false
    };

    private static bool IsWellFormedPending(ToolExecutionState state, ExecutionAdmissionClaim claim)
    {
        ToolExecutionPreparation preparation = state.Preparation;
        if (string.IsNullOrWhiteSpace(preparation.ExecutionId) || string.IsNullOrWhiteSpace(preparation.ToolId) ||
            string.IsNullOrWhiteSpace(preparation.CallId) || state.CompletedAtUtc is not null || state.Result is not null ||
            state.EffectEvidence is not null || !Enum.IsDefined(preparation.SourceKind)) return false;
        if (preparation.SourceKind == ToolExecutionSourceKind.ApprovedContinuation)
        {
            if (claim.ActivationReceipt!.Kind != ExecutionActivationKind.ApprovalResume || preparation.ApprovalClaim is not { } approval ||
                approval.ApprovalId != claim.ActivationReceipt.ApprovalId || string.IsNullOrWhiteSpace(approval.ClaimId)) return false;
        }
        else if (preparation.ApprovalClaim is not null) return false;
        return state.Lifecycle switch
        {
            ToolExecutionLifecycleState.Prepared => state.EffectKnowledge == ToolEffectKnowledge.KnownNotExecuted &&
                state.StartClaimId is null && state.StartedAtUtc is null,
            ToolExecutionLifecycleState.Started => state.EffectKnowledge == ToolEffectKnowledge.Unknown &&
                !string.IsNullOrWhiteSpace(state.StartClaimId) && state.StartedAtUtc is not null,
            _ => false
        };
    }

    private static bool SameJobOwnerAndProjection(AgentRunJobDescriptor before, AgentRunJobDescriptor after) =>
        after.LeaseUntilUtc >= before.LeaseUntilUtc &&
        JsonSerializer.Serialize(before with { LeaseUntilUtc = null, HeartbeatAtUtc = null }) ==
        JsonSerializer.Serialize(after with { LeaseUntilUtc = null, HeartbeatAtUtc = null });

    private static ExecutionDeliveryResult Unknown(string code, AgentRunJobDescriptor job) =>
        new(AgentExecutionContinuationDisposition.Unknown, [code], job);
    private static ExecutionDeliveryResult Unsettled(string code, AgentRunJobDescriptor job) =>
        new(AgentExecutionContinuationDisposition.NeedReconciliation, [code], job);
}
