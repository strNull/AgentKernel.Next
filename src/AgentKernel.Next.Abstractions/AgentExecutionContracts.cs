namespace AgentKernel.Next.Abstractions;

/// <summary>A long-lived Kernel execution identity, distinct from a single ToolExecutionId.</summary>
public sealed record AgentExecutionRecord(
    string AgentExecutionId,
    long Version,
    string GoalAnchorRef,
    string PrimaryThreadId,
    AgentExecutionCorrelation? ExternalCorrelation,
    AgentExecutionLifecycleState LifecycleState,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AgentExecutionScope(string SessionId, string AgentId);

/// <summary>Lookup correlation only; it does not grant access to an execution.</summary>
public sealed record AgentExecutionCorrelation(string Authority, string ScopeKey, string ExternalKey);

public enum AgentExecutionLifecycleState
{
    Created,
    Active,
    WaitingForApproval,
    WaitingForHumanInput,
    Paused,
    NeedsReconciliation,
    Completed,
    Failed,
    Cancelled,
    /// <summary>Future execution is permanently abandoned; unresolved effects are not reconciled.</summary>
    Abandoned
}

/// <summary>Typed links to existing authorities, not copies of their state.</summary>
public sealed record AgentExecutionReferences(
    IReadOnlyList<string> RunIds,
    string? WorkflowCheckpointId,
    IReadOnlyList<string> JobIds,
    IReadOnlyList<string> ApprovalIds,
    IReadOnlyList<string> ToolExecutionIds,
    IReadOnlyList<string> EvidenceIds,
    bool AssociationsComplete)
{
    public static AgentExecutionReferences Empty { get; } = new(
        Array.Empty<string>(), null, Array.Empty<string>(), Array.Empty<string>(),
        Array.Empty<string>(), Array.Empty<string>(), false);
}

public sealed record AgentExecutionSnapshot(
    AgentExecutionRecord Record,
    AgentExecutionScope Scope,
    AgentExecutionReferences References)
{
    /// <summary>
    /// The durable owner of the next activation. This does not authorize model, Job,
    /// Approval, or Tool work by itself.
    /// </summary>
    public ExecutionAdmissionClaim? Admission { get; init; }
    public RunExitReceipt? AcceptedExitReceipt { get; init; }
    public ExecutionControlReference? AcceptedHandoffReference { get; init; }
    /// <summary>Immutable boundary identities retained within this Execution aggregate; not a replay log.</summary>
    public IReadOnlyList<RunExitReceipt> ExitReceipts { get; init; } = Array.Empty<RunExitReceipt>();
    public IReadOnlyList<ExecutionContinuationRecord> Continuations { get; init; } = Array.Empty<ExecutionContinuationRecord>();
    public IReadOnlyList<ExecutionContinuationPayload> ContinuationPayloads { get; init; } = Array.Empty<ExecutionContinuationPayload>();
    public ExecutionStartRecord? Start { get; init; }
    public ExecutionContinuationPayload? StartPayload { get; init; }
    public AgentExecutionAbandonRecord? Abandon { get; init; }
    /// <summary>Explicit Host verdict accepted only after the original authority domain is closed.</summary>
    public AgentExecutionTerminalizationRecord? Terminalization { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionIterationBudgetState? IterationBudget { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedExternalInputState? ManagedExternalInputs { get; init; }
}

public sealed record AgentExecutionCreateRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    string GoalAnchorRef,
    string PrimaryThreadId,
    AgentExecutionCorrelation? ExternalCorrelation = null);

public sealed record AgentExecutionUpdateRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedVersion,
    AgentExecutionLifecycleState LifecycleState,
    AgentExecutionReferences References);

public enum AgentExecutionWriteOutcome { Created, Updated, Idempotent, Conflict, NotFound }

public sealed record AgentExecutionWriteResult(
    AgentExecutionWriteOutcome Outcome,
    AgentExecutionSnapshot? Snapshot = null);

/// <summary>
/// Execution-scoped activation ownership, distinct from Job and Approval claims.
/// <see cref="ExecutionVersion"/> is the immutable winning reservation generation;
/// the current CAS version remains <see cref="AgentExecutionRecord.Version"/>.
/// </summary>
public sealed record ExecutionAdmissionClaim(
    string AdmissionId,
    string AgentExecutionId,
    long ExecutionVersion,
    string RunId,
    AgentExecutionScope Scope,
    ExecutionAdmissionPhase Phase,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public ExecutionAdmissionReadyReceipt? ReadyReceipt { get; init; }

    public ExecutionActivationReceipt? ActivationReceipt { get; init; }

    public ExecutionActivationEntryReceipt? EntryReceipt { get; init; }
    public ExecutionBoundaryState? Boundary { get; init; }
}

public enum ExecutionAdmissionPhase
{
    Reserved,
    Ready,
    Activated,
    Yielded,
    Closed,
    NeedsReconciliation
}

public enum ExecutionActivationKind
{
    Run,
    ApprovalResume,
    ExternalInputResume
}

public enum ExecutionActivationDeliveryKind
{
    Direct,
    Job
}

public sealed record ExecutionAdmissionReadyReceipt(
    string AgentExecutionId,
    string AdmissionId,
    long AdmissionGeneration,
    long ExecutionVersion,
    string RunId,
    string PrimaryThreadId,
    ExecutionActivationKind Kind,
    string? ApprovalId,
    DateTimeOffset ReadyAtUtc);

/// <summary>
/// Durable proof that one Run won permission to advance an Execution. It is not
/// a Job lease, Approval claim, Tool executor claim, or proof of an external effect.
/// </summary>
public sealed record ExecutionActivationReceipt(
    string AgentExecutionId,
    string AdmissionId,
    long AdmissionGeneration,
    long ExecutionVersion,
    string RunId,
    string ActivationId,
    string PayloadIdentity,
    string PrimaryThreadId,
    ExecutionActivationKind Kind,
    string? ApprovalId,
    DateTimeOffset ActivatedAtUtc);

/// <summary>
/// Durable one-time binding of an Activated Run to its delivery path. Direct delivery
/// is consumed once; Job delivery is retried only through the stable Job identity.
/// </summary>
public sealed record ExecutionActivationEntryReceipt(
    string AgentExecutionId,
    string AdmissionId,
    long AdmissionGeneration,
    long ExecutionVersion,
    string RunId,
    string ActivationId,
    string PayloadIdentity,
    ExecutionActivationDeliveryKind DeliveryKind,
    string DeliveryId,
    DateTimeOffset EnteredAtUtc);

public sealed record ExecutionAdmissionReserveRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedExecutionVersion,
    string AdmissionId,
    string RunId)
{
    public string? PredecessorExitReceiptId { get; init; }
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
}

