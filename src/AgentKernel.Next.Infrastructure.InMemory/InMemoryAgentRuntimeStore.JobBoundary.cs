using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionJobBoundaryStore
{
    public Task<ExecutionAdmissionWriteResult> CommitBoundaryWithJobLeaseAsync(
        ExecutionBoundaryCommitRequest request, AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default) =>
        _agentExecutionStore.CommitWithJobLeaseAsync(request, lease, _runJobStore, cancellationToken);
}

public sealed partial class InMemoryAgentExecutionStore
{
    internal Task<ExecutionAdmissionWriteResult> CommitWithJobLeaseAsync(
        ExecutionBoundaryCommitRequest request, AgentRunJobLeaseIdentity lease,
        InMemoryAgentRunJobStore jobs, CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(request.Fence.Scope);
        cancellationToken.ThrowIfCancellationRequested();
        // Lock order is Execution -> Job, matching dispatch callbacks that can read Job authority.
        // ApplyBoundaryAsync below is synchronous and returns an already completed Task.
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.Fence.AgentExecutionId, out AgentExecutionSnapshot? current) ||
                current.Scope != request.Fence.Scope)
                return Task.FromResult(new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound));
            return jobs.WithBoundaryLeaseLock(lease.JobId, job =>
            {
                if (!current.ExitReceipts.Any(r => r.ExitReceiptId == request.ExitReceiptId) &&
                    !ExecutionJobBoundaryRules.Matches(current, request, lease, job))
                    return Task.FromResult(new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict));
                return ApplyBoundaryAsync(request.Fence, state => ExecutionBoundaryRules.Commit(state, request),
                    null, cancellationToken);
            });
        }
    }
}

public sealed partial class InMemoryAgentRunJobStore
{
    internal T WithBoundaryLeaseLock<T>(string jobId, Func<AgentRunJobDescriptor?, T> action)
    {
        lock (_gate)
        {
            _jobs.TryGetValue(jobId, out AgentRunJobDescriptor? job);
            return action(job);
        }
    }
}
