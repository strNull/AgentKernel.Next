using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

public sealed record ExecutionBoundaryFence(AgentExecutionScope Scope, string AgentExecutionId,
    string AdmissionId, long AdmissionGeneration, string ActivationId, string RunId,
    string EntryFingerprint, long ExecutionVersion)
{
    public long EntryVersion { get; init; }
}
public enum ExecutionWorkKind { Runtime, Model, Tool, ApprovalContinuation }
public enum ExecutionWorkOutcome { InFlight, Settled, Unknown }
public sealed record ExecutionWorkRegistration(string WorkId, ExecutionWorkKind Kind, ExecutionWorkOutcome Outcome);
public enum ExecutionExitClassification
{
    Returned, WaitingForApproval, WaitingForHumanInput, Paused, LocalFailure, CancelStopped, UnsettledEffect
}
/// <summary>Projection of the exact canonical checkpoint for the opted-in verification policy.
/// It is not authorization or a replacement for the checkpoint and Job authorities.</summary>
public enum ExecutionVerificationBoundaryKind { Other = 1, BudgetExhausted = 2 }
public sealed record ExecutionCheckpointBinding(string CheckpointId, string CanonicalDigest, string Schema,
    string SourceRunId, string ActivationId, string PrimaryThreadId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationBoundaryKind? VerificationBoundary { get; init; }
}
public enum ExecutionControlReferenceKind { Approval, ExternalInput, RunControl, HostDecision }
public sealed record ExecutionControlReference(ExecutionControlReferenceKind Kind, string Id);
public sealed record ExecutionAuthoritySeal(AgentExecutionReferences References, IReadOnlyList<string> BlockingReferenceIds);
public sealed record ExecutionHandoffIntent(string ExitReceiptId, long ExpectedVersion, DateTimeOffset BeganAtUtc);
public sealed record RunExitReceipt(string ExitReceiptId, string AgentExecutionId, string AdmissionId,
    long AdmissionGeneration, string ActivationId, string RunId, string EntryFingerprint,
    long ExpectedExecutionVersion, long CommittedExecutionVersion, ExecutionExitClassification Classification,
    ExecutionCheckpointBinding? CheckpointBinding, ExecutionAuthoritySeal AuthoritySeal,
    ExecutionControlReference? ControlReference, DateTimeOffset CommittedAtUtc)
{
    public string? CandidateIdentity { get; init; }
    public long EntryVersion { get; init; }
}
public sealed record ExecutionBoundaryState
{
    public ExecutionHandoffIntent? HandoffIntent { get; init; }
    public IReadOnlyList<ExecutionWorkRegistration> WorkItems { get; init; } = Array.Empty<ExecutionWorkRegistration>();
    public AgentExecutionReferences RuntimeReferences { get; init; } = AgentExecutionReferences.Empty;
    public ExecutionCheckpointBinding? ObservedCheckpoint { get; init; }
    public IReadOnlyList<ExecutionCheckpointBinding> CheckpointBindings { get; init; } = Array.Empty<ExecutionCheckpointBinding>();
    public RunExitReceipt? ExitReceipt { get; init; }
    public ExecutionControlReference? AcceptanceReference { get; init; }
}
public sealed record ExecutionWorkDispatchRequest(ExecutionBoundaryFence Fence, string WorkId, ExecutionWorkKind Kind);
public sealed record ExecutionWorkSettleRequest(ExecutionBoundaryFence Fence, string WorkId, ExecutionWorkOutcome Outcome);
public sealed record ExecutionAuthorityRegistrationRequest(ExecutionBoundaryFence Fence, string WorkId,
    AgentExecutionReferences References, ExecutionCheckpointBinding? CheckpointBinding = null);
