using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionStartStore
{
    public async Task<ExecutionStartWriteResult> TryBindStartAsync(ExecutionStartBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (current is null || current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId) return new(ExecutionStartWriteOutcome.NotFound);
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return new(ExecutionStartWriteOutcome.Conflict, current.Start, current);
            ExecutionStartWriteResult result = ExecutionStartRules.Bind(current, request);
            if (result.Outcome == ExecutionStartWriteOutcome.Bound) await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
            return result;
        }
        finally { _gate.Release(); }
    }
    public async Task<ExecutionStartRecord?> GetStartAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await ((IAgentExecutionStore)this).GetAsync(scope, agentExecutionId, cancellationToken))?.Start is { } start && start.RequestId == requestId ? start : null;
}
