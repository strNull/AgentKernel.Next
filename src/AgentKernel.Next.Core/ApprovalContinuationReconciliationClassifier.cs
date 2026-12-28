using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal enum ApprovalContinuationReconciliationDisposition
{
    InitialClaimAvailable = 0,
    EvidenceUnavailable = 1,
    EvidenceInsufficient = 2,
    StartClaimCompetitionAllowed = 3,
    TerminalResultAvailable = 4,
    ExternalReconciliationRequired = 5,
    ContinuationAlreadyApplied = 6,
    InconsistentEvidence = 7
}

internal sealed record ApprovalContinuationReconciliationResult(
    ApprovalContinuationReconciliationDisposition Disposition,
    ApprovalContinuation? Continuation = null,
    ToolExecutionState? ToolExecution = null,
    string? Diagnostic = null);

/// <summary>
/// Classifies durable Approval-continuation and Tool-execution evidence. The result is a snapshot,
/// not an execution permit: a Prepared execution can advance only through the store's Start CAS.
/// </summary>
internal static class ApprovalContinuationReconciliationClassifier
{
    public static async Task<ApprovalContinuationReconciliationResult> ClassifyAsync(
        ApprovalRequest approval,
        ApprovalResolution? resolution,
        ApprovalContinuation? continuation,
        IToolExecutionStateStore toolExecutionStateStore,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(toolExecutionStateStore);
        cancellationToken.ThrowIfCancellationRequested();

        if (resolution is null ||
            resolution.Decision != ApprovalDecisionKind.Approved ||
            !UsesDecisionClaimProtocol(resolution) ||
            approval.ToolCall is null ||
            approval.ToolDefinition is null)
        {
            return Inconsistent(
                continuation,
                null,
                "Approval continuation evidence requires an Approved decision-claim-v1 Tool payload.");
        }

        IReadOnlyList<ToolExecutionState> approvalExecutions;
        try
        {
            approvalExecutions = await toolExecutionStateStore.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(
                    ApprovalId: approval.ApprovalId,
                    Take: 2),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return EvidenceUnavailable(continuation, exception);
        }

        if (approvalExecutions.Count > 1)
        {
            return Inconsistent(
                continuation,
                null,
                "More than one Tool execution is associated with the same Approval.");
        }

        ToolExecutionState? approvalExecution = approvalExecutions.SingleOrDefault();
        if (continuation is null)
        {
            return approvalExecution is null
                ? new ApprovalContinuationReconciliationResult(
                    ApprovalContinuationReconciliationDisposition.InitialClaimAvailable,
                    Diagnostic: "No continuation claim or Approval-linked Tool execution exists; normal first-claim CAS remains available.")
                : Inconsistent(
                    null,
                    approvalExecution,
                    "A Tool execution exists for an Approval that has no durable continuation claim.");
        }

        if (!ContinuationMatchesApproval(continuation, approval))
        {
            return Inconsistent(
                continuation,
                null,
                "The durable continuation identity does not match the approved request snapshot.");
        }

        string expectedExecutionId = ToolExecutionIdentity.Create(
            continuation.ThreadId,
            continuation.SourceRunId ?? string.Empty,
            approval.Checkpoint.Iteration,
            0,
            continuation.Identity);

        ToolExecutionState? executionById;
        try
        {
            executionById = await toolExecutionStateStore.GetToolExecutionStateAsync(
                expectedExecutionId,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return EvidenceUnavailable(continuation, exception);
        }

        if (approvalExecution is not null &&
            !string.Equals(approvalExecution.ExecutionId, expectedExecutionId, StringComparison.Ordinal))
        {
            return Inconsistent(
                continuation,
                approvalExecution,
                "The Approval is associated with a Tool execution outside the current continuation claim.");
        }

        if (executionById is not null && !ExecutionMatchesClaim(executionById, continuation))
        {
            return Inconsistent(
                continuation,
                executionById,
                "The expected Tool ExecutionId is associated with a different Approval claim.");
        }

        if ((approvalExecution is null) != (executionById is null))
        {
            return Inconsistent(
                continuation,
                approvalExecution ?? executionById,
                "Tool execution lookup by Approval and by canonical ExecutionId disagree.");
        }

        if (approvalExecution is not null &&
            executionById is not null &&
            !ToolExecutionStateRules.SamePreparation(approvalExecution.Preparation, executionById.Preparation))
        {
            return Inconsistent(
                continuation,
                executionById,
                "Tool execution lookups disagree about the immutable preparation payload.");
        }

        ToolExecutionState? execution = executionById ?? approvalExecution;
        if (execution is null)
        {
            return continuation.State == ApprovalContinuationState.Applied
                ? new ApprovalContinuationReconciliationResult(
                    ApprovalContinuationReconciliationDisposition.ContinuationAlreadyApplied,
                    continuation,
                    Diagnostic: "The Approval authority records the local continuation as already applied.")
                : new ApprovalContinuationReconciliationResult(
                    ApprovalContinuationReconciliationDisposition.EvidenceInsufficient,
                    continuation,
                    Diagnostic: "A missing ToolExecution record does not prove that external execution never began.");
        }

        if (!ExecutionMatchesApproval(execution, approval, continuation) ||
            !HasConsistentLifecycle(execution))
        {
            return Inconsistent(
                continuation,
                execution,
                "Tool execution identity, payload, result, or lifecycle evidence is inconsistent.");
        }

        if (continuation.State == ApprovalContinuationState.Applied)
        {
            return new ApprovalContinuationReconciliationResult(
                ApprovalContinuationReconciliationDisposition.ContinuationAlreadyApplied,
                continuation,
                execution,
                "The local continuation is already applied; duplicate resume must be rejected.");
        }

        return execution.Lifecycle switch
        {
            ToolExecutionLifecycleState.Prepared => new ApprovalContinuationReconciliationResult(
                ApprovalContinuationReconciliationDisposition.StartClaimCompetitionAllowed,
                continuation,
                execution,
                "Execution is only Prepared; any future admission must win the existing Start CAS."),
            ToolExecutionLifecycleState.Started => new ApprovalContinuationReconciliationResult(
                ApprovalContinuationReconciliationDisposition.ExternalReconciliationRequired,
                continuation,
                execution,
                "Execution crossed Start and effect knowledge is Unknown; automatic replay is forbidden."),
            ToolExecutionLifecycleState.Terminal
                when execution.EffectKnowledge == ToolEffectKnowledge.Unknown =>
                new ApprovalContinuationReconciliationResult(
                    ApprovalContinuationReconciliationDisposition.ExternalReconciliationRequired,
                    continuation,
                    execution,
                    "Terminal failure does not establish external effect state; automatic replay is forbidden."),
            ToolExecutionLifecycleState.Terminal => new ApprovalContinuationReconciliationResult(
                ApprovalContinuationReconciliationDisposition.TerminalResultAvailable,
                continuation,
                execution,
                "Canonical terminal ToolResult can support forward recovery without Tool re-execution."),
            _ => Inconsistent(continuation, execution, "Tool execution lifecycle is unsupported.")
        };
    }

    private static bool ContinuationMatchesApproval(
        ApprovalContinuation continuation,
        ApprovalRequest approval)
    {
        return Same(continuation.ApprovalId, approval.ApprovalId) &&
               Same(continuation.SessionId, approval.Session.SessionId) &&
               Same(continuation.ThreadId, approval.Thread.ThreadId) &&
               Same(continuation.AgentId, approval.Thread.AgentId) &&
               Same(continuation.CheckpointId, approval.Checkpoint.CheckpointId) &&
               Same(continuation.SourceRunId, ReadSourceRunId(approval)) &&
               Same(continuation.ToolCallId, approval.ToolCall?.CallId) &&
               !string.IsNullOrWhiteSpace(continuation.ClaimId);
    }

    private static bool ExecutionMatchesClaim(
        ToolExecutionState execution,
        ApprovalContinuation continuation)
    {
        ApprovalContinuationClaimIdentity? claim = execution.Preparation.ApprovalClaim;
        return execution.Preparation.SourceKind == ToolExecutionSourceKind.ApprovedContinuation &&
               claim is not null &&
               Same(claim.ApprovalId, continuation.ApprovalId) &&
               Same(claim.ClaimId, continuation.ClaimId);
    }

    private static bool ExecutionMatchesApproval(
        ToolExecutionState execution,
        ApprovalRequest approval,
        ApprovalContinuation continuation)
    {
        ToolExecutionPreparation preparation = execution.Preparation;
        return ExecutionMatchesClaim(execution, continuation) &&
               Same(preparation.SessionId, continuation.SessionId) &&
               Same(preparation.ThreadId, continuation.ThreadId) &&
               Same(preparation.AgentId, continuation.AgentId) &&
               Same(preparation.RunId, continuation.SourceRunId) &&
               preparation.Iteration == approval.Checkpoint.Iteration &&
               preparation.ToolOrdinal == 0 &&
               Same(preparation.ToolId, approval.ToolDefinition?.ToolId) &&
               Same(preparation.CallId, continuation.ToolCallId) &&
               Same(preparation.CallId, approval.ToolCall?.CallId) &&
               Same(preparation.ArgumentsJson, approval.ToolCall?.ArgumentsJson) &&
               (execution.Result is null ||
                (Same(execution.Result.ToolId, preparation.ToolId) &&
                 Same(execution.Result.CallId, preparation.CallId)));
    }

    private static bool HasConsistentLifecycle(ToolExecutionState execution)
    {
        return execution.Lifecycle switch
        {
            ToolExecutionLifecycleState.Prepared =>
                execution.EffectKnowledge == ToolEffectKnowledge.KnownNotExecuted &&
                execution.StartClaimId is null &&
                execution.StartedAtUtc is null &&
                execution.CompletedAtUtc is null &&
                execution.Result is null &&
                execution.EffectEvidence is null,
            ToolExecutionLifecycleState.Started =>
                execution.EffectKnowledge == ToolEffectKnowledge.Unknown &&
                !string.IsNullOrWhiteSpace(execution.StartClaimId) &&
                execution.StartedAtUtc is not null &&
                execution.CompletedAtUtc is null &&
                execution.Result is null &&
                execution.EffectEvidence is null,
            ToolExecutionLifecycleState.Terminal => ToolExecutionStateRules.IsCoherentTerminal(execution),
            _ => false
        };
    }

    private static string? ReadSourceRunId(ApprovalRequest approval) =>
        approval.Checkpoint.Metadata is not null &&
        approval.Checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? runId)
            ? runId
            : null;

    private static bool UsesDecisionClaimProtocol(ApprovalResolution resolution) =>
        resolution.Metadata is not null &&
        resolution.Metadata.TryGetValue(ApprovalMetadataKeys.ContinuationProtocol, out string? protocol) &&
        string.Equals(protocol, ApprovalContinuationProtocols.DecisionClaimV1, StringComparison.Ordinal);

    private static ApprovalContinuationReconciliationResult Inconsistent(
        ApprovalContinuation? continuation,
        ToolExecutionState? execution,
        string diagnostic) =>
        new(
            ApprovalContinuationReconciliationDisposition.InconsistentEvidence,
            continuation,
            execution,
            diagnostic);

    private static ApprovalContinuationReconciliationResult EvidenceUnavailable(
        ApprovalContinuation? continuation,
        Exception exception) =>
        new(
            ApprovalContinuationReconciliationDisposition.EvidenceUnavailable,
            continuation,
            Diagnostic: $"Tool execution authority could not be read ({exception.GetType().Name}).");

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);
}