public sealed record ExecutionHandoffBeginRequest(ExecutionBoundaryFence Fence, string ExitReceiptId);
public sealed record ExecutionBoundaryCommitRequest(ExecutionBoundaryFence Fence, string ExitReceiptId,
    ExecutionExitClassification Classification, ExecutionCheckpointBinding? CheckpointBinding,
    ExecutionAuthoritySeal AuthoritySeal, ExecutionControlReference? ControlReference = null)
{
    public string? CandidateIdentity { get; init; }
    /// <summary>Upper bound from the original delivery lease, checked under the execution aggregate lock.
    /// This constraint is not a lease grant or a substitute for reading original Job authority.</summary>
    public DateTimeOffset? JobLeaseNotAfterUtc { get; init; }
}
public sealed record ExecutionHandoffAcceptRequest(ExecutionBoundaryFence Fence, string ExitReceiptId,
    ExecutionControlReference AcceptanceReference)
{
    public string? ContinuationRequestId { get; init; }
}

/// <summary>Trusted persistence mechanism. External authority validation belongs to the Kernel coordinator.</summary>
public interface IAgentExecutionBoundaryStore : IAgentExecutionAdmissionStore
{
    Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId, CancellationToken cancellationToken = default);
    Task<ExecutionAdmissionWriteResult> BeginHandoffAsync(ExecutionHandoffBeginRequest request, CancellationToken cancellationToken = default);
    Task<ExecutionAdmissionWriteResult> CommitBoundaryAsync(ExecutionBoundaryCommitRequest request, CancellationToken cancellationToken = default);
    Task<ExecutionAdmissionWriteResult> AcceptHandoffAsync(ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken = default);
    /// <summary>Persist registration, then synchronously start dispatch while holding the same cross-process fence. Never await the dispatched operation in the callback.</summary>
    Task<ExecutionAdmissionWriteResult> TryDispatchWorkAsync(ExecutionWorkDispatchRequest request, Action dispatch, CancellationToken cancellationToken = default);
    Task<ExecutionAdmissionWriteResult> SettleWorkAsync(ExecutionWorkSettleRequest request, CancellationToken cancellationToken = default);
    Task<ExecutionAdmissionWriteResult> RegisterAuthorityReferencesAsync(ExecutionAuthorityRegistrationRequest request, CancellationToken cancellationToken = default);
}

