using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>An explicit trusted-Host intent. Scope is isolation, not an authentication credential.</summary>
public sealed record AgentExecutionContinuationRequest(
    AgentExecutionScope Scope, string AgentExecutionId, string ContinuationRequestId,
    long ExpectedExecutionVersion, string PredecessorExitReceiptId,
    ExecutionContinuationIntent Intent, AgentProfile Agent,
    AgentRunRequest? RunRequest = null, ApprovalResumeRequest? ApprovalRequest = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedback? VerificationFeedback { get; init; }
    /// <summary>Exact response to the original managed Text request; not a new goal or Tool permission.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedExternalInputSubmission? ExternalInput { get; init; }
    // Kernel-derived immutable delivery projection, never supplied by a Host.
    internal ManagedExternalInputResumeRequest? ManagedInputDelivery { get; init; }
}

public enum AgentExecutionContinuationDisposition
{
    JobSubmitted, NeedApproval, NeedReconciliation, Conflict, Unknown, NeedHumanInput
}

/// <summary>
/// Submission proves durable delivery only, never worker, Tool, Run or Execution completion.
/// A normally owned in-flight Tool can coexist with JobSubmitted. Issues describe this observation,
/// not permission to stop observing or to resume/replay work. Reconciliation and unreadable authority
/// remain blocking for progress; a later write must independently pass its original authority gates.
/// </summary>
public sealed record AgentExecutionContinuationResult(
    AgentExecutionContinuationDisposition Disposition, IReadOnlyList<string> Issues,
    ExecutionContinuationRecord? Request = null, AgentRunJobDescriptor? Job = null);

public sealed partial class AgentKernel
{
    internal AgentExecutionContinuationCoordinator? ExecutionContinuationCoordinator { get; set; }

    /// <summary>Advances this exact explicit operation. It does not schedule retries or recovery.</summary>
    public Task<AgentExecutionContinuationResult> ContinueAgentExecutionAsync(
        AgentExecutionContinuationRequest request, CancellationToken cancellationToken = default) =>
        RequireContinuationCoordinator().ContinueAsync(request, cancellationToken);

    /// <summary>Reads original authority only. Does not accept, reserve, activate or submit.</summary>
    public Task<AgentExecutionContinuationResult> DiagnoseAgentExecutionContinuationAsync(
        AgentExecutionScope scope, string executionId, string continuationRequestId,
        CancellationToken cancellationToken = default) =>
        RequireContinuationCoordinator().DiagnoseAsync(scope, executionId, continuationRequestId, cancellationToken);

    private AgentExecutionContinuationCoordinator RequireContinuationCoordinator() =>
        ExecutionContinuationCoordinator ?? throw new InvalidOperationException(
            "Continuation requires compatible Execution, boundary, admission and Job capabilities.");
}
