using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Explicit intent only. No effect outcome, receipt or dispatch permission is accepted.</summary>
public sealed record AgentExecutionAbandonRequest(AgentExecutionScope Scope, string AgentExecutionId,
    string RequestId, long ExpectedExecutionVersion, string ReasonCode, string? SanitizedReason = null);

/// <summary>Immutable logical child of Execution, not another authority ledger.</summary>
public sealed record AgentExecutionAbandonRecord(AgentExecutionAbandonRequest Request,
    long CommittedExecutionVersion, DateTimeOffset CreatedAt);

public enum AgentExecutionAbandonDisposition { Abandoned, Idempotent, Conflict, NeedStop, Unknown, NotFound }
public sealed record AgentExecutionAbandonResult(AgentExecutionAbandonDisposition Disposition,
    IReadOnlyList<string> Issues, AgentExecutionSnapshot? Snapshot = null)
{
    /// <summary>Live diagnostic references only. Null means effect observation is unavailable.</summary>
    public IReadOnlyList<string>? UnresolvedToolExecutionIds { get; init; }
}

/// <summary>Optional joint capability. Hold original Execution and Job mutation locks through
/// quiescence validation and atomic request-binding/terminal CAS.</summary>
public interface IAgentExecutionAbandonStore : IAgentExecutionStore, IAgentRunJobStore
{
    Task<AgentExecutionAbandonResult> TryAbandonAsync(AgentExecutionAbandonRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Never changes historical boundaries or effect authority.</summary>
public static class AgentExecutionAbandonRules
{
    public static void Validate(AgentExecutionAbandonRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) || string.IsNullOrWhiteSpace(request.RequestId) ||
            request.ExpectedExecutionVersion < 1 || string.IsNullOrWhiteSpace(request.ReasonCode) ||
            request.ReasonCode.Length > 128 || request.ReasonCode.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ||
            request.SanitizedReason is { } reason && (reason.Length > 512 || reason.Any(char.IsControl)))
            throw new ArgumentException("Exact identity and a bounded, single-line reason are required.", nameof(request));
    }

