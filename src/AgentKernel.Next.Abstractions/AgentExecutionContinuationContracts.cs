using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

public enum ExecutionContinuationIntent { NormalResume, ApprovalContinuation, BudgetSegment, VerificationFeedback, ExternalInputContinuation }
public sealed record ExecutionContinuationPlan(string AdmissionId, string ActivationId, string RunId)
{
    public string ActivationPayloadIdentity { get; init; } = string.Empty;
}
/// <summary>Immutable request ownership and stable plan; not a copy of any execution authority.</summary>
public sealed record ExecutionContinuationRecord(string RequestId, AgentExecutionScope Scope,
    string AgentExecutionId, long ExpectedExecutionVersion, string PredecessorExitReceiptId,
    string Fingerprint, string Schema, ExecutionContinuationIntent Intent, ExecutionContinuationPlan Plan,
    long BoundExecutionVersion, DateTimeOffset CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedback? VerificationFeedback { get; init; }
}
/// <summary>Controlled durable content slot; never emit this payload in diagnostics.</summary>
public sealed record ExecutionContinuationPayload(string RequestId,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(ExecutionContinuationPayloadConverter))] AgentRunJobPayload Payload);
public sealed record ExecutionContinuationBindRequest(string RequestId, AgentExecutionScope Scope,
    string AgentExecutionId, long ExpectedExecutionVersion, string PredecessorExitReceiptId,
    string Fingerprint, string Schema, ExecutionContinuationIntent Intent, ExecutionContinuationPlan Plan,
    AgentRunJobPayload Payload)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionBudgetBinding? BudgetBinding { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedback? VerificationFeedback { get; init; }
}
public enum ExecutionContinuationWriteOutcome { Bound, Idempotent, Conflict, NotFound }
public sealed record ExecutionContinuationWriteResult(ExecutionContinuationWriteOutcome Outcome,
    ExecutionContinuationRecord? Continuation = null, AgentExecutionSnapshot? Snapshot = null);
public interface IAgentExecutionContinuationStore : IAgentExecutionBoundaryStore
{
    Task<ExecutionContinuationWriteResult> TryBindContinuationAsync(ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default);
    Task<ExecutionContinuationRecord?> GetContinuationAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default);
}

