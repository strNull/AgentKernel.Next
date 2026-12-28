using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Explicit initial Host authorization. No default, refill, or refund is implied.</summary>
public sealed record ExecutionIterationBudgetPolicy(int MaxTotalIterationSlots,
    string AuthorizationSourceRef, string AuthorizationRevision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackPolicy? VerificationFeedbackPolicy { get; init; }

    /// <summary>Reserves one slot from the original total for the lifetime of this execution.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionEvaluationAdvicePolicy? EvaluationAdvicePolicy { get; init; }
}

public sealed record ExecutionBudgetRuntimeBinding(string ProviderName, string ModelName,
    string CapabilityIdentity, string ModelConfigurationRevision, string RuntimeIdentity);

public enum ExecutionBudgetWriterReadinessKind { Unverified, HomogeneousWriterSet, IsolatedNewStore }

/// <summary>Host deployment attestation; this cannot fence an older binary that ignores the format.</summary>
public sealed record ExecutionBudgetStorageReadiness(string StorageIdentity, string DeploymentEpoch,
    string EvidenceRef, ExecutionBudgetWriterReadinessKind Kind);

public sealed record ExecutionBudgetEnvironmentBinding(string AgentProfileIdentity,
    ExecutionBudgetRuntimeBinding Runtime, string GoalSourceId, string GoalRevision,
    string BasePermissionPolicyRevision, string EnvironmentRevision);

/// <summary>A genuine Start/explicit Normal source. Approval and automatic segments never mint one.</summary>
public sealed record ExecutionBudgetRealControlBinding(string SourceRequestId, string SourceRunId,
    string ControlSourceId, string ControlRevision, string ControlChainIdentity);

public sealed record ExecutionBudgetBinding(string PolicyFingerprint,
    ExecutionBudgetEnvironmentBinding Environment, ExecutionBudgetRealControlBinding RealControl,
    ExecutionBudgetStorageReadiness StorageReadiness)
{
    public IReadOnlyList<string> PredecessorObservationFingerprints { get; init; } = Array.Empty<string>();
}

public enum ExecutionBudgetActivationOrigin { InitialStart, ExplicitNormalResume, ApprovalContinuation, BudgetSegment, VerificationFeedback, ExternalInputContinuation }

/// <summary>Allocation only; it grants no Job lease, Approval claim, or Tool permission.</summary>
public sealed record ExecutionRunBudgetReservation(string ReservationId, string RunId,
    string AdmissionId, string ActivationId, int AllocatedIterationSlots,
    ExecutionBudgetActivationOrigin SourceKind, string SourceRequestId,
    string? PredecessorExitReceiptId, ExecutionBudgetRealControlBinding RealControl,
    long BoundExecutionVersion)
{
    public IReadOnlyList<string> PredecessorObservationFingerprints { get; init; } = Array.Empty<string>();
}

[JsonConverter(typeof(ExecutionIterationBudgetStateConverter))]
public sealed record ExecutionIterationBudgetState(ExecutionIterationBudgetPolicy Policy,
    string PolicyFingerprint, int RunIterationLimit, ExecutionBudgetEnvironmentBinding Environment,
    ExecutionBudgetStorageReadiness StorageReadiness, IReadOnlyList<ExecutionRunBudgetReservation> Reservations)
{
    public string Schema { get; init; } = ExecutionIterationBudgetRules.StateSchema;

    internal ExecutionEvaluationAdviceRecord? EvaluationAdviceSlot { get; init; }
}

public sealed record ExecutionBudgetStoreDescriptor(string StorageIdentity, string Protocol);
public sealed record ExecutionBudgetExecutionQuery(AgentExecutionScope Scope, string? AfterExecutionId = null, int Take = 100);
public sealed record ExecutionBudgetExecutionPage(IReadOnlyList<string> ExecutionIds, string? NextCursor = null);

/// <summary>Same aggregate/atomic Bind CAS, with scoped discovery. No separate budget ledger.</summary>
public interface IAgentExecutionIterationBudgetStore : IAgentExecutionStartStore, IAgentExecutionContinuationStore
{
    ExecutionBudgetStoreDescriptor BudgetStoreDescriptor { get; }
    Task<ExecutionBudgetExecutionPage> ListOptedInExecutionsAsync(ExecutionBudgetExecutionQuery query,
        CancellationToken cancellationToken = default);
}

public enum ExecutionContinuationAuthorizationDisposition { Allowed, NeedHumanInput, Revoked, Unavailable, Conflict }

/// <summary>Reads an exact operation or typed verification boundary and real sources, never a latest UI message.</summary>
public sealed record ExecutionContinuationAuthorizationRequest(AgentExecutionScope Scope,
    string AgentExecutionId, string StartRequestId, ExecutionIterationBudgetPolicy Policy,
    string PolicyFingerprint, ExecutionBudgetActivationOrigin Origin, string RequestId,
    string RequestFingerprint, GoalContinuityContextRequest GoalContext)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationAuthorizationBinding? VerificationFeedbackBinding { get; init; }

    /// <summary>
    /// Exact read-purpose verification boundary, present only while inspecting a settled activation.
    /// RequestId identifies this inspection; GoalContext retains the original durable activation's
    /// identity, kind, optional message and proofs. The Host must independently validate this
    /// request against the current execution/accepted exit before allowing that distinction.
    /// Null preserves the ordinary activation/request binding. This grants no execution permission.
    /// </summary>
    /// <remarks>
    /// Inspection uses Origin=VerificationFeedback and RequestId/RequestFingerprint equal to
    /// VerificationRequestId. It does not authorize a new activation; any later continuation
    /// or prepared terminalization must pass its own existing authority gates.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationRequest? VerificationInspection { get; init; }
}