    public static AgentExecutionAbandonResult Apply(AgentExecutionSnapshot current,
        AgentExecutionAbandonRequest request, IReadOnlyList<AgentRunJobDescriptor> jobs)
    {
        Validate(request);
        if (current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId)
            return new(AgentExecutionAbandonDisposition.NotFound, []);
        if (current.Abandon is { } existing)
            return existing.Request == request && current.Record.LifecycleState == AgentExecutionLifecycleState.Abandoned &&
                existing.CommittedExecutionVersion == current.Record.Version &&
                existing.CommittedExecutionVersion == checked(request.ExpectedExecutionVersion + 1)
                ? new(AgentExecutionAbandonDisposition.Idempotent, [], current)
                : Fail(current, AgentExecutionAbandonDisposition.Conflict, "abandon.request_conflict");
        if (current.Record.Version != request.ExpectedExecutionVersion || AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState))
            return Fail(current, AgentExecutionAbandonDisposition.Conflict, "abandon.version_or_terminal_conflict");
        if (!HasQuiescentBoundary(current))
            return Fail(current, AgentExecutionAbandonDisposition.NeedStop, "abandon.quiescence_unproven");
        AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
            current.Admission!.Boundary!.RuntimeReferences);
        if (references.JobIds.Any(id => !jobs.Any(j => j.JobId == id)))
            return Fail(current, AgentExecutionAbandonDisposition.Unknown, "abandon.job_unavailable");
        foreach (AgentRunJobDescriptor job in jobs)
        {
            if (job.SessionId != current.Scope.SessionId || job.AgentId != current.Scope.AgentId ||
                job.ThreadId != current.Record.PrimaryThreadId)
                return Fail(current, AgentExecutionAbandonDisposition.Unknown, "abandon.job_scope_mismatch");
            // Neither an expired lease nor a bare Failed flag proves a stopped worker.
            if (job.LeaseUntilUtc is not null || job.NextAttemptAtUtc is not null ||
                job.Status is not (AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or
                    AgentRunJobStatus.Cancelled or AgentRunJobStatus.WaitingForApproval or AgentRunJobStatus.Suspended))
                return Fail(current, AgentExecutionAbandonDisposition.NeedStop, "abandon.job_not_quiescent");
            if (job.CompletedAtUtc is null || job.Attempt < 1 || string.IsNullOrWhiteSpace(job.OwnerId) ||
                !HasJobExit(current, job))
                return Fail(current, AgentExecutionAbandonDisposition.Unknown, "abandon.job_exit_unproven");
        }
        if (!jobs.Any(j => j.JobId == current.Admission.EntryReceipt!.DeliveryId))
            return Fail(current, AgentExecutionAbandonDisposition.Unknown, "abandon.delivery_unavailable");
        long version = checked(current.Record.Version + 1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        // Ownership and terminality become durable in the same write: no partial operation
        // can expose a terminal state without its immutable request owner.
        AgentExecutionSnapshot updated = current with
        {
            Abandon = new(request, version, now),
            Record = current.Record with { Version = version, LifecycleState = AgentExecutionLifecycleState.Abandoned, UpdatedAt = now }
        };
        return new(AgentExecutionAbandonDisposition.Abandoned, [], updated);
    }

    private static bool HasQuiescentBoundary(AgentExecutionSnapshot current)
    {
        ExecutionAdmissionClaim? claim = current.Admission;
        ExecutionBoundaryState? boundary = claim?.Boundary;
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        if (claim?.EntryReceipt is not { DeliveryKind: ExecutionActivationDeliveryKind.Job } entry ||
            claim.ActivationReceipt is null || boundary is null || exit is null ||
            claim.Phase is not (ExecutionAdmissionPhase.Closed or ExecutionAdmissionPhase.Yielded or ExecutionAdmissionPhase.NeedsReconciliation) ||
            boundary.HandoffIntent is not null || boundary.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 ||
            boundary.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled) ||
            exit.AgentExecutionId != current.Record.AgentExecutionId || exit.AdmissionId != claim.AdmissionId ||
            exit.AdmissionGeneration != claim.ExecutionVersion || exit.ActivationId != claim.ActivationReceipt.ActivationId ||
            exit.RunId != claim.RunId || exit.EntryVersion != entry.ExecutionVersion ||
            exit.EntryFingerprint != ExecutionBoundaryRules.EntryFingerprint(entry) ||
            JsonSerializer.Serialize(boundary.ExitReceipt) != JsonSerializer.Serialize(exit) ||
            !current.ExitReceipts.Any(e => JsonSerializer.Serialize(e) == JsonSerializer.Serialize(exit))) return false;
        // A bound successor owns advancement even before it reserves admission.
        return !current.Continuations.Any(c => c.PredecessorExitReceiptId == exit.ExitReceiptId) &&
            current.Record.Version == exit.CommittedExecutionVersion + (current.AcceptedHandoffReference is null ? 0 : 1);
    }

    internal static bool HasJobExit(AgentExecutionSnapshot current, AgentRunJobDescriptor job)
    {
        int matches = 0;
        foreach (RunExitReceipt exit in current.ExitReceipts)
        {
            if (!exit.AuthoritySeal.References.JobIds.Contains(job.JobId, StringComparer.Ordinal) ||
                exit.AgentExecutionId != current.Record.AgentExecutionId ||
                current.ExitReceipts.Count(e => e.AdmissionId == exit.AdmissionId) != 1 ||
                current.ExitReceipts.Count(e => e.ExitReceiptId == exit.ExitReceiptId) != 1 ||
                // The final reservation advances once each for Ready, Activation and Entry.
                // Do not infer the generation from binding: a pre-activation close/re-reserve is legal.
                exit.EntryVersion < 4 || exit.AdmissionGeneration != exit.EntryVersion - 3 ||
                string.IsNullOrWhiteSpace(exit.EntryFingerprint)) continue;
            ExecutionContinuationRecord[] owners = current.Continuations.Where(c => c.Plan.AdmissionId == exit.AdmissionId).ToArray();
            if (current.Start is { } start && start.Plan.AdmissionId == exit.AdmissionId)
            {
                if (owners.Length == 0 && start.Scope == current.Scope && start.AgentExecutionId == exit.AgentExecutionId &&
                    MatchesDelivery(current, exit, job, start.Plan, start.RequestId, current.StartPayload, AgentRunJobKind.Run)) matches++;
                continue;
            }
            if (owners.Length != 1) continue;
            ExecutionContinuationRecord owner = owners[0];
            if (owner.Scope != current.Scope || owner.AgentExecutionId != exit.AgentExecutionId ||
                !Enum.IsDefined(owner.Intent) || current.Continuations.Count(c => c.RequestId == owner.RequestId) != 1) continue;
            ExecutionContinuationPayload[] sources = current.ContinuationPayloads.Where(p => p.RequestId == owner.RequestId).ToArray();
            if (sources.Length != 1) continue;
            AgentRunJobKind kind = owner.Intent is ExecutionContinuationIntent.NormalResume or ExecutionContinuationIntent.BudgetSegment or
                ExecutionContinuationIntent.VerificationFeedback ? AgentRunJobKind.Run :
                owner.Intent == ExecutionContinuationIntent.ExternalInputContinuation ? AgentRunJobKind.ResumeExternalInput : AgentRunJobKind.ResumeApproval;
            if (MatchesDelivery(current, exit, job, owner.Plan, owner.RequestId, sources[0], kind)) matches++;
        }
        return matches == 1;
    }

    private static bool MatchesDelivery(AgentExecutionSnapshot current, RunExitReceipt exit, AgentRunJobDescriptor job,
        ExecutionContinuationPlan plan, string requestId, ExecutionContinuationPayload? source, AgentRunJobKind kind)
    {
        // Accepted historical exits remain the authority for their own generation; the current
        // admission cannot stand in for an earlier delivery. The frozen source JobId is a request
        // identity, not the dispatched JobId, and must never be rewritten to make this proof pass.
        if (plan.AdmissionId != exit.AdmissionId || plan.ActivationId != exit.ActivationId || plan.RunId != exit.RunId ||
            string.IsNullOrWhiteSpace(plan.ActivationPayloadIdentity) || source is null || source.RequestId != requestId ||
            source.Payload.JobId != requestId || source.Payload.Kind != kind || job.Kind != kind ||
            source.Payload.Agent.AgentId != current.Scope.AgentId) return false;
        AgentRunJobPayload payload = source.Payload;
        if (kind == AgentRunJobKind.Run)
            return payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is null && payload.RunRequest is { } run &&
                run.SessionId == current.Scope.SessionId && run.ThreadId == current.Record.PrimaryThreadId && job.JobId == plan.RunId;
        if (kind == AgentRunJobKind.ResumeExternalInput)
        {
            if (payload.RunRequest is not null || payload.ApprovalResumeRequest is not null ||
                payload.ExternalInputResumeRequest is not { } input || !ManagedExternalInputRules.ValidateState(current) ||
                input.SessionId != current.Scope.SessionId || input.ThreadId != current.Record.PrimaryThreadId ||
                ManagedExternalInputRules.Find(current, input.Submission.RequestId)?.Response is not { } response ||
                response.ContinuationRequestId != requestId || response.Submission != input.Submission)
                return false;
            AgentExecutionActivationFence externalFence = new(exit.AgentExecutionId, exit.AdmissionId, exit.AdmissionGeneration,
                exit.EntryVersion - 1, exit.RunId, exit.ActivationId, plan.ActivationPayloadIdentity,
                current.Record.PrimaryThreadId, ExecutionActivationKind.ExternalInputResume);
            return job.JobId == ExecutionContinuationRules.CreateExternalInputResumeJobId(externalFence,
                current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId);
        }
        if (kind != AgentRunJobKind.ResumeApproval || payload.RunRequest is not null || payload.ExternalInputResumeRequest is not null ||
            payload.ApprovalResumeRequest is not { } approval ||
            approval.SessionId != current.Scope.SessionId || approval.ThreadId != current.Record.PrimaryThreadId) return false;
        AgentExecutionActivationFence fence = new(exit.AgentExecutionId, exit.AdmissionId, exit.AdmissionGeneration,
            exit.EntryVersion - 1, exit.RunId, exit.ActivationId, plan.ActivationPayloadIdentity,
            current.Record.PrimaryThreadId, ExecutionActivationKind.ApprovalResume, approval.ApprovalId);
        return job.JobId == ExecutionContinuationRules.CreateApprovalResumeJobId(fence,
            current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId);
    }

    private static AgentExecutionAbandonResult Fail(AgentExecutionSnapshot current,
        AgentExecutionAbandonDisposition disposition, string issue) => new(disposition, [issue], current);
}
