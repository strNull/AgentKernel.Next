using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    /// <summary>Accepts an immutable trusted Host verdict only when the original authority domain
    /// can close this exact managed execution. Never starts, resumes, stops or dispatches work.</summary>
    public async Task<AgentExecutionTerminalizationResult> TerminalizeAgentExecutionAsync(
        AgentExecutionTerminalizationRequest request, CancellationToken cancellationToken = default)
    {
        if (ExecutionTerminalizationValidator.ValidateIdentity(request) is { } invalid) return invalid;
        if (AgentExecutionStore is not IAgentExecutionTerminalizationStore store ||
            !ReferenceEquals(store, AgentExecutionJobStore) || !ReferenceEquals(store, ApprovalStore) ||
            !ReferenceEquals(store, AgentExecutionAuthorityToolStore) || !ReferenceEquals(store, ThreadStateStore))
            return new(AgentExecutionTerminalizationDisposition.Unknown, ["terminalization.joint_authority_unavailable"]);
        try
        {
            // The backend owns the shared mutation boundary and calls the internal validator.
            // Separate preliminary reads would not authorize a later commit.
            return await store.TryTerminalizeAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The write may already have committed. Diagnose/retry the original identity.
            return new(AgentExecutionTerminalizationDisposition.Unknown, ["terminalization.authority_unreadable"]);
        }
    }

    /// <summary>Reads only the durable terminal receipt. It does not rerun Host verification,
    /// execute tools, or infer a request's success from the lifecycle alone.</summary>
    public async Task<AgentExecutionTerminalizationResult> DiagnoseAgentExecutionTerminalizationAsync(
        AgentExecutionScope scope, string executionId, string requestId, CancellationToken cancellationToken = default)
    {
        if (!ExecutionTerminalizationValidator.IsIdentity(scope?.SessionId) ||
            !ExecutionTerminalizationValidator.IsIdentity(scope?.AgentId) ||
            !ExecutionTerminalizationValidator.IsIdentity(executionId) ||
            !ExecutionTerminalizationValidator.IsIdentity(requestId))
            return new(AgentExecutionTerminalizationDisposition.Conflict, ["terminalization.identity_invalid"]);
        if (AgentExecutionStore is null)
            return new(AgentExecutionTerminalizationDisposition.Unknown, ["terminalization.store_unavailable"]);
        try
        {
            AgentExecutionSnapshot? current = await AgentExecutionStore.GetAsync(scope!, executionId, cancellationToken);
            if (current is null || current.Scope != scope || current.Record.AgentExecutionId != executionId)
                return new(AgentExecutionTerminalizationDisposition.NotFound, []);
            if (current.Terminalization is not { } record || record.Request.RequestId != requestId)
                return new(AgentExecutionTerminalizationDisposition.NotFound, [], current);
            AgentExecutionTerminalizationResult? result = ExecutionTerminalizationValidator.EvaluateExisting(current, record.Request);
            return result?.Disposition == AgentExecutionTerminalizationDisposition.Idempotent
                ? result with { Disposition = AgentExecutionTerminalizationDisposition.Committed }
                : new(AgentExecutionTerminalizationDisposition.Unknown, ["terminalization.record_inconsistent"], current);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(AgentExecutionTerminalizationDisposition.Unknown, ["terminalization.authority_unreadable"]);
        }
    }
}
