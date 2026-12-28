namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Identifies the Kernel-owned logical source of a Tool execution. Provider CallId remains correlation only.
/// </summary>
public enum ToolExecutionSourceKind
{
    Direct = 0,
    ApprovedContinuation = 1
}

/// <summary>
/// Current durable lifecycle of one logical Tool execution. This is an aggregate, not a transition ledger.
/// </summary>
public enum ToolExecutionLifecycleState
{
    Prepared = 0,
    Started = 1,
    Terminal = 2
}

/// <summary>
/// What the Kernel can prove about effects. This is deliberately independent of ToolResult.Success.
/// </summary>
public enum ToolEffectKnowledge
{
    KnownNotExecuted = 0,
    Unknown = 1,
    OutcomeObserved = 2,
    /// <summary>A trusted executor returned before any effectful phase; dispatch did occur.</summary>
    KnownEffectNotStarted = 3
}

public enum ToolExecutionPrepareOutcome
{
    Created = 0,
    Idempotent = 1,
    Conflict = 2
}

public enum ToolExecutionStartOutcome
{
    Started = 0,
    Idempotent = 1,
    AlreadyStarted = 2,
    AlreadyTerminal = 3,
    NotFound = 4
}

public enum ToolExecutionCompleteOutcome
{
    Completed = 0,
    Idempotent = 1,
    NotFound = 2,
    NotStarted = 3,
    StaleStartClaim = 4,
    Conflict = 5
}

/// <summary>
/// Immutable identity and payload admitted before a Tool can be started.
/// </summary>
public sealed record ToolExecutionPreparation(
    string ExecutionId,
    ToolExecutionSourceKind SourceKind,
    string SessionId,
    string ThreadId,
    string AgentId,
    string RunId,
    int Iteration,
    int ToolOrdinal,
    string ToolId,
    string CallId,
    string ArgumentsJson,
    DateTimeOffset PreparedAtUtc,
    ApprovalContinuationClaimIdentity? ApprovalClaim = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ToolExecutionState(
    ToolExecutionPreparation Preparation,
    ToolExecutionLifecycleState Lifecycle,
    ToolEffectKnowledge EffectKnowledge,
    string? StartClaimId = null,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    ToolResult? Result = null)
{
    public string ExecutionId => Preparation.ExecutionId;

    /// <summary>Accepted provenance for KnownEffectNotStarted, not permission to retry.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolEffectNotStartedEvidence? EffectEvidence { get; init; }
}

public sealed record ToolExecutionPrepareResult(
    ToolExecutionPrepareOutcome Outcome,
    ToolExecutionState? State = null);

public sealed record ToolExecutionStartRequest(
    string ExecutionId,
    string StartClaimId,
    DateTimeOffset StartedAtUtc);

public sealed record ToolExecutionStartResult(
    ToolExecutionStartOutcome Outcome,
    ToolExecutionState? State = null);

/// <summary>
/// Completes either a Started execution with its exact start claim, or a Prepared execution as KnownNotExecuted.
/// </summary>
public sealed record ToolExecutionCompletion(
    string ExecutionId,
    string? StartClaimId,
    DateTimeOffset CompletedAtUtc,
    ToolEffectKnowledge EffectKnowledge,
    ToolResult Result)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolEffectNotStartedEvidence? EffectEvidence { get; init; }
}

public sealed record ToolExecutionCompleteResult(
    ToolExecutionCompleteOutcome Outcome,
    ToolExecutionState? State = null);

public sealed record ToolExecutionStateQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? RunId = null,
    string? ToolId = null,
    string? CallId = null,
    string? ApprovalId = null,
    string? ApprovalClaimId = null,
    ToolExecutionLifecycleState? Lifecycle = null,
    ToolEffectKnowledge? EffectKnowledge = null,
    int Take = 100);

/// <summary>
/// Authoritative current-state store for Kernel-managed Tool executions.
/// Implementations must provide create-only preparation and fenced state transitions.
/// </summary>
public interface IToolExecutionStateStore
{
    Task<ToolExecutionPrepareResult> TryPrepareAsync(
        ToolExecutionPreparation preparation,
        CancellationToken cancellationToken = default);

    Task<ToolExecutionStartResult> TryStartAsync(
        ToolExecutionStartRequest request,
        CancellationToken cancellationToken = default);

    Task<ToolExecutionCompleteResult> TryCompleteAsync(
        ToolExecutionCompletion completion,
        CancellationToken cancellationToken = default);