/// <summary>
/// Read-only fresh Host facts. Allowed attests the exact source is enabled, not paused, and has no pending termination,
/// with every immutable revision resolved. BasePermissionPolicyRevision excludes transient Run-scoped Approval grants.
/// Unavailable facts never imply Allowed, and an old GoalContinuity Continue value is not this authorization.
/// </summary>
public sealed record ExecutionContinuationAuthorizationSnapshot(AgentExecutionScope Scope,
    string AgentExecutionId, string StartRequestId, string AuthorizationSourceRef,
    string AuthorizationRevision, string PolicyFingerprint, ExecutionContinuationAuthorizationDisposition Disposition,
    string GoalSourceId, string GoalRevision, string ControlSourceId, string ControlRevision,
    string BasePermissionPolicyRevision, string EnvironmentRevision, string ModelConfigurationRevision,
    string RuntimeIdentity)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationAuthorizationBinding? VerificationFeedbackBinding { get; init; }
}

public interface IExecutionContinuationAuthorizationProvider
{
    Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(
        ExecutionContinuationAuthorizationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Projection of an automatic Run's durable origin, including through later Approval continuations.
/// Source admission/activation identify allocation; current admission/activation identify this delivery.
/// A caller-supplied instance alone is not authority.
/// </summary>
public sealed record BudgetSegmentActivationProof(AgentExecutionScope Scope, string AgentExecutionId,
    string StartRequestId, string PolicyFingerprint, string AuthorizationSourceRef, string AuthorizationRevision,
    string SegmentRequestId, string ReservationId, int SegmentOrdinal, string RunId,
    string SourceAdmissionId, string SourceActivationId, string CurrentAdmissionId, string CurrentActivationId,
    string PredecessorExitReceiptId, ExecutionBudgetRealControlBinding RealControl)
{
    /// <summary>Present only after the exact current activation exists; never the source segment's old fence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionActivationFence? CurrentFence { get; init; }
}

public sealed record ExecutionBudgetAdvanceRequest(AgentExecutionScope Scope, string AgentExecutionId,
    long ExpectedExecutionVersion, string PredecessorExitReceiptId);
public enum ExecutionBudgetAdvanceDisposition
{
    JobSubmitted, NotOptedIn, IneligibleBoundary, BudgetLimitReached, NoProgress, NeedApproval,
    NeedHumanInput, NeedReconciliation, AuthorizationDenied, Conflict, Unknown
}
public sealed record ExecutionBudgetAdvanceResult(ExecutionBudgetAdvanceDisposition Disposition,
    BudgetSegmentActivationProof? Segment = null, AgentRunJobDescriptor? Job = null,
    IReadOnlyList<string>? Issues = null);

public sealed record ExecutionBudgetDriverStartRequest(AgentExecutionScope Scope,
    ExecutionBudgetRuntimeBinding CurrentRuntimeBinding, ExecutionBudgetStorageReadiness StorageWriterReadiness);
public enum ExecutionBudgetDriverStartDisposition { Started, AlreadyStarted, Conflict, Unavailable }
public interface IExecutionBudgetDriverHandle : IAsyncDisposable
{
    AgentExecutionScope Scope { get; }
    ExecutionBudgetRuntimeBinding RuntimeBinding { get; }
}
public sealed record ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition Disposition,
    IExecutionBudgetDriverHandle? Handle = null, IReadOnlyList<string>? Issues = null);

public enum AgentExecutionDriveObservationState { NoDelivery, Bound, Submitted, Unknown }

/// <summary>Read projection only. Submitted is not worker, Tool, Run, or goal completion.</summary>
public sealed record AgentExecutionDriveSnapshot(AgentExecutionScope Scope, string AgentExecutionId,
    long ExecutionVersion, AgentExecutionDriveObservationState ObservationState)
{
    public ExecutionIterationBudgetState? IterationBudget { get; init; }
    public ExecutionBudgetActivationOrigin? Origin { get; init; }
    public string? SourceRequestId { get; init; }
    public ExecutionRunBudgetReservation? PendingReservation { get; init; }
    public string? CurrentAdmissionId { get; init; }
    public string? CurrentActivationId { get; init; }
    public string? RunId { get; init; }
    public ExecutionActivationEntryReceipt? EntryReceipt { get; init; }
    public RunExitReceipt? PreviousSettledBoundary { get; init; }
    public AgentRunJobDescriptor? CurrentJob { get; init; }
    public AgentRunResult? CurrentRunResult { get; init; }
    public BudgetSegmentActivationProof? BudgetSegment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VerificationFeedbackActivationProof? VerificationFeedback { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}