public enum ExecutionAdmissionWriteOutcome
{
    Reserved,
    Updated,
    Idempotent,
    Conflict,
    NotFound
}

public sealed record ExecutionAdmissionWriteResult(
    ExecutionAdmissionWriteOutcome Outcome,
    ExecutionAdmissionClaim? Claim = null,
    AgentExecutionSnapshot? Snapshot = null);

public sealed record ExecutionAdmissionPhaseUpdateRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedExecutionVersion,
    string AdmissionId,
    ExecutionAdmissionPhase ExpectedPhase,
    ExecutionAdmissionPhase Phase)
{
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
}

public sealed record ExecutionAdmissionReadyRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedExecutionVersion,
    string AdmissionId,
    long AdmissionGeneration,
    string RunId,
    string ExpectedPrimaryThreadId,
    ExecutionActivationKind Kind = ExecutionActivationKind.Run,
    string? ApprovalId = null)
{
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
}

public sealed record ExecutionAdmissionActivationRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedExecutionVersion,
    string AdmissionId,
    long AdmissionGeneration,
    string RunId,
    ExecutionAdmissionPhase ExpectedPhase,
    string ActivationId,
    string PayloadIdentity,
    string ExpectedPrimaryThreadId,
    ExecutionActivationKind Kind = ExecutionActivationKind.Run,
    string? ApprovalId = null)
{
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
}

