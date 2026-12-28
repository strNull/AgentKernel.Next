using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public enum AgentExecutionExternalInputDisposition
{
    Pending, Accepted, Unavailable, Conflict, NeedReconciliation
}

/// <summary>Read-only original input authority. Pending is a current observation, never a dispatch permit.</summary>
public sealed record AgentExecutionExternalInputQueryResult(
    AgentExecutionExternalInputDisposition Disposition,
    long? ExecutionVersion = null,
    string? PredecessorExitReceiptId = null,
    ManagedExternalInputRecord? Input = null,
    IReadOnlyList<string>? Issues = null);

public sealed partial class AgentKernel
{
    /// <summary>Reads an exact managed request, or the current accepted input wait when requestId is omitted.
    /// This method never accepts input, creates a Job, or resumes execution.</summary>
    public async Task<AgentExecutionExternalInputQueryResult> GetAgentExecutionExternalInputAsync(
        AgentExecutionScope scope, string executionId, string? requestId = null,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (AgentExecutionStore is not IAgentExecutionExternalInputStore store ||
            !ReferenceEquals(store, AgentExecutionJobStore) || !ReferenceEquals(store, AgentExecutionAuthorityToolStore) ||
            !ReferenceEquals(store, ThreadStateStore) || !ReferenceEquals(store, ConversationStore) ||
            !ReferenceEquals(store, ApprovalStore) || ExecutionBoundaryCoordinator is null)
            return new(AgentExecutionExternalInputDisposition.Unavailable, Issues: ["external_input.store_unavailable"]);
        try
        {
            AgentExecutionSnapshot? current = await store.GetAsync(scope, executionId, cancellationToken);
            if (current is null || current.Scope != scope || current.Record.AgentExecutionId != executionId ||
                current.ManagedExternalInputs?.Policy != ManagedExternalInputPolicy.TextV1 ||
                !ManagedExternalInputRules.ValidateState(current))
                return new(AgentExecutionExternalInputDisposition.Unavailable, Issues: ["external_input.execution_unavailable"]);
            string? id = requestId ?? (current.AcceptedExitReceipt?.ControlReference is
                { Kind: ExecutionControlReferenceKind.ExternalInput } control ? control.Id : null);
            ManagedExternalInputRecord? input = current.ManagedExternalInputs.Requests.SingleOrDefault(
                item => item.Request.RequestId == id);
            if (input is null)
                return new(AgentExecutionExternalInputDisposition.Unavailable, current.Record.Version,
                    Issues: ["external_input.request_unavailable"]);
            if (!AgentExecutionContinuationCoordinator.ExternalInputSourceIsValid(current, input))
                return new(AgentExecutionExternalInputDisposition.Conflict, current.Record.Version,
                    Issues: ["external_input.source_unverified"]);
            if (input.Response is not null)
            {
                ExecutionContinuationRecord? owner = current.Continuations.SingleOrDefault(
                    c => c.RequestId == input.Response.ContinuationRequestId);
                if (owner is null || !AgentExecutionContinuationCoordinator.PayloadIsValid(current, owner))
                    return new(AgentExecutionExternalInputDisposition.Conflict, current.Record.Version,
                        Issues: ["external_input.response_unverified"]);
                return new(AgentExecutionExternalInputDisposition.Accepted, current.Record.Version,
                    owner.PredecessorExitReceiptId,
                    input);
            }
            RunExitReceipt? exit = current.AcceptedExitReceipt;
            if (current.Record.LifecycleState != AgentExecutionLifecycleState.WaitingForHumanInput ||
                current.Admission?.Phase != ExecutionAdmissionPhase.Yielded ||
                exit?.Classification != ExecutionExitClassification.WaitingForHumanInput ||
                exit.ControlReference != new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, id!) ||
                exit.CheckpointBinding?.CanonicalDigest != input.CheckpointDigest ||
                !await ExecutionBoundaryCoordinator.VerifyAcceptedCheckpointAsync(current, cancellationToken))
                return new(AgentExecutionExternalInputDisposition.Conflict, current.Record.Version,
                    exit?.ExitReceiptId, Issues: ["external_input.wait_unverified"]);
            var authority = await new ExecutionBoundaryAuthorityReader(
                AgentExecutionJobStore, ApprovalStore, AgentExecutionAuthorityToolStore)
                .InspectAsync(current, current.References, null, true, cancellationToken);
            if (!authority.IsSafe)
                return new(AgentExecutionExternalInputDisposition.NeedReconciliation, current.Record.Version,
                    exit.ExitReceiptId, input, authority.Issues);
            AgentExecutionSnapshot? refreshed = await store.GetAsync(scope, executionId, cancellationToken);
            if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(refreshed))
                return new(AgentExecutionExternalInputDisposition.Conflict, current.Record.Version,
                    Issues: ["external_input.authority_changed"]);
            return new(AgentExecutionExternalInputDisposition.Pending, current.Record.Version, exit.ExitReceiptId, input);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && exception is not ArgumentException)
        {
            return new(AgentExecutionExternalInputDisposition.Unavailable, Issues: ["external_input.authority_unreadable"]);
        }
    }
}
