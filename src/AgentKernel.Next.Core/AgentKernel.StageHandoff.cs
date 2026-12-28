using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public enum AgentExecutionStageHandoffDisposition
{
    AwaitingConfirmation, Historical, Unavailable, Conflict, NeedReconciliation
}

/// <summary>Read-only exact checkpoint report. AwaitingConfirmation is an observation, not consent
/// or a dispatch permit. The Host owns durable publication and confirmation of this exact report.</summary>
public sealed record AgentExecutionStageHandoffQueryResult(
    AgentExecutionStageHandoffDisposition Disposition,
    long? ExecutionVersion = null,
    string? ExitReceiptId = null,
    string? CheckpointDigest = null,
    ExecutionStageHandoffReport? Report = null,
    IReadOnlyList<string>? Issues = null);

public sealed partial class AgentKernel
{
    /// <summary>Reads the report at an exact accepted exit, or the current exit when omitted.
    /// Never publishes a chat message, acknowledges a human, retries a tool or starts a Run.</summary>
    public async Task<AgentExecutionStageHandoffQueryResult> GetAgentExecutionStageHandoffAsync(
        AgentExecutionScope scope, string executionId, string? exitReceiptId = null,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (AgentExecutionStore is not IAgentExecutionBoundaryStore store ||
            !ReferenceEquals(store, AgentExecutionJobStore) || !ReferenceEquals(store, AgentExecutionAuthorityToolStore) ||
            !ReferenceEquals(store, ThreadStateStore) || !ReferenceEquals(store, ConversationStore) ||
            !ReferenceEquals(store, ApprovalStore) || ExecutionBoundaryCoordinator is null || DriveObservation is null)
            return new(AgentExecutionStageHandoffDisposition.Unavailable, Issues: ["stage_handoff.store_unavailable"]);
        try
        {
            AgentExecutionSnapshot? current = await store.GetAsync(scope, executionId, cancellationToken);
            if (current is null || current.Scope != scope || current.Record.AgentExecutionId != executionId ||
                !ExecutionStageHandoffRules.ValidateEnrollment(current) ||
                ExecutionStageHandoffRules.GetPolicy(current) != ExecutionStageHandoffPolicy.ReportAndWaitV1 ||
                !ExecutionIterationBudgetRules.ValidateSnapshot(current) || current.Start is not { } start ||
                !AgentExecutionStartCoordinator.PayloadIsValid(current, start))
                return new(AgentExecutionStageHandoffDisposition.Unavailable, Issues: ["stage_handoff.source_unavailable"]);

            string? selectedId = exitReceiptId ?? current.AcceptedExitReceipt?.ExitReceiptId;
            RunExitReceipt? exit = current.ExitReceipts.SingleOrDefault(e => e.ExitReceiptId == selectedId);
            if (exit?.CheckpointBinding is not { } binding)
                return new(AgentExecutionStageHandoffDisposition.Unavailable, current.Record.Version,
                    Issues: ["stage_handoff.accepted_exit_unavailable"]);
            WorkflowCheckpoint? checkpoint = await ThreadStateStore.GetCheckpointAsync(binding.CheckpointId, cancellationToken);
            if (checkpoint?.StageHandoff is not { } report)
                return new(AgentExecutionStageHandoffDisposition.Unavailable, current.Record.Version, exit.ExitReceiptId,
                    Issues: ["stage_handoff.report_unavailable"]);
            if (!StageHandoffSourceMatches(current, exit, checkpoint, report) ||
                !await ExecutionBoundaryCoordinator.VerifyExactBindingAsync(current, binding, cancellationToken) ||
                !await StageHandoffHistoryMatchesAsync(current.Record.PrimaryThreadId, report, cancellationToken))
                return new(AgentExecutionStageHandoffDisposition.Conflict, current.Record.Version, exit.ExitReceiptId,
                    Issues: ["stage_handoff.binding_unverified"]);

            bool currentWait = current.AcceptedExitReceipt?.ExitReceiptId == exit.ExitReceiptId &&
                current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
                current.Admission?.AdmissionId == exit.AdmissionId && current.Admission.Phase == ExecutionAdmissionPhase.Closed &&
                !current.Continuations.Any(c => c.PredecessorExitReceiptId == exit.ExitReceiptId);
            if (currentWait)
            {
                if (!await ExecutionBoundaryCoordinator.VerifyAcceptedCheckpointAsync(current, cancellationToken))
                    return new(AgentExecutionStageHandoffDisposition.Conflict, current.Record.Version,
                        Issues: ["stage_handoff.current_boundary_unverified"]);
                ExecutionBoundaryAuthorityInspection authority = await new ExecutionBoundaryAuthorityReader(
                    AgentExecutionJobStore, ApprovalStore, AgentExecutionAuthorityToolStore)
                    .InspectAsync(current, current.References, null, true, cancellationToken);
                if (!authority.IsSafe)
                    return new(AgentExecutionStageHandoffDisposition.NeedReconciliation, current.Record.Version,
                        exit.ExitReceiptId, binding.CanonicalDigest, report, authority.Issues);
                AgentExecutionDriveSnapshot? delivery = await DriveObservation.ReadAsync(scope, executionId, cancellationToken);
                if (delivery?.ExecutionVersion != current.Record.Version ||
                    delivery.ObservationState != AgentExecutionDriveObservationState.Submitted ||
                    delivery.CurrentAdmissionId != exit.AdmissionId || delivery.CurrentActivationId != exit.ActivationId ||
                    // Existing mechanical mapping: a returned non-success Run has a Failed Job
                    // with no exception. Do not reinterpret this report as goal completion.
                    delivery.CurrentJob is not { Status: AgentRunJobStatus.Failed, Error: null, CompletedAtUtc: not null,
                        LeaseUntilUtc: null, NextAttemptAtUtc: null } ||
                    delivery.CurrentRunResult is not { IsCompleted: false, PendingApproval: null, PendingExternalInput: null,
                        GoalContinuity.StopReason: GoalContinuityStopReason.NeedHumanInput } ||
                    delivery.CurrentRunResult?.Checkpoint is not { } returned ||
                    ExecutionCheckpointIdentity.Compute(returned) != binding.CanonicalDigest)
                    return new(AgentExecutionStageHandoffDisposition.Unavailable, current.Record.Version,
                        Issues: ["stage_handoff.delivery_unsettled"]);
            }
            AgentExecutionSnapshot? refreshed = await store.GetAsync(scope, executionId, cancellationToken);
            if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(refreshed))
                return new(AgentExecutionStageHandoffDisposition.Conflict, current.Record.Version,
                    Issues: ["stage_handoff.authority_changed"]);
            return new(currentWait ? AgentExecutionStageHandoffDisposition.AwaitingConfirmation :
                AgentExecutionStageHandoffDisposition.Historical, current.Record.Version,
                exit.ExitReceiptId, binding.CanonicalDigest, report);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(AgentExecutionStageHandoffDisposition.Unavailable, Issues: ["stage_handoff.authority_unreadable"]);
        }
    }

    private static bool StageHandoffSourceMatches(AgentExecutionSnapshot current, RunExitReceipt exit,
        WorkflowCheckpoint checkpoint, ExecutionStageHandoffReport report)
    {
        ExecutionContinuationPlan? plan = current.Start?.Plan.AdmissionId == exit.AdmissionId ? current.Start.Plan :
            current.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == exit.AdmissionId) is { } operation &&
            AgentExecutionContinuationCoordinator.PayloadIsValid(current, operation) ? operation.Plan : null;
        return plan is not null && plan.RunId == exit.RunId && plan.ActivationId == exit.ActivationId &&
            exit.AgentExecutionId == current.Record.AgentExecutionId && exit.Classification == ExecutionExitClassification.Returned &&
            exit.CommittedExecutionVersion == exit.ExpectedExecutionVersion + 1 && exit.CommittedExecutionVersion <= current.Record.Version &&
            exit.AuthoritySeal.BlockingReferenceIds.Count == 0 && exit.AuthoritySeal.References.AssociationsComplete &&
            exit.CheckpointBinding?.PrimaryThreadId == current.Record.PrimaryThreadId &&
            exit.CheckpointBinding.SourceRunId == exit.RunId && exit.CheckpointBinding.ActivationId == exit.ActivationId &&
            exit.CheckpointBinding.VerificationBoundary == ExecutionVerificationBoundaryKind.Other &&
            checkpoint.Kind == WorkflowCheckpointKind.Completed && checkpoint.ApprovalId is null &&
            checkpoint.Metadata?.GetValueOrDefault("goalContinuityStopReason") == nameof(GoalContinuityStopReason.NeedHumanInput) &&
            checkpoint.Metadata.GetValueOrDefault(OrchestrationEventMetadataKeys.Reason) == "stage_handoff.awaiting_confirmation" &&
            report.Scope == current.Scope && report.AgentExecutionId == exit.AgentExecutionId && report.RunId == exit.RunId &&
            report.AdmissionId == exit.AdmissionId && report.ActivationId == exit.ActivationId &&
            report.CheckpointId == checkpoint.CheckpointId && report.SourceAssistantMessageId == checkpoint.LastAssistantMessageId &&
            report.ReportId == ExecutionStageHandoffIdentity.CreateReportId(report);
    }

    private async Task<bool> StageHandoffHistoryMatchesAsync(string threadId, ExecutionStageHandoffReport report,
        CancellationToken cancellationToken)
    {
        // Bounded read. Missing/pruned source history is unavailable evidence, never inferred publication.
        IReadOnlyList<MultimodalMessage> history = await ConversationStore.GetMessagesAsync(threadId, 1024, cancellationToken);
        MultimodalMessage? source = history.SingleOrDefault(m => m.MessageId == report.SourceAssistantMessageId);
        if (source?.Role != MessageRole.Assistant || source.ToolCalls is not { Count: 1 } calls ||
            calls[0].CallId != report.SourceToolCallId || !StageHandoffControlTool.IsControlCall(calls[0]) ||
            !StageHandoffControlTool.TryParse(calls[0], out string text, out string prompt) ||
            text != report.ReportText || prompt != report.ConfirmationPrompt ||
            history.Count(m => m.ToolCalls?.Any(c => c.CallId == report.SourceToolCallId) == true) != 1 ||
            history.Count(m => m.ToolCallId == report.SourceToolCallId) != 1) return false;
        int index = history.ToList().FindIndex(m => m.MessageId == report.SourceAssistantMessageId);
        return index >= 0 && index + 1 < history.Count &&
            StageHandoffControlTool.IsRecordedCompletion(history[index + 1], report);
    }
}