public sealed record ExecutionActivationEntryRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    long ExpectedExecutionVersion,
    string AdmissionId,
    long AdmissionGeneration,
    string RunId,
    string ActivationId,
    string PayloadIdentity,
    ExecutionActivationDeliveryKind DeliveryKind,
    string DeliveryId)
{
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
}

/// <summary>Typed opt-in fence carried by requests that participate in AgentExecution.</summary>
public sealed record AgentExecutionActivationFence(
    string AgentExecutionId,
    string AdmissionId,
    long AdmissionGeneration,
    long ExecutionVersion,
    string RunId,
    string ActivationId,
    string PayloadIdentity,
    string PrimaryThreadId,
    ExecutionActivationKind Kind,
    string? ApprovalId = null)
{
    public string? ContinuationRequestId { get; init; }
    public string? StartRequestId { get; init; }
    public static AgentExecutionActivationFence FromReceipt(ExecutionActivationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return new(
            receipt.AgentExecutionId,
            receipt.AdmissionId,
            receipt.AdmissionGeneration,
            receipt.ExecutionVersion,
            receipt.RunId,
            receipt.ActivationId,
            receipt.PayloadIdentity,
            receipt.PrimaryThreadId,
            receipt.Kind,
            receipt.ApprovalId);
    }
}

public enum ExecutionAdmissionDisposition
{
    Ready,
    Activated,
    ResumeSameAdmissionPossible,
    NeedApproval,
    NeedReconciliation,
    Conflict,
    Unknown
}

public sealed record ExecutionAdmissionIssue(
    ExecutionAdmissionDisposition Disposition,
    string Code);

public sealed record ExecutionAdmissionTransitionResult(
    ExecutionAdmissionDisposition Disposition,
    IReadOnlyList<ExecutionAdmissionIssue> Issues,
    ExecutionAdmissionClaim? Claim = null,
    AgentExecutionSnapshot? Snapshot = null);

public sealed record ExecutionAdmissionRecoveryRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    string AdmissionId,
    long AdmissionGeneration,
    string RunId,
    string? PayloadIdentity = null);

/// <summary>A read-only observation, never a claim or dispatch authorization.</summary>
public sealed record AgentExecutionResumePreflightRequest(
    string AgentExecutionId,
    long ExpectedVersion,
    AgentExecutionScope Scope);

public enum AgentExecutionResumeDisposition
{
    Allowed,
    NeedApproval,
    NeedHumanInput,
    NeedReconciliation,
    Conflict,
    Unknown
}

public sealed record AgentExecutionResumeIssue(
    AgentExecutionResumeDisposition Disposition,
    string Code);

public sealed record AgentExecutionResumePreflightResult(
    AgentExecutionResumeDisposition Disposition,
    IReadOnlyList<AgentExecutionResumeIssue> Issues,
    long? ObservedVersion,
    DateTimeOffset CheckedAtUtc);

/// <summary>
/// Independent logical store. The scope is mandatory on every read/write; an absent or
/// out-of-scope execution is indistinguishable to callers.
/// </summary>
public interface IAgentExecutionStore
{
    Task<AgentExecutionWriteResult> CreateAsync(
        AgentExecutionCreateRequest request, CancellationToken cancellationToken = default);

    Task<AgentExecutionSnapshot?> GetAsync(
        AgentExecutionScope scope, string agentExecutionId, CancellationToken cancellationToken = default);

