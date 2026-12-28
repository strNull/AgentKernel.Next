namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Opt-in, same-Run goal continuity. Null options preserve legacy behavior. Assessments
/// consume existing iteration slots; this policy grants no new budget or permissions.
/// The immutable Start owns the policy, including after approval continuation.
/// </summary>
public sealed record GoalContinuityOptions(int MaxAssessments = 2)
{
    /// <summary>Start-only opt-in to bounded advisory observation text; source identities and authority remain unchanged.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GoalContinuityObservationProjectionPolicy? ObservationProjection { get; init; }
}

/// <summary>Exact managed identities supplied by the Kernel, not a latest-task lookup.</summary>
public sealed record GoalContinuityContextRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    string ThreadId,
    string RunId,
    string GoalAnchorRef,
    string StartRequestId,
    string ActivationRequestId,
    ExecutionActivationKind ActivationKind,
    MultimodalMessage OriginalGoalMessage,
    MultimodalMessage? ActivationUserMessage,
    IReadOnlyList<GoalContinuityControlSource> ControlSources)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BudgetSegmentActivationProof? BudgetSegment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public VerificationFeedbackActivationProof? VerificationFeedback { get; init; }
    /// <summary>Exact input-response association. This input is not a new goal or a new control grant.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedExternalInputActivationProof? ExternalInput { get; init; }
}

/// <summary>Read projection of the original pending input and this explicit response delivery.</summary>
public sealed record ManagedExternalInputActivationProof(AgentExecutionScope Scope, string AgentExecutionId,
    string ContinuationRequestId, string ExternalInputRequestId, string RequestIdentity,
    string SourceRunId, string SourceAdmissionId, string SourceActivationId,
    string CheckpointId, string CheckpointDigest, string SourceToolCallId,
    string SubmissionIdentity, string CurrentAdmissionId, string CurrentActivationId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionActivationFence? CurrentFence { get; init; }
}

internal static class ManagedExternalInputContext
{
    internal static ManagedExternalInputActivationProof Create(AgentExecutionSnapshot snapshot,
        string continuationId, ExecutionContinuationPlan plan, ManagedExternalInputSubmission submission)
    {
        if (!ManagedExternalInputRules.ValidateState(snapshot) || !ManagedExternalInputRules.ValidateSubmission(submission))
            throw new InvalidOperationException("Managed input source is unavailable.");
        ManagedExternalInputRecord? input = ManagedExternalInputRules.Find(snapshot, submission.RequestId);
        if (input is null || input.Request.RunId != plan.RunId || input.Request.SourceToolCallId != submission.SourceToolCallId ||
            input.CheckpointDigest != submission.CheckpointDigest || input.Request.Checkpoint.CheckpointId != submission.CheckpointId ||
            input.Response is { } response && (response.ContinuationRequestId != continuationId || response.Submission != submission))
            throw new InvalidOperationException("Managed input source identity changed.");
        return new(snapshot.Scope, snapshot.Record.AgentExecutionId, continuationId, submission.RequestId,
            input.RequestIdentity, input.Request.RunId, input.SourceAdmissionId, input.SourceActivationId,
            submission.CheckpointId, submission.CheckpointDigest, submission.SourceToolCallId,
            ManagedExternalInputRules.SubmissionIdentity(submission), plan.AdmissionId, plan.ActivationId)
        {
            CurrentFence = snapshot.Admission?.AdmissionId == plan.AdmissionId &&
                snapshot.Admission.ActivationReceipt is { } activation && activation.Kind == ExecutionActivationKind.ExternalInputResume
                ? AgentExecutionActivationFence.FromReceipt(activation) with { ContinuationRequestId = continuationId } : null
        };
    }
}

/// <summary>
/// Original Start and NormalResume user inputs in causal order, oldest first.
/// The Kernel follows predecessor exit receipts, never timestamps or unrelated
/// reserved operations. Approval decisions do not add or replace user controls.
/// </summary>
public sealed record GoalContinuityControlSource(string RequestId, string RunId, MultimodalMessage UserMessage);

/// <summary>
/// A trusted Host's read-only projection of immutable goal and current user-control
/// sources. Revisions identify source content, not Execution.Version. The Host must
/// resolve exact original sources; unavailable or ambiguous sources return null.
/// Model text and mutable task titles are not control authority.
/// </summary>
public sealed record GoalContinuityContext(
    string AgentExecutionId,
    string GoalAnchorRef,
    string GoalSourceId,
    string GoalRevision,
    string ControlSourceId,
    string ControlRevision,
    string Goal,
    IReadOnlyList<string> Constraints,
    GoalContinuityControl Control = GoalContinuityControl.Continue);

public enum GoalContinuityControl { Continue, WaitForHuman, Cancel }

/// <summary>
/// Reads existing Host sources only. Must not invoke a model/tool, create work, or
/// mutate a task. The Kernel checks it before model dispatch, after model return,
/// and before approval continuation. Typed controls are not inferred from prose;
/// constraints remain model input. This is not an atomic mid-tool stop mechanism.
/// It is not a verifier and cannot grant tool, approval, or continuation authority.
/// </summary>
public interface IGoalContinuityContextProvider
{
    Task<GoalContinuityContext?> GetContextAsync(
        GoalContinuityContextRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Model advice only. No member means verified goal success.</summary>
public enum GoalContinuityRecommendation { ContinueWithinRun, ReturnCandidate, NeedHumanInput, Indeterminate }

/// <summary>Validated syntax and references do not make model advice authoritative.</summary>
public sealed record GoalContinuityAssessment(
    GoalContinuityRecommendation Recommendation,
    IReadOnlyList<string> ToolExecutionIds,
    string NextStep,
    string ReasonCode);

public enum GoalContinuityStopReason
{
    NeedVerification,
    NeedHumanInput,
    Indeterminate,
    BudgetExhausted,
    AssessmentLimit,
    NoProgress,
    SourceUnavailable,
    SourceConflict,
    CancelRequested,
    NeedApproval,
    NeedReconciliation,
    InvalidAssessment
}

/// <summary>
/// Why this Run returned without claiming goal success. This does not set an
/// Execution lifecycle or replace Approval/Tool authority. A normal returned Run
/// with IsCompleted=false retains the existing Job status mapping (Failed).
/// No exception or automatic retry is implied. Host settlement remains explicit.
/// </summary>
public sealed record GoalContinuityResult(
    GoalContinuityStopReason StopReason,
    string ReasonCode,
    int AssessmentsPerformed,
    GoalContinuityAssessment? LastAssessment = null);