public static class ExecutionContinuationRules
{
    public static ExecutionContinuationWriteResult Bind(AgentExecutionSnapshot current, ExecutionContinuationBindRequest request)
        => request.Intent == ExecutionContinuationIntent.ExternalInputContinuation
            ? new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current)
            : BindCore(current, request);

    internal static ExecutionContinuationWriteResult BindManagedExternalInput(
        AgentExecutionSnapshot current, ExecutionContinuationBindRequest request) => BindCore(current, request);

    private static ExecutionContinuationWriteResult BindCore(AgentExecutionSnapshot current, ExecutionContinuationBindRequest request)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (new[] { request.RequestId, request.AgentExecutionId, request.PredecessorExitReceiptId, request.Fingerprint, request.Schema,
            request.Plan.AdmissionId, request.Plan.ActivationId, request.Plan.RunId, request.Plan.ActivationPayloadIdentity }.Any(string.IsNullOrWhiteSpace) ||
            request.ExpectedExecutionVersion < 1 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Complete continuation identity required.", nameof(request));
        if (current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId) return new(ExecutionContinuationWriteOutcome.NotFound);
        if (!ManagedExternalInputRules.ValidateState(current) ||
            request.Intent != ExecutionContinuationIntent.ExternalInputContinuation && request.Payload.ExternalInputResumeRequest is not null)
            return new(ExecutionContinuationWriteOutcome.Conflict, null, current);
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) || !ExecutionIterationBudgetRules.ValidateSnapshot(current))
            return new(ExecutionContinuationWriteOutcome.Conflict, null, current);
        ExecutionContinuationRecord? existing = current.Continuations.SingleOrDefault(r => r.RequestId == request.RequestId);
        if (existing is not null)
        {
            bool same = ExecutionIterationBudgetRules.ContinuationRetryMatches(current, request, existing) &&
                existing.ExpectedExecutionVersion == request.ExpectedExecutionVersion && existing.PredecessorExitReceiptId == request.PredecessorExitReceiptId &&
                JsonSerializer.Serialize(existing.VerificationFeedback) == JsonSerializer.Serialize(request.VerificationFeedback) &&
                existing.Fingerprint == request.Fingerprint && existing.Schema == request.Schema && existing.Intent == request.Intent &&
                JsonSerializer.Serialize(current.ContinuationPayloads.SingleOrDefault(p => p.RequestId == request.RequestId)) == JsonSerializer.Serialize(new ExecutionContinuationPayload(request.RequestId, request.Payload));
            return new(same ? ExecutionContinuationWriteOutcome.Idempotent : ExecutionContinuationWriteOutcome.Conflict, existing, current);
        }
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        if (current.Record.Version != request.ExpectedExecutionVersion || AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) ||
            current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation || exit is null || exit.ExitReceiptId != request.PredecessorExitReceiptId ||
            exit.CheckpointBinding is null || !exit.AuthoritySeal.References.AssociationsComplete || exit.AuthoritySeal.BlockingReferenceIds.Count != 0 ||
            current.Continuations.Any(r => r.PredecessorExitReceiptId == request.PredecessorExitReceiptId || r.Plan.AdmissionId == request.Plan.AdmissionId || r.Plan.ActivationId == request.Plan.ActivationId) ||
            current.ExitReceipts.Any(r => r.AdmissionId == request.Plan.AdmissionId || r.ActivationId == request.Plan.ActivationId) ||
            !HasSafePredecessor(current, exit) ||
            current.Record.Version != exit.CommittedExecutionVersion + (current.AcceptedHandoffReference is null ? 0 : 1) ||
            (request.Intent is ExecutionContinuationIntent.NormalResume or ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback && current.Record.LifecycleState != AgentExecutionLifecycleState.Active) ||
            (request.Intent is ExecutionContinuationIntent.NormalResume or ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback && current.References.RunIds.Contains(request.Plan.RunId, StringComparer.Ordinal)) ||
            (request.Intent is ExecutionContinuationIntent.ApprovalContinuation or ExecutionContinuationIntent.ExternalInputContinuation && request.Plan.RunId != exit.RunId) ||
            (request.Intent == ExecutionContinuationIntent.ExternalInputContinuation &&
                (request.Payload.ExternalInputResumeRequest is not { } input ||
                 !ManagedExternalInputRules.MatchesPending(current, input.Submission))) ||
            (request.Intent is ExecutionContinuationIntent.NormalResume or ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback && (exit.Classification != ExecutionExitClassification.Returned || current.Admission!.Phase != ExecutionAdmissionPhase.Closed)) ||
            (request.Intent == ExecutionContinuationIntent.ApprovalContinuation && (exit.Classification != ExecutionExitClassification.WaitingForApproval ||
                (current.Admission!.Phase == ExecutionAdmissionPhase.Yielded ? current.Record.LifecycleState != AgentExecutionLifecycleState.WaitingForApproval :
                    current.Admission.Phase != ExecutionAdmissionPhase.Closed || current.Record.LifecycleState != AgentExecutionLifecycleState.Active || current.AcceptedHandoffReference is null))))
            return new(ExecutionContinuationWriteOutcome.Conflict, null, current);
        long version = checked(current.Record.Version + 1);
        if (!ExecutionIterationBudgetRules.TryBindContinuation(current, request, version, out ExecutionIterationBudgetState? budget))
            return new(ExecutionContinuationWriteOutcome.Conflict, null, current);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ExecutionContinuationRecord record = new(request.RequestId, request.Scope, request.AgentExecutionId, request.ExpectedExecutionVersion,
            request.PredecessorExitReceiptId, request.Fingerprint, request.Schema, request.Intent, request.Plan, version, now)
        { VerificationFeedback = request.VerificationFeedback };
        AgentExecutionSnapshot updated = current with { Record = current.Record with { Version = version, UpdatedAt = now },
            Continuations = current.Continuations.Append(record).ToArray(),
            ContinuationPayloads = current.ContinuationPayloads.Append(new(request.RequestId, request.Payload)).ToArray(), IterationBudget = budget };
        return new(ExecutionContinuationWriteOutcome.Bound, record, updated);
    }

    private static bool HasSafePredecessor(AgentExecutionSnapshot current, RunExitReceipt receipt)
    {
        ExecutionAdmissionClaim? claim = current.Admission;
        ExecutionBoundaryState? boundary = claim?.Boundary;
        if (claim?.ActivationReceipt is null || claim.EntryReceipt is null || boundary is null || boundary.HandoffIntent is not null ||
            receipt.AdmissionId != claim.AdmissionId || receipt.AdmissionGeneration != claim.ExecutionVersion ||
            receipt.ActivationId != claim.ActivationReceipt.ActivationId || receipt.RunId != claim.RunId ||
            receipt.EntryVersion != claim.EntryReceipt.ExecutionVersion || receipt.EntryFingerprint != ExecutionBoundaryRules.EntryFingerprint(claim.EntryReceipt) ||
            boundary.ObservedCheckpoint != receipt.CheckpointBinding || boundary.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 ||
            boundary.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled)) return false;
        string identity = JsonSerializer.Serialize(receipt);
        return JsonSerializer.Serialize(boundary.ExitReceipt) == identity &&
            current.ExitReceipts.Count(r => r.ExitReceiptId == receipt.ExitReceiptId && JsonSerializer.Serialize(r) == identity) == 1 &&
            JsonSerializer.Serialize(current.References) == JsonSerializer.Serialize(receipt.AuthoritySeal.References with { WorkflowCheckpointId = receipt.CheckpointBinding!.CheckpointId });
    }

    public static bool Owns(AgentExecutionSnapshot current, string? requestId, string admissionId)
    {
        ExecutionContinuationRecord? owner = current.Continuations.SingleOrDefault(r => r.Plan.AdmissionId == admissionId);
        return owner is null ? requestId is null : owner.RequestId == requestId;
    }
    public static bool OwnsPredecessor(AgentExecutionSnapshot current, string? requestId, string? exitId)
    {
        ExecutionContinuationRecord? owner = current.Continuations.SingleOrDefault(r => r.PredecessorExitReceiptId == exitId);
        return owner is null ? requestId is null : owner.RequestId == requestId;
    }
    public static long BindingOffset(AgentExecutionSnapshot current, string exitId) =>
        current.Continuations.Any(r => r.PredecessorExitReceiptId == exitId && r.BoundExecutionVersion == r.ExpectedExecutionVersion + 1) ? 1 : 0;

    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionReserveRequest request) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        ExecutionStartRules.Allows(current, request) &&
        Owns(current, request.ContinuationRequestId, request.AdmissionId) &&
        OwnsPredecessor(current, request.ContinuationRequestId, request.PredecessorExitReceiptId) &&
        PlanMatches(current, request.AdmissionId, request.RunId);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionPhaseUpdateRequest request) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        ExecutionStartRules.Allows(current, request) &&
        Owns(current, request.ContinuationRequestId, request.AdmissionId);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionReadyRequest request) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        ExecutionStartRules.Allows(current, request) &&
        Owns(current, request.ContinuationRequestId, request.AdmissionId) && PlanMatches(current, request.AdmissionId, request.RunId, request.Kind) && ApprovalMatches(current, request.AdmissionId, request.ApprovalId);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionActivationRequest request) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        ExecutionStartRules.Allows(current, request) &&
        Owns(current, request.ContinuationRequestId, request.AdmissionId) && PlanMatches(current, request.AdmissionId, request.RunId, request.Kind, request.ActivationId) && ApprovalMatches(current, request.AdmissionId, request.ApprovalId) &&
        (!current.Continuations.Any(r => r.Plan.AdmissionId == request.AdmissionId) ||
         current.Continuations.Single(r => r.Plan.AdmissionId == request.AdmissionId).Plan.ActivationPayloadIdentity == request.PayloadIdentity);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionActivationEntryRequest request) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        ExecutionStartRules.Allows(current, request) &&
        Owns(current, request.ContinuationRequestId, request.AdmissionId) && PlanMatches(current, request.AdmissionId, request.RunId, activationId: request.ActivationId) &&
        (!current.Continuations.Any(r => r.Plan.AdmissionId == request.AdmissionId) ||
            (request.DeliveryKind == ExecutionActivationDeliveryKind.Job && current.Admission?.ActivationReceipt is { } activation &&
             request.DeliveryId == (activation.Kind switch
             {
                 ExecutionActivationKind.Run => request.RunId,
                 ExecutionActivationKind.ExternalInputResume => CreateExternalInputResumeJobId(
                     AgentExecutionActivationFence.FromReceipt(activation), current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId),
                 _ => CreateApprovalResumeJobId(AgentExecutionActivationFence.FromReceipt(activation), current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId)
             })));
    public static string CreateApprovalResumeJobId(AgentExecutionActivationFence fence, string sessionId, string agentId, string threadId)
    {
        string material = string.Join("\n", "agent-execution-approval-resume-job-v1", sessionId, agentId, threadId,
            fence.AgentExecutionId, fence.AdmissionId, fence.AdmissionGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture), fence.RunId, fence.ActivationId);
        return $"approval-resume-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material))).ToLowerInvariant()}";
    }
    public static string CreateExternalInputResumeJobId(AgentExecutionActivationFence fence, string sessionId, string agentId, string threadId)
    {
        string material = string.Join("\n", "agent-execution-external-input-job-v1", sessionId, agentId, threadId,
            fence.AgentExecutionId, fence.AdmissionId, fence.AdmissionGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            fence.RunId, fence.ActivationId);
        return $"external-input-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material))).ToLowerInvariant()}";
    }
    private static bool PlanMatches(AgentExecutionSnapshot current, string admissionId, string runId, ExecutionActivationKind? kind = null, string? activationId = null)
    {
        ExecutionContinuationRecord? owner = current.Continuations.SingleOrDefault(r => r.Plan.AdmissionId == admissionId);
        if (kind == ExecutionActivationKind.ExternalInputResume && owner?.Intent != ExecutionContinuationIntent.ExternalInputContinuation)
            return false;
        if (owner?.Intent == ExecutionContinuationIntent.ExternalInputContinuation &&
            (!ManagedExternalInputRules.ValidateState(current) ||
             current.ManagedExternalInputs?.Requests.Count(r => r.Response?.ContinuationRequestId == owner.RequestId) != 1))
            return false;
        return owner is null || (owner.Plan.RunId == runId && (activationId is null || owner.Plan.ActivationId == activationId) &&
            (kind is null || kind == (owner.Intent switch
            {
                ExecutionContinuationIntent.ApprovalContinuation => ExecutionActivationKind.ApprovalResume,
                ExecutionContinuationIntent.ExternalInputContinuation => ExecutionActivationKind.ExternalInputResume,
                _ => ExecutionActivationKind.Run
            })));
    }
    private static bool ApprovalMatches(AgentExecutionSnapshot current, string admissionId, string? approvalId)
    {
        ExecutionContinuationRecord? owner = current.Continuations.SingleOrDefault(r => r.Plan.AdmissionId == admissionId);
        return owner is null || (owner.Intent != ExecutionContinuationIntent.ApprovalContinuation ? approvalId is null :
            current.ContinuationPayloads.SingleOrDefault(p => p.RequestId == owner.RequestId)?.Payload.ApprovalResumeRequest?.ApprovalId == approvalId);
    }
}