    Task<AgentExecutionWriteResult> UpdateCasAsync(
        AgentExecutionUpdateRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(
        AgentExecutionScope scope, AgentExecutionCorrelation correlation,
        int take = 100, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional admission capability over the same logical and physical Execution store.
/// The separate interface preserves compatibility for identity-only store implementations;
/// it does not establish a separate authority or persistence boundary.
/// </summary>
public interface IAgentExecutionAdmissionStore : IAgentExecutionStore
{
    Task<ExecutionAdmissionWriteResult> TryReserveAdmissionAsync(
        ExecutionAdmissionReserveRequest request, CancellationToken cancellationToken = default);

    Task<ExecutionAdmissionClaim?> GetAdmissionAsync(
        AgentExecutionScope scope, string agentExecutionId,
        CancellationToken cancellationToken = default);

    Task<ExecutionAdmissionWriteResult> UpdateAdmissionPhaseAsync(
        ExecutionAdmissionPhaseUpdateRequest request,
        CancellationToken cancellationToken = default);

    Task<ExecutionAdmissionWriteResult> TryMarkAdmissionReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ExecutionAdmissionWriteResult(
            ExecutionAdmissionWriteOutcome.Conflict));

    Task<ExecutionAdmissionWriteResult> TryActivateAdmissionAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ExecutionAdmissionWriteResult(
            ExecutionAdmissionWriteOutcome.Conflict));

    Task<ExecutionAdmissionWriteResult> TryEnterActivatedAdmissionAsync(
        ExecutionActivationEntryRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ExecutionAdmissionWriteResult(
            ExecutionAdmissionWriteOutcome.Conflict));
}

public static class AgentExecutionStoreRules
{
    public static void ValidateScope(AgentExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (string.IsNullOrWhiteSpace(scope.SessionId) || string.IsNullOrWhiteSpace(scope.AgentId))
            throw new ArgumentException("Execution scope requires a session and agent.", nameof(scope));
    }

    public static void ValidateCreate(AgentExecutionCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            string.IsNullOrWhiteSpace(request.GoalAnchorRef) ||
            string.IsNullOrWhiteSpace(request.PrimaryThreadId))
            throw new ArgumentException("Execution identity and anchors are required.", nameof(request));
        ValidateCorrelation(request.ExternalCorrelation);
    }