public static class ExecutionBoundaryRules
{
    public static string EntryFingerprint(ExecutionActivationEntryReceipt receipt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt))));
    public static ExecutionBoundaryFence CreateFence(AgentExecutionSnapshot snapshot)
    {
        ExecutionAdmissionClaim claim = snapshot.Admission ?? throw new InvalidOperationException("Admission missing.");
        ExecutionActivationEntryReceipt entry = claim.EntryReceipt ?? throw new InvalidOperationException("Entry missing.");
        return new(snapshot.Scope, snapshot.Record.AgentExecutionId, claim.AdmissionId, claim.ExecutionVersion,
            entry.ActivationId, claim.RunId, EntryFingerprint(entry), snapshot.Record.Version) { EntryVersion = entry.ExecutionVersion };
    }
    public static bool Matches(AgentExecutionSnapshot current, ExecutionBoundaryFence fence) =>
        !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
        current.Scope == fence.Scope && current.Record.AgentExecutionId == fence.AgentExecutionId &&
        current.Admission is { EntryReceipt: not null, ActivationReceipt: not null } claim &&
        claim.Scope == fence.Scope && claim.AgentExecutionId == fence.AgentExecutionId &&
        claim.AdmissionId == fence.AdmissionId && claim.ExecutionVersion == fence.AdmissionGeneration &&
        claim.RunId == fence.RunId && claim.ActivationReceipt.ActivationId == fence.ActivationId &&
        claim.EntryReceipt.ExecutionVersion == fence.EntryVersion &&
        EntryFingerprint(claim.EntryReceipt) == fence.EntryFingerprint;
    public static bool CanReserve(AgentExecutionSnapshot current, ExecutionAdmissionReserveRequest request)
    {
        if (!ExecutionContinuationRules.OwnsPredecessor(current, request.ContinuationRequestId, request.PredecessorExitReceiptId) ||
            !ExecutionContinuationRules.Owns(current, request.ContinuationRequestId, request.AdmissionId)) return false;
        if (current.ExitReceipts.Any(receipt => receipt.AdmissionId == request.AdmissionId)) return false;
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) ||
            current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation) return false;
        if (current.Admission?.ActivationReceipt is null)
        {
            if (current.Admission?.EntryReceipt is not null || current.Admission?.Boundary is not null) return false;
            if (current.AcceptedExitReceipt is not { } predecessor) return true;
            return current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
                predecessor.AgentExecutionId == current.Record.AgentExecutionId &&
                predecessor.Classification != ExecutionExitClassification.UnsettledEffect &&
                predecessor.CheckpointBinding is not null &&
                current.References.WorkflowCheckpointId == predecessor.CheckpointBinding.CheckpointId &&
                request.PredecessorExitReceiptId == predecessor.ExitReceiptId &&
                (predecessor.Classification == ExecutionExitClassification.Returned || current.AcceptedHandoffReference is not null);
        }
        ExecutionBoundaryState? boundary = current.Admission.Boundary;
        return current.Admission.Phase == ExecutionAdmissionPhase.Closed && boundary?.ExitReceipt is { } receipt &&
            current.Admission.AdmissionId != request.AdmissionId &&
            current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
            receipt.AgentExecutionId == current.Record.AgentExecutionId &&
            receipt.AdmissionId == current.Admission.AdmissionId && receipt.AdmissionGeneration == current.Admission.ExecutionVersion &&
            receipt.ActivationId == current.Admission.ActivationReceipt.ActivationId && receipt.RunId == current.Admission.RunId &&
            current.Admission.EntryReceipt is not null && receipt.EntryFingerprint == EntryFingerprint(current.Admission.EntryReceipt) &&
            receipt.EntryVersion == current.Admission.EntryReceipt.ExecutionVersion &&
            boundary.WorkItems.Count(work => work.Kind == ExecutionWorkKind.Runtime) == 1 && boundary.WorkItems.All(work => work.Outcome == ExecutionWorkOutcome.Settled) &&
            boundary.ObservedCheckpoint == receipt.CheckpointBinding && receipt.AuthoritySeal.References.AssociationsComplete && receipt.AuthoritySeal.BlockingReferenceIds.Count == 0 &&
            JsonSerializer.Serialize(current.AcceptedExitReceipt) == JsonSerializer.Serialize(receipt) && current.References.WorkflowCheckpointId == receipt.CheckpointBinding?.CheckpointId &&
            boundary.HandoffIntent is null && receipt.CheckpointBinding is not null &&
            receipt.Classification != ExecutionExitClassification.UnsettledEffect &&
            request.PredecessorExitReceiptId == receipt.ExitReceiptId &&
            (receipt.Classification == ExecutionExitClassification.Returned || boundary.AcceptanceReference is not null);
    }
    public static ExecutionAdmissionWriteResult Begin(AgentExecutionSnapshot current, ExecutionHandoffBeginRequest request)
    {
        if (!Matches(current, request.Fence) || string.IsNullOrWhiteSpace(request.ExitReceiptId)) return Conflict(current);
        if (current.ExitReceipts.Any(receipt => receipt.ExitReceiptId == request.ExitReceiptId)) return Conflict(current);
        ExecutionBoundaryState state = State(current);
        if (state.HandoffIntent is { } intent)
            return intent.ExitReceiptId == request.ExitReceiptId && intent.ExpectedVersion == request.Fence.ExecutionVersion
                ? Idempotent(current) : Conflict(current);
        if (current.Record.Version != request.Fence.ExecutionVersion || current.Admission!.Phase != ExecutionAdmissionPhase.Activated || state.ExitReceipt is not null)
            return Conflict(current);
        return Updated(current, state with { HandoffIntent = new(request.ExitReceiptId, request.Fence.ExecutionVersion, DateTimeOffset.UtcNow) });
    }
    public static ExecutionAdmissionWriteResult Dispatch(AgentExecutionSnapshot current, ExecutionWorkDispatchRequest request)
    {
        if (!Matches(current, request.Fence) || string.IsNullOrWhiteSpace(request.WorkId) || !Enum.IsDefined(request.Kind) ||
            current.Admission!.Phase != ExecutionAdmissionPhase.Activated) return Conflict(current);
        ExecutionBoundaryState state = State(current);
        if (state.HandoffIntent is not null || state.ExitReceipt is not null || state.WorkItems.Any(w => w.WorkId == request.WorkId)) return Conflict(current);
        if (request.Kind == ExecutionWorkKind.Runtime && state.WorkItems.Any(w => w.Kind == ExecutionWorkKind.Runtime)) return Conflict(current);
        if (request.Kind != ExecutionWorkKind.Runtime && !state.WorkItems.Any(w => w.Kind == ExecutionWorkKind.Runtime && w.Outcome == ExecutionWorkOutcome.InFlight)) return Conflict(current);
        return Updated(current, state with { WorkItems = state.WorkItems.Append(new(request.WorkId, request.Kind, ExecutionWorkOutcome.InFlight)).ToArray(), RuntimeReferences = Union(state.RuntimeReferences, current.References) });
    }
    public static ExecutionAdmissionWriteResult Settle(AgentExecutionSnapshot current, ExecutionWorkSettleRequest request)
    {
        if (!Matches(current, request.Fence) || request.Outcome == ExecutionWorkOutcome.InFlight || !Enum.IsDefined(request.Outcome)) return Conflict(current);
        ExecutionBoundaryState state = State(current);
        ExecutionWorkRegistration? work = state.WorkItems.FirstOrDefault(w => w.WorkId == request.WorkId);
        if (work is null || state.ExitReceipt is not null) return Conflict(current);
        if (work.Outcome == request.Outcome) return Idempotent(current);
        if (work.Outcome != ExecutionWorkOutcome.InFlight) return Conflict(current);
        return Updated(current, state with { WorkItems = state.WorkItems.Select(w => w.WorkId == request.WorkId ? w with { Outcome = request.Outcome } : w).ToArray() });
    }
    public static ExecutionAdmissionWriteResult Register(AgentExecutionSnapshot current, ExecutionAuthorityRegistrationRequest request)
    {
        if (!Matches(current, request.Fence)) return Conflict(current);
        AgentExecutionStoreRules.ValidateReferences(request.References);
        ExecutionBoundaryState state = State(current);
        if (state.ExitReceipt is not null || !state.WorkItems.Any(w => w.WorkId == request.WorkId && w.Kind == ExecutionWorkKind.Runtime && w.Outcome == ExecutionWorkOutcome.InFlight)) return Conflict(current);
        if (request.CheckpointBinding is { } binding && (binding.SourceRunId != request.Fence.RunId || binding.ActivationId != request.Fence.ActivationId || binding.PrimaryThreadId != current.Record.PrimaryThreadId ||
            state.CheckpointBindings.Any(previous => previous.CheckpointId == binding.CheckpointId && previous != binding))) return Conflict(current);
        return Updated(current, state with
        {
            RuntimeReferences = Union(state.RuntimeReferences, request.References),
            ObservedCheckpoint = request.CheckpointBinding ?? state.ObservedCheckpoint,
            CheckpointBindings = request.CheckpointBinding is null ? state.CheckpointBindings : state.CheckpointBindings.Append(request.CheckpointBinding).Distinct().ToArray()
        });
    }
    public static ExecutionAdmissionWriteResult Commit(AgentExecutionSnapshot current, ExecutionBoundaryCommitRequest request)
    {
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState)) return Conflict(current);
        if (current.Scope != request.Fence.Scope || current.Record.AgentExecutionId != request.Fence.AgentExecutionId) return Conflict(current);
        RunExitReceipt? historical = current.ExitReceipts.FirstOrDefault(receipt => receipt.ExitReceiptId == request.ExitReceiptId);
        if (historical is not null)
            return SameCommittedReceipt(historical, request) ? Idempotent(current) : Conflict(current);
        if (!Matches(current, request.Fence) || !Enum.IsDefined(request.Classification)) return Conflict(current);
        ExecutionBoundaryState state = State(current);
        if (state.ExitReceipt is { } existing)
            return existing.ExitReceiptId == request.ExitReceiptId && existing.ExpectedExecutionVersion == request.Fence.ExecutionVersion &&
                existing.CandidateIdentity == request.CandidateIdentity &&
                existing.Classification == request.Classification && existing.CheckpointBinding == request.CheckpointBinding &&
                JsonSerializer.Serialize(existing.AuthoritySeal) == JsonSerializer.Serialize(request.AuthoritySeal) && existing.ControlReference == request.ControlReference
                ? Idempotent(current) : Conflict(current);
        if (current.Record.Version != request.Fence.ExecutionVersion || current.Admission!.Phase != ExecutionAdmissionPhase.Activated || state.HandoffIntent?.ExitReceiptId != request.ExitReceiptId) return Conflict(current);
        if (request.JobLeaseNotAfterUtc is { } deadline && deadline <= DateTimeOffset.UtcNow) return Conflict(current);
        bool reconciliation = request.Classification == ExecutionExitClassification.UnsettledEffect;
        AgentExecutionStoreRules.ValidateReferences(request.AuthoritySeal.References);
        AgentExecutionReferences required = Union(current.References, state.RuntimeReferences);
        if (!Contains(request.AuthoritySeal.References, required)) return Conflict(current);
        if (!reconciliation && (state.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 || state.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled) ||
            request.CheckpointBinding is null || request.CheckpointBinding != state.ObservedCheckpoint || request.AuthoritySeal.BlockingReferenceIds.Count != 0 || !request.AuthoritySeal.References.AssociationsComplete)) return Conflict(current);
        if (request.Classification == ExecutionExitClassification.WaitingForApproval && request.ControlReference?.Kind != ExecutionControlReferenceKind.Approval) return Conflict(current);
        if (request.Classification == ExecutionExitClassification.WaitingForHumanInput && request.ControlReference?.Kind != ExecutionControlReferenceKind.ExternalInput) return Conflict(current);
        if (request.Classification is ExecutionExitClassification.Paused or ExecutionExitClassification.CancelStopped && request.ControlReference?.Kind != ExecutionControlReferenceKind.RunControl) return Conflict(current);
        if (request.Classification is ExecutionExitClassification.WaitingForApproval or ExecutionExitClassification.WaitingForHumanInput or ExecutionExitClassification.Paused or ExecutionExitClassification.LocalFailure or ExecutionExitClassification.CancelStopped && request.ControlReference is null) return Conflict(current);
        long version = checked(current.Record.Version + 1);
        RunExitReceipt receipt = new(request.ExitReceiptId, request.Fence.AgentExecutionId, request.Fence.AdmissionId, request.Fence.AdmissionGeneration,
            request.Fence.ActivationId, request.Fence.RunId, request.Fence.EntryFingerprint, current.Record.Version, version,
            request.Classification, request.CheckpointBinding, request.AuthoritySeal, request.ControlReference, DateTimeOffset.UtcNow)
        { CandidateIdentity = request.CandidateIdentity, EntryVersion = request.Fence.EntryVersion };
        ExecutionAdmissionPhase phase = reconciliation ? ExecutionAdmissionPhase.NeedsReconciliation : request.Classification == ExecutionExitClassification.Returned ? ExecutionAdmissionPhase.Closed : ExecutionAdmissionPhase.Yielded;
        AgentExecutionLifecycleState lifecycle = request.Classification switch
        {
            ExecutionExitClassification.Returned => AgentExecutionLifecycleState.Active,
            ExecutionExitClassification.WaitingForApproval => AgentExecutionLifecycleState.WaitingForApproval,
            ExecutionExitClassification.WaitingForHumanInput => AgentExecutionLifecycleState.WaitingForHumanInput,
            ExecutionExitClassification.UnsettledEffect => AgentExecutionLifecycleState.NeedsReconciliation,
            _ => AgentExecutionLifecycleState.Paused
        };
        ExecutionAdmissionWriteResult result = Updated(current, state with { ExitReceipt = receipt, HandoffIntent = null }, phase, lifecycle);
        AgentExecutionSnapshot snapshot = result.Snapshot! with { References = request.AuthoritySeal.References with { WorkflowCheckpointId = request.CheckpointBinding?.CheckpointId ?? current.References.WorkflowCheckpointId }, AcceptedExitReceipt = receipt, AcceptedHandoffReference = null, ExitReceipts = current.ExitReceipts.Append(receipt).ToArray() };
        return result with { Snapshot = snapshot };
    }
    public static ExecutionAdmissionWriteResult Accept(AgentExecutionSnapshot current, ExecutionHandoffAcceptRequest request)
    {
        if (!ManagedExternalInputRules.CanAcceptHandoff(current, request)) return Conflict(current);
        if (!ExecutionContinuationRules.OwnsPredecessor(current, request.ContinuationRequestId, request.ExitReceiptId)) return Conflict(current);
        if (!Matches(current, request.Fence)) return Conflict(current);
        ExecutionBoundaryState state = State(current);
        if (state.ExitReceipt is not { } receipt || receipt.ExitReceiptId != request.ExitReceiptId || !HasConsistentYieldReceipt(current, state, receipt)) return Conflict(current);
        if (current.Admission!.Phase == ExecutionAdmissionPhase.Closed && state.AcceptanceReference == request.AcceptanceReference &&
            current.AcceptedHandoffReference == request.AcceptanceReference && current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
            current.Record.Version == checked(receipt.CommittedExecutionVersion + 1 + ExecutionContinuationRules.BindingOffset(current, receipt.ExitReceiptId))) return Idempotent(current);
        AgentExecutionLifecycleState expectedLifecycle = receipt.Classification switch
        {
            ExecutionExitClassification.WaitingForApproval => AgentExecutionLifecycleState.WaitingForApproval,
            ExecutionExitClassification.WaitingForHumanInput => AgentExecutionLifecycleState.WaitingForHumanInput,
            _ => AgentExecutionLifecycleState.Paused
        };
        if (current.Record.LifecycleState != expectedLifecycle || current.Record.Version != checked(receipt.CommittedExecutionVersion + ExecutionContinuationRules.BindingOffset(current, receipt.ExitReceiptId)) || current.AcceptedHandoffReference is not null) return Conflict(current);
        if (current.Record.Version != request.Fence.ExecutionVersion || current.Admission.Phase != ExecutionAdmissionPhase.Yielded || state.AcceptanceReference is not null || string.IsNullOrWhiteSpace(request.AcceptanceReference.Id)) return Conflict(current);
        ExecutionAdmissionWriteResult result = Updated(current, state with { AcceptanceReference = request.AcceptanceReference }, ExecutionAdmissionPhase.Closed, AgentExecutionLifecycleState.Active);
        return result with { Snapshot = result.Snapshot! with { AcceptedHandoffReference = request.AcceptanceReference } };
    }
    private static bool HasConsistentYieldReceipt(AgentExecutionSnapshot current, ExecutionBoundaryState state, RunExitReceipt receipt)
    {
        ExecutionAdmissionClaim claim = current.Admission!;
        ExecutionActivationEntryReceipt entry = claim.EntryReceipt!;
        if (receipt.Classification is ExecutionExitClassification.Returned or ExecutionExitClassification.UnsettledEffect || !Enum.IsDefined(receipt.Classification) ||
            receipt.CheckpointBinding is null || receipt.ControlReference is null || state.HandoffIntent is not null ||
            state.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 || state.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled) ||
            receipt.AuthoritySeal.BlockingReferenceIds.Count != 0 || !receipt.AuthoritySeal.References.AssociationsComplete ||
            receipt.AgentExecutionId != current.Record.AgentExecutionId || receipt.AdmissionId != claim.AdmissionId || receipt.AdmissionGeneration != claim.ExecutionVersion ||
            receipt.ActivationId != claim.ActivationReceipt!.ActivationId || receipt.RunId != claim.RunId || receipt.EntryFingerprint != EntryFingerprint(entry) || receipt.EntryVersion != entry.ExecutionVersion ||
            receipt.ExpectedExecutionVersion + 1 != receipt.CommittedExecutionVersion || receipt.CheckpointBinding != state.ObservedCheckpoint ||
            receipt.CheckpointBinding.SourceRunId != claim.RunId || receipt.CheckpointBinding.ActivationId != receipt.ActivationId || receipt.CheckpointBinding.PrimaryThreadId != current.Record.PrimaryThreadId)
            return false;
        string serialized = JsonSerializer.Serialize(receipt);
        return JsonSerializer.Serialize(current.AcceptedExitReceipt) == serialized &&
            current.ExitReceipts.Count(r => r.ExitReceiptId == receipt.ExitReceiptId && JsonSerializer.Serialize(r) == serialized) == 1 &&
            JsonSerializer.Serialize(current.References) == JsonSerializer.Serialize(receipt.AuthoritySeal.References with { WorkflowCheckpointId = receipt.CheckpointBinding.CheckpointId });
    }
    public static AgentExecutionReferences Union(AgentExecutionReferences left, AgentExecutionReferences right) => new(
        Merge(left.RunIds, right.RunIds), right.WorkflowCheckpointId ?? left.WorkflowCheckpointId, Merge(left.JobIds, right.JobIds),
        Merge(left.ApprovalIds, right.ApprovalIds), Merge(left.ToolExecutionIds, right.ToolExecutionIds), Merge(left.EvidenceIds, right.EvidenceIds), false);
    public static bool IsActivationIdentityAvailable(AgentExecutionSnapshot snapshot, string activationId) =>
        snapshot.ExitReceipts.All(receipt => receipt.ActivationId != activationId) && snapshot.AcceptedExitReceipt?.ActivationId != activationId;
    private static bool SameCommittedReceipt(RunExitReceipt receipt, ExecutionBoundaryCommitRequest request) =>
        receipt.AgentExecutionId == request.Fence.AgentExecutionId && receipt.AdmissionId == request.Fence.AdmissionId &&
        receipt.AdmissionGeneration == request.Fence.AdmissionGeneration && receipt.ActivationId == request.Fence.ActivationId &&
        receipt.RunId == request.Fence.RunId && receipt.EntryFingerprint == request.Fence.EntryFingerprint && receipt.EntryVersion == request.Fence.EntryVersion &&
        receipt.ExpectedExecutionVersion == request.Fence.ExecutionVersion && receipt.CandidateIdentity == request.CandidateIdentity &&
        receipt.Classification == request.Classification && receipt.CheckpointBinding == request.CheckpointBinding &&
        JsonSerializer.Serialize(receipt.AuthoritySeal) == JsonSerializer.Serialize(request.AuthoritySeal) && receipt.ControlReference == request.ControlReference;
    public static bool Contains(AgentExecutionReferences actual, AgentExecutionReferences required) =>
        required.RunIds.All(actual.RunIds.Contains) && required.JobIds.All(actual.JobIds.Contains) && required.ApprovalIds.All(actual.ApprovalIds.Contains) && required.ToolExecutionIds.All(actual.ToolExecutionIds.Contains) && required.EvidenceIds.All(actual.EvidenceIds.Contains);
    private static string[] Merge(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Concat(b).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static ExecutionBoundaryState State(AgentExecutionSnapshot snapshot) => snapshot.Admission!.Boundary ?? new();
    private static ExecutionAdmissionWriteResult Conflict(AgentExecutionSnapshot current) => new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
    private static ExecutionAdmissionWriteResult Idempotent(AgentExecutionSnapshot current) => new(ExecutionAdmissionWriteOutcome.Idempotent, current.Admission, current);
    private static ExecutionAdmissionWriteResult Updated(AgentExecutionSnapshot current, ExecutionBoundaryState state, ExecutionAdmissionPhase? phase = null, AgentExecutionLifecycleState? lifecycle = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ExecutionAdmissionClaim claim = current.Admission! with { Boundary = state, Phase = phase ?? current.Admission!.Phase, UpdatedAt = now };
        AgentExecutionSnapshot snapshot = current with { Admission = claim, Record = current.Record with { Version = checked(current.Record.Version + 1), UpdatedAt = now, LifecycleState = lifecycle ?? current.Record.LifecycleState } };
        return new(ExecutionAdmissionWriteOutcome.Updated, claim, snapshot);
    }
}
