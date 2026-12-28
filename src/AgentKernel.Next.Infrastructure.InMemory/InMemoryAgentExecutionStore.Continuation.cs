using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentExecutionStore : IAgentExecutionContinuationStore
{
    public Task<ExecutionContinuationWriteResult> TryBindContinuationAsync(ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) || current.Scope != request.Scope)
                return Task.FromResult(new ExecutionContinuationWriteResult(ExecutionContinuationWriteOutcome.NotFound));
            if (current.IterationBudget?.Policy.VerificationFeedbackPolicy is not null ||
                current.IterationBudget?.Policy.EvaluationAdvicePolicy is not null ||
                request.Payload.RunRequest?.Options?.ExecutionIterationBudget?.VerificationFeedbackPolicy is not null ||
                request.Payload.RunRequest?.Options?.ExecutionIterationBudget?.EvaluationAdvicePolicy is not null ||
                request.Intent == ExecutionContinuationIntent.VerificationFeedback)
                return Task.FromResult(new ExecutionContinuationWriteResult(ExecutionContinuationWriteOutcome.Conflict, Snapshot: Copy(current)));
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return Task.FromResult(new ExecutionContinuationWriteResult(ExecutionContinuationWriteOutcome.Conflict, Snapshot: Copy(current)));
            ExecutionContinuationWriteResult result = ExecutionContinuationRules.Bind(Copy(current), request);
            if (result.Outcome == ExecutionContinuationWriteOutcome.Bound) _executions[request.AgentExecutionId] = Copy(result.Snapshot!);
            return Task.FromResult(result with { Snapshot = result.Snapshot is null ? null : Copy(result.Snapshot) });
        }
    }
    public async Task<ExecutionContinuationRecord?> GetContinuationAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await GetAsync(scope, agentExecutionId, cancellationToken))?.Continuations.SingleOrDefault(r => r.RequestId == requestId);
}