    Task<ToolExecutionState?> GetToolExecutionStateAsync(
        string executionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
        ToolExecutionStateQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared structural rules used by state-store implementations. They intentionally compare values,
/// not record/dictionary references.
/// </summary>
public static class ToolExecutionStateRules
{
    public static void ValidatePreparation(ToolExecutionPreparation preparation)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        if (string.IsNullOrWhiteSpace(preparation.ExecutionId) ||
            string.IsNullOrWhiteSpace(preparation.SessionId) ||
            string.IsNullOrWhiteSpace(preparation.ThreadId) ||
            string.IsNullOrWhiteSpace(preparation.AgentId) ||
            string.IsNullOrWhiteSpace(preparation.RunId) ||
            string.IsNullOrWhiteSpace(preparation.ToolId) ||
            string.IsNullOrWhiteSpace(preparation.CallId) ||
            preparation.Iteration < 0 || preparation.ToolOrdinal < 0)
        {
            throw new ArgumentException("Tool execution preparation contains an invalid identity.", nameof(preparation));
        }

        bool approved = preparation.SourceKind == ToolExecutionSourceKind.ApprovedContinuation;
        if (approved != (preparation.ApprovalClaim is not null))
        {
            throw new ArgumentException(
                "Approved execution sources require an Approval claim and direct sources must not contain one.",
                nameof(preparation));
        }
    }

    public static bool SamePreparation(ToolExecutionPreparation left, ToolExecutionPreparation right)
    {
        return System.Text.Json.JsonSerializer.Serialize(left with { PreparedAtUtc = default }) ==
               System.Text.Json.JsonSerializer.Serialize(right with { PreparedAtUtc = default });
    }

    public static bool SameCompletion(ToolExecutionState state, ToolExecutionCompletion completion)
    {
        return IsCoherentTerminal(state) &&
               string.Equals(state.ExecutionId, completion.ExecutionId, StringComparison.Ordinal) &&
               string.Equals(state.StartClaimId, completion.StartClaimId, StringComparison.Ordinal) &&
               state.CompletedAtUtc == completion.CompletedAtUtc &&
               state.EffectKnowledge == completion.EffectKnowledge &&
               state.EffectEvidence == completion.EffectEvidence &&
               System.Text.Json.JsonSerializer.Serialize(state.Result) ==
               System.Text.Json.JsonSerializer.Serialize(completion.Result);
    }

    /// <summary>
    /// Checks the terminal aggregate's structural evidence, not goal success or retry authority.
    /// Unknown remains a coherent but unresolved effect; unfamiliar knowledge fails closed.
    /// </summary>
    public static bool IsCoherentTerminal(ToolExecutionState state)
    {
        if (state is not { Lifecycle: ToolExecutionLifecycleState.Terminal, CompletedAtUtc: not null,
                Preparation: { } preparation, Result: { } result } ||
            string.IsNullOrWhiteSpace(preparation.ExecutionId) ||
            string.IsNullOrWhiteSpace(preparation.ToolId) || string.IsNullOrWhiteSpace(preparation.CallId) ||
            !string.Equals(preparation.ToolId, result.ToolId, StringComparison.Ordinal) ||
            !string.Equals(preparation.CallId, result.CallId, StringComparison.Ordinal))
            return false;

        bool started = !string.IsNullOrWhiteSpace(state.StartClaimId) && state.StartedAtUtc is not null;
        return state.EffectKnowledge switch
        {
            ToolEffectKnowledge.KnownNotExecuted => !result.Success && state.StartClaimId is null &&
                state.StartedAtUtc is null && state.EffectEvidence is null,
            ToolEffectKnowledge.Unknown => started && !result.Success && state.EffectEvidence is null,
            ToolEffectKnowledge.OutcomeObserved => started && result.Success && state.EffectEvidence is null,
            ToolEffectKnowledge.KnownEffectNotStarted => started && IsEffectNotStartedFailure(result) &&
                HasExactEffectEvidence(state.EffectEvidence, preparation.ExecutionId, state.StartClaimId),
            _ => false
        };
    }

    /// <summary>
    /// Whether a failed result is compatible with trusted pre-effect evidence.
    /// This allowlist alone proves nothing; exact accepted evidence is still required.
    /// </summary>
    public static bool IsEffectNotStartedFailure(ToolResult result) =>
        result is { Success: false } && result.FailureKind is
            ToolExecutionFailureKind.None or ToolExecutionFailureKind.InvalidArguments or
            ToolExecutionFailureKind.PermissionDenied or ToolExecutionFailureKind.NotFound or
            ToolExecutionFailureKind.Unsupported;

    public static bool SameApprovalClaim(
        ToolExecutionPreparation left,
        ToolExecutionPreparation right)
    {
        return left.ApprovalClaim is not null &&
               right.ApprovalClaim is not null &&
               string.Equals(left.ApprovalClaim.ApprovalId, right.ApprovalClaim.ApprovalId, StringComparison.Ordinal) &&
               string.Equals(left.ApprovalClaim.ClaimId, right.ApprovalClaim.ClaimId, StringComparison.Ordinal);
    }

    public static bool Matches(ToolExecutionState state, ToolExecutionStateQuery query)
    {
        ToolExecutionPreparation preparation = state.Preparation;
        return Match(query.SessionId, preparation.SessionId) &&
               Match(query.ThreadId, preparation.ThreadId) &&
               Match(query.AgentId, preparation.AgentId) &&
               Match(query.RunId, preparation.RunId) &&
               Match(query.ToolId, preparation.ToolId) &&
               Match(query.CallId, preparation.CallId) &&
               Match(query.ApprovalId, preparation.ApprovalClaim?.ApprovalId) &&
               Match(query.ApprovalClaimId, preparation.ApprovalClaim?.ClaimId) &&
               (query.Lifecycle is null || query.Lifecycle == state.Lifecycle) &&
               (query.EffectKnowledge is null || query.EffectKnowledge == state.EffectKnowledge);
    }

    public static ToolExecutionCompleteOutcome ValidateCompletion(
        ToolExecutionState current,
        ToolExecutionCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(completion);
        if (current.Preparation is null || completion.Result is null ||
            !string.Equals(current.ExecutionId, completion.ExecutionId, StringComparison.Ordinal) ||
            completion.EffectKnowledge is not (ToolEffectKnowledge.KnownNotExecuted or ToolEffectKnowledge.Unknown or
                ToolEffectKnowledge.OutcomeObserved or ToolEffectKnowledge.KnownEffectNotStarted))
            return ToolExecutionCompleteOutcome.Conflict;

        if (current.Lifecycle == ToolExecutionLifecycleState.Terminal)
        {
            return SameCompletion(current, completion)
                ? ToolExecutionCompleteOutcome.Idempotent
                : ToolExecutionCompleteOutcome.Conflict;
        }

        if (!string.Equals(current.Preparation.ToolId, completion.Result.ToolId, StringComparison.Ordinal) ||
            !string.Equals(current.Preparation.CallId, completion.Result.CallId, StringComparison.Ordinal))
        {
            return ToolExecutionCompleteOutcome.Conflict;
        }

        if (current.Lifecycle == ToolExecutionLifecycleState.Prepared)
        {
            if (current.EffectKnowledge != ToolEffectKnowledge.KnownNotExecuted || current.StartClaimId is not null ||
                current.StartedAtUtc is not null || current.CompletedAtUtc is not null || current.Result is not null ||
                current.EffectEvidence is not null)
                return ToolExecutionCompleteOutcome.Conflict;

            return completion.StartClaimId is null &&
                   completion.EffectKnowledge == ToolEffectKnowledge.KnownNotExecuted &&
                   !completion.Result.Success && completion.EffectEvidence is null
                ? ToolExecutionCompleteOutcome.Completed
                : ToolExecutionCompleteOutcome.NotStarted;
        }

        if (current.Lifecycle != ToolExecutionLifecycleState.Started ||
            current.EffectKnowledge != ToolEffectKnowledge.Unknown ||
            string.IsNullOrWhiteSpace(current.StartClaimId) || current.StartedAtUtc is null ||
            current.CompletedAtUtc is not null || current.Result is not null || current.EffectEvidence is not null)
            return ToolExecutionCompleteOutcome.Conflict;

        if (!string.Equals(current.StartClaimId, completion.StartClaimId, StringComparison.Ordinal))
        {
            return ToolExecutionCompleteOutcome.StaleStartClaim;
        }

        return IsCoherentTerminal(current with
        {
            Lifecycle = ToolExecutionLifecycleState.Terminal,
            CompletedAtUtc = completion.CompletedAtUtc,
            EffectKnowledge = completion.EffectKnowledge,
            Result = completion.Result,
            EffectEvidence = completion.EffectEvidence
        })
            ? ToolExecutionCompleteOutcome.Completed
            : ToolExecutionCompleteOutcome.Conflict;
    }

    private static bool HasExactEffectEvidence(ToolEffectNotStartedEvidence? evidence, string executionId, string? startClaimId) =>
        evidence is not null && !string.IsNullOrWhiteSpace(evidence.SourceId) &&
        string.Equals(evidence.Schema, ToolEffectNotStartedEvidence.CurrentSchema, StringComparison.Ordinal) &&
        string.Equals(evidence.ExecutionId, executionId, StringComparison.Ordinal) &&
        string.Equals(evidence.StartClaimId, startClaimId, StringComparison.Ordinal);

    private static bool Match(string? filter, string? value) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(filter, value, StringComparison.Ordinal);
}
