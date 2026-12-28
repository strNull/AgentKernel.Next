using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Immutable opt-in for one advice request within the original Execution budget.</summary>
public sealed record ExecutionEvaluationAdvicePolicy(string ProfileId, string ProfileRevision,
    string DisclosurePurpose, string DataClassification, string AuthorizationRef, string AuthorizationRevision);

/// <summary>One bounded text projection of the manifest evidence at the exact zero-based index.</summary>
public sealed record EvaluationEvidenceProjection(int EvidenceIndex, string Content);

/// <summary>CriteriaContentRef equals Request.Policy.CriteriaContentIdentity. ProjectionDigest is
/// computed with ExecutionEvaluationAdviceRules.ProjectionDigest after selecting the immutable content.</summary>
public sealed record FrozenEvaluationInput(ExecutionVerificationRequest Request,
    ExecutionVerificationEvidenceManifest Manifest, string CriteriaContentRef, string CriteriaText,
    string ProjectionRef, string ProjectionRevision, string ProjectionDigest,
    IReadOnlyList<EvaluationEvidenceProjection> Projection);

public enum EvaluationAdviceInputDisposition { Frozen = 1, AlreadyEvaluated, Unavailable, Conflict }
public sealed record EvaluationAdviceInputResult(EvaluationAdviceInputDisposition Disposition,
    FrozenEvaluationInput? Input = null);

/// <summary>Reads previously authorized durable evidence and freezes a dedicated immutable projection.
/// All business state and target observation I/O remain outside this callback.</summary>
public interface IExecutionEvaluationAdviceInputSource
{
    Task<EvaluationAdviceInputResult> GetFrozenInputAsync(ExecutionVerificationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record EvaluationDispatchContext(ExecutionVerificationRequest Request, string EvaluationId,
    string ManifestIdentity, string ProjectionDigest, ExecutionBudgetRuntimeBinding Runtime,
    ExecutionEvaluationAdvicePolicy Policy)
{
    [JsonIgnore]
    public string ContextIdentity => ExecutionEvaluationAdviceRules.ContextIdentity(this);
}
public enum EvaluationAdviceAuthorizationDisposition { Allowed = 1, Denied, Unavailable, Conflict }
public sealed record EvaluationAdviceAuthorizationResult(string ContextIdentity,
    EvaluationAdviceAuthorizationDisposition Disposition);
public interface IExecutionEvaluationAdviceAuthorization
{
    /// <summary>Fresh permission for the exact disclosure purpose and destination. An Allowed result
    /// must echo ContextIdentity. Read-only verification permission is checked separately.</summary>
    Task<EvaluationAdviceAuthorizationResult> AuthorizeDispatchAsync(EvaluationDispatchContext context,
        CancellationToken cancellationToken = default);
}

public enum ExecutionEvaluationAdviceConclusion { AppearsSupported = 1, AppearsContradicted, InsufficientInformation }
public enum ExecutionEvaluationGapKind { MissingEvidence = 1, AmbiguousEvidence, ContradictoryEvidence, UnsupportedConclusion }
public sealed record ExecutionEvaluationAdvice(ExecutionEvaluationAdviceConclusion Conclusion,
    IReadOnlyList<int> EvidenceIndices, IReadOnlyList<ExecutionEvaluationGapKind> Gaps);
public enum ExecutionEvaluationAdviceState { Unused = 1, Charged, Recorded, Unknown }

/// <summary>A bounded advice receipt with an independent child CAS version.</summary>
public sealed record ExecutionEvaluationAdviceRecord(long Version, ExecutionEvaluationAdviceState State,
    EvaluationDispatchContext? Context, ExecutionEvaluationAdvice? Advice, bool FromModel,
    string? AdviceDigest, string? DiagnosticCode, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public static ExecutionEvaluationAdviceRecord Unused { get; } = new(1, ExecutionEvaluationAdviceState.Unused,
        null, null, false, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    public override string ToString() => $"ExecutionEvaluationAdviceRecord {{ Version = {Version}, State = {State}, Payload = [redacted] }}";
}

public enum ExecutionEvaluationAdviceQueryDisposition
{ Missing = 1, PendingOrUnknown, Recorded, Stale, Conflict, Denied }
public sealed record ExecutionEvaluationAdviceQueryResult(ExecutionEvaluationAdviceQueryDisposition Disposition,
    ExecutionEvaluationAdviceRecord? Record = null);
