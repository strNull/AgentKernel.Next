using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionJobBoundaryStore
{
    public async Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            foreach (string path in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
            {
                AgentExecutionSnapshot? found = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
                if (found is not null && found.Scope == scope && found.Record.PrimaryThreadId == threadId && !AgentExecutionStoreRules.IsTerminal(found.Record.LifecycleState)) return found;
            }
            return null;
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
        ApplyBoundaryAsync(request.Fence, current =>
        {
            ExecutionAdmissionWriteResult result = ExecutionBoundaryRules.Accept(current, request);
            // Managed input consumption and acceptance must be one joint durable
            // write. This generic entry point can only read its existing receipt.
            return current.ManagedExternalInputs is not null &&
                current.Admission?.Boundary?.ExitReceipt?.Classification == ExecutionExitClassification.WaitingForHumanInput &&
                result.Outcome == ExecutionAdmissionWriteOutcome.Updated
                ? new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current) : result;
        }, null, cancellationToken);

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
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            // Fixed cross-process order: Execution aggregate lock, then original Job lock.
            // Both remain held through the atomic Execution replacement; Job takeover cannot interleave.
            await using FileStream? jobLock = lease is null ? null : await AcquireRunJobLockAsync(lease.JobId, cancellationToken);
            ExecutionAdmissionWriteResult result;
            await using (FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken))
            {
                string path = AgentExecutionPath(fence.AgentExecutionId);
                AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
                if (current is null || current.Scope != fence.Scope || current.Record.AgentExecutionId != fence.AgentExecutionId)
                    return new(ExecutionAdmissionWriteOutcome.NotFound);
                if (lease is not null && !current.ExitReceipts.Any(r => r.ExitReceiptId == managedCommit!.ExitReceiptId))
                {
                    AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(RunJobPath(lease.JobId), cancellationToken);
                    if (!ExecutionJobBoundaryRules.Matches(current, managedCommit!, lease, job))
                        return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
                }
                result = transition(current);
                if (result.Outcome == ExecutionAdmissionWriteOutcome.Updated)
                {
                    AgentExecutionReferences references = ExecutionBoundaryRules.Union(result.Snapshot!.References, result.Claim!.Boundary!.RuntimeReferences);
                    foreach (string candidatePath in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
                    {
                        AgentExecutionSnapshot? other = await ReadJsonAsync<AgentExecutionSnapshot>(candidatePath, cancellationToken);
                        if (other is not null && other.Record.AgentExecutionId != fence.AgentExecutionId && HasOverlappingAuthorityReferences(references, ExecutionBoundaryRules.Union(other.References, other.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty)))
                            return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
                    }
                    await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
                }
            }
            if (result.Outcome == ExecutionAdmissionWriteOutcome.Updated)
            {
                // Keep the original cross-process dispatch fence, but do not let a
                // model/tool synchronous prefix hold the root-wide closure guard.
                dispatch?.Invoke();
            }
            return result;
        }
        finally { _gate.Release(); }
    }
}
