using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionContinuationStore
{
    public async Task<ExecutionContinuationWriteResult> TryBindContinuationAsync(ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (current is null || current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId) return new(ExecutionContinuationWriteOutcome.NotFound);
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            ExecutionContinuationWriteResult result = ExecutionContinuationRules.Bind(current, request);
            if (result.Outcome == ExecutionContinuationWriteOutcome.Bound) await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
            return result;
        }
        finally { _gate.Release(); }
    }
    public async Task<ExecutionContinuationRecord?> GetContinuationAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await ((IAgentExecutionStore)this).GetAsync(scope, agentExecutionId, cancellationToken))?.Continuations.SingleOrDefault(r => r.RequestId == requestId);
}
