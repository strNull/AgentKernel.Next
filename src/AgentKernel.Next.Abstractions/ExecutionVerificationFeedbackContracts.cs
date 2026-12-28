using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Initial Host opt-in. These opaque references never authorize fresh observation I/O.</summary>
public sealed record ExecutionVerificationFeedbackPolicy(string AuthorizationRef, string AuthorizationRevision,
    string CriteriaAuthority, string CriteriaId, string CriteriaRevision, string CriteriaContentIdentity,
    string VerifierAuthority, string VerifierRevision, string ObservationGrantRef, string ObservationGrantRevision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionBudgetExhaustedVerificationPolicy? BudgetExhaustedVerification { get; init; }
}

/// <summary>Initial Host opt-in selecting the exhausted-boundary verification policy.</summary>
public sealed record ExecutionBudgetExhaustedVerificationPolicy(string Schema)
{
    public const string SupportedSchema = "budget-exhausted-terminal-verification-v1";
    public static ExecutionBudgetExhaustedVerificationPolicy TerminalOnlyV1 { get; } = new(SupportedSchema);
    public static ExecutionBudgetExhaustedVerificationPolicy VerifyThenContinueV1 { get; } = new("budget-exhausted-verify-then-continue-v1");
}

public enum ExecutionVerificationConclusion { Satisfied, NotSatisfied, Indeterminate }

/// <summary>Trusted Host attestation of definite incompleteness, new causally verified progress,
/// and remaining work within the exact request's original authorized phase. This is not permission
/// to execute and must not be inferred from missing evidence, model advice, or changing hashes alone.</summary>
public enum ExecutionVerificationContinuationReadiness { SameStageIncompleteCanContinue = 1 }

public sealed record ExecutionVerificationRequest(AgentExecutionScope Scope, string AgentExecutionId,
    string StartRequestId, long ExpectedExecutionVersion, string AcceptedExitReceiptId,
    string PolicyFingerprint, ExecutionVerificationFeedbackPolicy Policy, string ControlChainIdentity,
    string RunId, string AdmissionId, string ActivationId, long EntryVersion, string EntryFingerprint)
{
    public string VerificationRequestId => ExecutionVerificationFeedbackRules.RequestIdentity(this);
}

/// <summary>Exact stored input provenance, including causal coverage. The Host checks its truth and freshness.</summary>
public sealed record ExecutionVerificationEvidenceReference(string ProducerAuthority, string ProducerId,
    string ProducerRevision, AgentExecutionScope Scope, string AgentExecutionId, string RunId,
    string TargetIdentity, string SourceVersion, string ContentIdentity, string CausalCoverageIdentity,
    string ObservationGrantRef, string ObservationGrantRevision, string? InvocationId = null,
    string? ToolExecutionId = null, string? ApprovalId = null);

/// <summary>Host must create-if-absent this input before evaluating; retries retain the original winner.</summary>
public sealed record ExecutionVerificationEvidenceManifest(string VerificationRequestId, string ManifestIdentity,
    string CriteriaIdentity, string ControlChainIdentity, IReadOnlyList<ExecutionVerificationEvidenceReference> Evidence);

/// <summary>Durable immutable Host result. GapSummary is bounded observational data, never user control.</summary>
[JsonConverter(typeof(ExecutionVerificationFeedbackConverter))]
public sealed record ExecutionVerificationFeedback(ExecutionVerificationRequest Request,
    ExecutionVerificationConclusion Conclusion, AgentExecutionVerificationReference VerificationRef,
    ExecutionVerificationEvidenceManifest Manifest, string ObservationIdentity, string GapSummary)
{
    public string Schema { get; init; } = ExecutionVerificationFeedbackRules.FeedbackSchema;

    /// <summary>Affirms that the original phase is explicitly incomplete and can continue.
    /// Only valid for NotSatisfied under VerifyThenContinueV1; absence grants no new exhausted-boundary continuation eligibility.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationContinuationReadiness? ContinuationReadiness { get; init; }
}

public sealed record ExecutionVerificationFeedbackRef(string VerificationRequestId, string CanonicalFeedbackIdentity);
public enum ExecutionVerificationEvaluationDisposition { Available, Unavailable, Conflict }
public sealed record ExecutionVerificationEvaluationResult(ExecutionVerificationEvaluationDisposition Disposition,
    ExecutionVerificationFeedback? Feedback = null, IReadOnlyList<string>? Issues = null);