    public static void ValidateUpdate(AgentExecutionUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) || request.ExpectedVersion < 1)
            throw new ArgumentException("Execution identity and expected version are required.", nameof(request));
        ValidateReferences(request.References);
    }

    public static void ValidateAdmissionReserve(ExecutionAdmissionReserveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 ||
            string.IsNullOrWhiteSpace(request.AdmissionId) ||
            string.IsNullOrWhiteSpace(request.RunId))
            throw new ArgumentException(
                "Execution identity, expected version, admission ID and Run ID are required.",
                nameof(request));
    }

    public static void ValidateAdmissionPhaseUpdate(ExecutionAdmissionPhaseUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 ||
            string.IsNullOrWhiteSpace(request.AdmissionId))
            throw new ArgumentException(
                "Execution identity, expected version and admission ID are required.",
                nameof(request));
        if (!IsAdmissionTransitionAllowed(request.ExpectedPhase, request.Phase))
            throw new ArgumentException("The admission phase transition is not allowed.", nameof(request));
    }

    public static void ValidateAdmissionReady(ExecutionAdmissionReadyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 || request.AdmissionGeneration < 1 ||
            string.IsNullOrWhiteSpace(request.AdmissionId) ||
            string.IsNullOrWhiteSpace(request.RunId) ||
            string.IsNullOrWhiteSpace(request.ExpectedPrimaryThreadId) ||
            !Enum.IsDefined(request.Kind) ||
            (request.Kind == ExecutionActivationKind.ApprovalResume &&
             string.IsNullOrWhiteSpace(request.ApprovalId)) ||
            (request.Kind != ExecutionActivationKind.ApprovalResume && request.ApprovalId is not null))
            throw new ArgumentException("A complete, internally consistent Ready request is required.", nameof(request));
    }

    public static void ValidateAdmissionActivation(ExecutionAdmissionActivationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 || request.AdmissionGeneration < 1 ||
            string.IsNullOrWhiteSpace(request.AdmissionId) ||
            string.IsNullOrWhiteSpace(request.RunId) ||
            request.ExpectedPhase != ExecutionAdmissionPhase.Ready ||
            string.IsNullOrWhiteSpace(request.ActivationId) ||
            string.IsNullOrWhiteSpace(request.PayloadIdentity) ||
            string.IsNullOrWhiteSpace(request.ExpectedPrimaryThreadId) ||
            !Enum.IsDefined(request.Kind) ||
            (request.Kind == ExecutionActivationKind.ApprovalResume &&
             string.IsNullOrWhiteSpace(request.ApprovalId)) ||
            (request.Kind != ExecutionActivationKind.ApprovalResume && request.ApprovalId is not null))
            throw new ArgumentException("A complete, internally consistent activation request is required.", nameof(request));
    }

    public static void ValidateActivationEntry(ExecutionActivationEntryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 ||
            request.AdmissionGeneration < 1 ||
            string.IsNullOrWhiteSpace(request.AdmissionId) ||
            string.IsNullOrWhiteSpace(request.RunId) ||
            string.IsNullOrWhiteSpace(request.ActivationId) ||
            string.IsNullOrWhiteSpace(request.PayloadIdentity) ||
            !Enum.IsDefined(request.DeliveryKind) ||
            string.IsNullOrWhiteSpace(request.DeliveryId))
            throw new ArgumentException(
                "A complete activation entry identity is required.",
                nameof(request));
    }

    public static bool IsSameAdmission(
        ExecutionAdmissionClaim claim,
        ExecutionAdmissionReserveRequest request) =>
        claim.AgentExecutionId == request.AgentExecutionId &&
        claim.AdmissionId == request.AdmissionId &&
        claim.RunId == request.RunId &&
        claim.Scope == request.Scope;

    public static bool IsAdmissionTransitionAllowed(
        ExecutionAdmissionPhase from,
        ExecutionAdmissionPhase to) =>
        from == to || (from, to) switch
        {
            (ExecutionAdmissionPhase.Reserved, ExecutionAdmissionPhase.Closed) => true,
            (ExecutionAdmissionPhase.Reserved, ExecutionAdmissionPhase.NeedsReconciliation) => true,
            (ExecutionAdmissionPhase.Ready, ExecutionAdmissionPhase.Closed) => true,
            (ExecutionAdmissionPhase.Ready, ExecutionAdmissionPhase.NeedsReconciliation) => true,
            _ => false
        };

    public static bool IsTerminal(AgentExecutionLifecycleState state) =>
        state is AgentExecutionLifecycleState.Completed or
            AgentExecutionLifecycleState.Failed or AgentExecutionLifecycleState.Cancelled or
            AgentExecutionLifecycleState.Abandoned;

    public static bool SameCreate(AgentExecutionSnapshot existing, AgentExecutionCreateRequest request) =>
        existing.Scope == request.Scope &&
        existing.Record.AgentExecutionId == request.AgentExecutionId &&
        existing.Record.GoalAnchorRef == request.GoalAnchorRef &&
        existing.Record.PrimaryThreadId == request.PrimaryThreadId &&
        existing.Record.ExternalCorrelation == request.ExternalCorrelation;

    public static void ValidateCorrelation(AgentExecutionCorrelation? correlation)
    {
        if (correlation is not null &&
            (string.IsNullOrWhiteSpace(correlation.Authority) ||
             string.IsNullOrWhiteSpace(correlation.ScopeKey) ||
             string.IsNullOrWhiteSpace(correlation.ExternalKey)))
            throw new ArgumentException("Correlation requires authority, scope key and external key.", nameof(correlation));
    }

    public static void ValidateReferences(AgentExecutionReferences references)
    {
        ArgumentNullException.ThrowIfNull(references);
        foreach (IReadOnlyList<string> ids in new[]
                 { references.RunIds, references.JobIds, references.ApprovalIds,
                   references.ToolExecutionIds, references.EvidenceIds })
        {
            if (ids is null || ids.Any(string.IsNullOrWhiteSpace) ||
                ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
                throw new ArgumentException("Execution references must contain distinct nonempty IDs.", nameof(references));
        }
        if (references.WorkflowCheckpointId is not null &&
            string.IsNullOrWhiteSpace(references.WorkflowCheckpointId))
            throw new ArgumentException("Checkpoint ID cannot be blank.", nameof(references));
    }

    /// <summary>Shared fail-closed rules for all three physical stores.</summary>
    public static void ValidateUpdateAgainst(
        AgentExecutionSnapshot current, AgentExecutionUpdateRequest request)
    {
        ValidateUpdate(request);
        if (current.Start is not null)
            throw new ArgumentException("Managed Start executions require activation and boundary-aware updates.", nameof(request));
        if (current.Admission?.ActivationReceipt is not null || current.AcceptedExitReceipt is not null)
            throw new ArgumentException("Activated executions require boundary-aware updates.", nameof(request));
        if (current.Admission is not null &&
            current.Admission.Phase != ExecutionAdmissionPhase.Closed)
            throw new ArgumentException(
                "An active admission can only advance through admission-aware operations.",
                nameof(request));
        if (IsTerminal(current.Record.LifecycleState) &&
            request.LifecycleState != current.Record.LifecycleState)
            throw new ArgumentException("A terminal execution cannot be reopened.", nameof(request));
        // Terminalization needs a separate Host verdict and authority recheck. This
        // identity/preflight slice has neither, so CAS cannot manufacture completion,
        // failure or cancellation or release the active-thread uniqueness guard.
        if (!IsTerminal(current.Record.LifecycleState) && IsTerminal(request.LifecycleState))
            throw new ArgumentException("Terminalization is not supported by this slice.", nameof(request));
        AgentExecutionReferences before = current.References;
        AgentExecutionReferences after = request.References;
        if (!ContainsAll(after.RunIds, before.RunIds) ||
            !ContainsAll(after.JobIds, before.JobIds) ||
            !ContainsAll(after.ApprovalIds, before.ApprovalIds) ||
            !ContainsAll(after.ToolExecutionIds, before.ToolExecutionIds) ||
            !ContainsAll(after.EvidenceIds, before.EvidenceIds) ||
            (before.WorkflowCheckpointId is not null &&
             before.WorkflowCheckpointId != after.WorkflowCheckpointId) ||
            (before.AssociationsComplete && !after.AssociationsComplete))
            throw new ArgumentException("Authoritative execution references cannot be removed or unsealed.", nameof(request));
        if (after.AssociationsComplete && after.RunIds.Count > 0 &&
            after.WorkflowCheckpointId is null)
            throw new ArgumentException("A sealed activated execution needs a checkpoint anchor.", nameof(request));
        if (before.AssociationsComplete &&
            (!SameIds(before.RunIds, after.RunIds) ||
             !SameIds(before.JobIds, after.JobIds) ||
             !SameIds(before.ApprovalIds, after.ApprovalIds) ||
             !SameIds(before.ToolExecutionIds, after.ToolExecutionIds) ||
             !SameIds(before.EvidenceIds, after.EvidenceIds)))
            throw new ArgumentException("A sealed authority set cannot be extended in this slice.", nameof(request));
        if ((after.JobIds.Count > 0 || after.ToolExecutionIds.Count > 0) &&
            after.RunIds.Count == 0)
            throw new ArgumentException("Job and Tool references need an explicit Run identity.", nameof(request));
    }

    private static bool ContainsAll(IReadOnlyList<string> newer, IReadOnlyList<string> older) =>
        older.All(id => newer.Contains(id, StringComparer.Ordinal));

    private static bool SameIds(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Count == right.Count && ContainsAll(left, right);
}
