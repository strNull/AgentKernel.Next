using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore : IAgentExecutionJobBoundaryStore
{
    public async Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<AgentExecutionSnapshot>(connection,
                "SELECT json FROM agent_executions WHERE session_id = $session_id AND agent_id = $agent_id AND primary_thread_id = $thread_id AND is_terminal = 0",
                command => { Add(command, "$session_id", scope.SessionId); Add(command, "$agent_id", scope.AgentId); Add(command, "$thread_id", threadId); }, cancellationToken);
        }
        finally { _gate.Release(); }
    }
    public Task<ExecutionAdmissionWriteResult> BeginHandoffAsync(ExecutionHandoffBeginRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Begin(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> CommitBoundaryAsync(ExecutionBoundaryCommitRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Commit(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> CommitBoundaryWithJobLeaseAsync(ExecutionBoundaryCommitRequest request,
        AgentRunJobLeaseIdentity lease, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Commit(current, request), null,
            cancellationToken, request, lease);

    public Task<ExecutionAdmissionWriteResult> AcceptHandoffAsync(ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Accept(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> SettleWorkAsync(ExecutionWorkSettleRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Settle(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> RegisterAuthorityReferencesAsync(ExecutionAuthorityRegistrationRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Register(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> TryDispatchWorkAsync(ExecutionWorkDispatchRequest request, Action dispatch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        return ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Dispatch(current, request), dispatch, cancellationToken);
    }

    private async Task<ExecutionAdmissionWriteResult> ApplyBoundaryAsync(ExecutionBoundaryFence fence,
        Func<AgentExecutionSnapshot, ExecutionAdmissionWriteResult> transition, Action? dispatch, CancellationToken cancellationToken,
        ExecutionBoundaryCommitRequest? managedCommit = null, AgentRunJobLeaseIdentity? lease = null)
    {
        AgentExecutionStoreRules.ValidateScope(fence.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            ExecutionAdmissionWriteResult result;
            await using (SqliteTransaction transaction = connection.BeginTransaction(deferred: false))
            {
                AgentExecutionSnapshot? current = await ReadExecutionAsync(connection, transaction, fence.AgentExecutionId, fence.Scope, cancellationToken);
                if (current is null) return new(ExecutionAdmissionWriteOutcome.NotFound);
                if (lease is not null && !current.ExitReceipts.Any(r => r.ExitReceiptId == managedCommit!.ExitReceiptId))
                {
                    // The same write transaction serializes original Job takeover and Execution CAS.
                    AgentRunJobDescriptor? job = await ReadSingleJsonAsync<AgentRunJobDescriptor>(connection,
                        "SELECT json FROM run_jobs WHERE job_id = $job_id",
                        command => { command.Transaction = transaction; Add(command, "$job_id", lease.JobId); }, cancellationToken);
                    if (!ExecutionJobBoundaryRules.Matches(current, managedCommit!, lease, job))
                        return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
                }
                result = transition(current);
                if (result.Outcome != ExecutionAdmissionWriteOutcome.Updated) return result;
                AgentExecutionReferences references = ExecutionBoundaryRules.Union(result.Snapshot!.References, result.Claim!.Boundary!.RuntimeReferences);
                if (await HasAuthorityReferenceConflictAsync(connection, transaction, fence.AgentExecutionId, references, cancellationToken))
                    return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
                if (await PersistAdmissionCasAsync(connection, transaction, result.Snapshot!, current.Record.Version, cancellationToken) != 1)
                    return new(ExecutionAdmissionWriteOutcome.Conflict);
                await transaction.CommitAsync(cancellationToken);
            }
            if (dispatch is not null)
            {
                // Registration must survive process death before dispatch. Reacquire a write
                // transaction and revalidate: a BeginHandoff in the commit gap wins safely.
                await using SqliteTransaction dispatchFence = connection.BeginTransaction(deferred: false);
                AgentExecutionSnapshot? observed = await ReadExecutionAsync(connection, dispatchFence, fence.AgentExecutionId, fence.Scope, cancellationToken);
                if (observed is null || !ExecutionBoundaryRules.Matches(observed, fence) ||
                    observed.Record.Version != result.Snapshot!.Record.Version ||
                    observed.Admission!.Phase != ExecutionAdmissionPhase.Activated ||
                    observed.Admission.Boundary?.HandoffIntent is not null)
                    return new(ExecutionAdmissionWriteOutcome.Conflict, observed?.Admission, observed);
                dispatch();
                await dispatchFence.CommitAsync(cancellationToken);
            }
            return result;
        }
        finally { _gate.Release(); }
    }
}