/// <summary>Trusted composition-root callback. Only existing authorized durable records and bounded local
/// deterministic assertions are allowed. No fresh target I/O, model, Tool, or Kernel/Product mutation.
/// Input manifest and final result are independently create-if-absent; all callers return their durable winner.</summary>
public interface IExecutionOutcomeVerificationProvider
{
    Task<ExecutionVerificationEvaluationResult> GetOrEvaluateStoredEvidenceAsync(ExecutionVerificationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ExecutionVerificationPreparedOutcome(string HostOperationRef, string HostBindingIdentity,
    ExecutionVerificationFeedback Feedback, AgentExecutionTerminalizationRequest Request);
public enum ExecutionVerificationPreparedOutcomeDisposition { Absent, Prepared, Unavailable, Conflict }
public sealed record ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition Disposition,
    ExecutionVerificationPreparedOutcome? Outcome = null, IReadOnlyList<string>? Issues = null);

/// <summary>Purpose-limited fresh authorization for this original prepared request alone.</summary>
public sealed record PreparedTerminalizationAuthorizationContext(ExecutionVerificationPreparedOutcome Outcome)
{
    public string ContextIdentity => ExecutionVerificationFeedbackRules.PreparedContextIdentity(this);
}
public enum PreparedTerminalizationAuthorizationDisposition { Allowed, Denied, Unavailable, Conflict }
public sealed record PreparedTerminalizationAuthorizationResult(string ContextIdentity,
    PreparedTerminalizationAuthorizationDisposition Disposition);

/// <summary>Host owns the unique terminal request. Read-only lookup precedes generic pending gates.
/// Prepare/Confirm run outside Kernel locks and cannot recursively drive execution. Authorization excludes
/// only the exact durable pending operation, preserving every other current control/authority gate.</summary>
public interface IExecutionVerifiedOutcomeHost
{
    Task<ExecutionVerificationPreparedOutcomeResult> GetPreparedOutcomeAsync(ExecutionVerificationRequest request,
        CancellationToken cancellationToken = default);
    Task<ExecutionVerificationPreparedOutcomeResult> PrepareAsync(ExecutionVerificationFeedback feedback,
        CancellationToken cancellationToken = default);
    Task<PreparedTerminalizationAuthorizationResult> AuthorizePreparedSubmissionAsync(
        PreparedTerminalizationAuthorizationContext context, CancellationToken cancellationToken = default);
    Task ConfirmCommittedAsync(ExecutionVerificationPreparedOutcome outcome,
        AgentExecutionTerminalizationRecord receipt, CancellationToken cancellationToken = default);
}

public sealed record ExecutionVerificationAuthorizationBinding(string PolicyIdentity, string ControlChainIdentity);
public sealed record ExecutionVerificationFeedbackStoreDescriptor(string StorageIdentity, string Protocol);
/// <summary>Opt-in joint authority capability; unsupported stores must reject enrollment.</summary>
public interface IAgentExecutionVerificationFeedbackStore : IAgentExecutionIterationBudgetStore, IAgentExecutionTerminalizationStore
{
    ExecutionVerificationFeedbackStoreDescriptor VerificationFeedbackStoreDescriptor { get; }
}

/// <summary>Durable allocation source and exact current delivery, including Approval in the same Run.</summary>
public sealed record VerificationFeedbackActivationProof(AgentExecutionScope Scope, string AgentExecutionId,
    string StartRequestId, string PolicyFingerprint, string FeedbackRequestId, string ReservationId, string RunId,
    string SourceAdmissionId, string SourceActivationId, string CurrentAdmissionId, string CurrentActivationId,
    string PredecessorExitReceiptId, ExecutionBudgetRealControlBinding RealControl,
    ExecutionVerificationFeedbackRef FeedbackRef)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionActivationFence? CurrentFence { get; init; }
}

public enum ExecutionVerificationAdvanceDisposition
{
    JobSubmitted, Succeeded, Indeterminate, NotOptedIn, IneligibleBoundary, BudgetLimitReached,
    NoProgress, AuthorizationDenied, NeedReconciliation, Conflict, Unknown, NotSatisfied
}
public sealed record ExecutionVerificationAdvanceRequest(AgentExecutionScope Scope, string AgentExecutionId,
    long ExpectedExecutionVersion, string PredecessorExitReceiptId);
public sealed record ExecutionVerificationAdvanceResult(ExecutionVerificationAdvanceDisposition Disposition,
    VerificationFeedbackActivationProof? Feedback = null, AgentRunJobDescriptor? Job = null,
    AgentExecutionTerminalizationResult? Terminalization = null, IReadOnlyList<string>? Issues = null);
