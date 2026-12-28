using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentExecutionStore : IAgentExecutionStartStore
{
    public Task<ExecutionStartWriteResult> TryBindStartAsync(ExecutionStartBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) || current.Scope != request.Scope)
                return Task.FromResult(new ExecutionStartWriteResult(ExecutionStartWriteOutcome.NotFound));
            if (request.Payload.RunRequest?.Options?.ManagedExternalInput is not null)
                return Task.FromResult(new ExecutionStartWriteResult(ExecutionStartWriteOutcome.Conflict, current.Start, Copy(current)));
            if (request.Payload.RunRequest?.Options?.ExecutionIterationBudget is { } policy &&
                (policy.VerificationFeedbackPolicy is not null || policy.EvaluationAdvicePolicy is not null))
                return Task.FromResult(new ExecutionStartWriteResult(ExecutionStartWriteOutcome.Conflict, current.Start, Copy(current)));
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return Task.FromResult(new ExecutionStartWriteResult(ExecutionStartWriteOutcome.Conflict, current.Start, Copy(current)));
            ExecutionStartWriteResult result = ExecutionStartRules.Bind(Copy(current), request);
            if (result.Outcome == ExecutionStartWriteOutcome.Bound) _executions[request.AgentExecutionId] = Copy(result.Snapshot!);
            return Task.FromResult(result with { Snapshot = result.Snapshot is null ? null : Copy(result.Snapshot) });
        }
    }
    public async Task<ExecutionStartRecord?> GetStartAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await GetAsync(scope, agentExecutionId, cancellationToken))?.Start is { } start && start.RequestId == requestId ? start : null;
}
