using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore : IAgentExecutionContinuationStore
{
    public async Task<ExecutionContinuationWriteResult> TryBindContinuationAsync(ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null) return new(ExecutionContinuationWriteOutcome.NotFound);
            if (current.IterationBudget?.Policy.VerificationFeedbackPolicy is not null ||
                current.IterationBudget?.Policy.EvaluationAdvicePolicy is not null ||
                request.Payload.RunRequest?.Options?.ExecutionIterationBudget?.VerificationFeedbackPolicy is not null ||
                request.Payload.RunRequest?.Options?.ExecutionIterationBudget?.EvaluationAdvicePolicy is not null ||
                request.Intent == ExecutionContinuationIntent.VerificationFeedback)
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            ExecutionContinuationWriteResult result = ExecutionContinuationRules.Bind(current, request);
            if (result.Outcome != ExecutionContinuationWriteOutcome.Bound) return result;
            if (await PersistAdmissionCasAsync(connection, transaction, result.Snapshot!, current.Record.Version, cancellationToken) != 1)
                return new(ExecutionContinuationWriteOutcome.Conflict);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally { _gate.Release(); }
    }
    public async Task<ExecutionContinuationRecord?> GetContinuationAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await ((IAgentExecutionStore)this).GetAsync(scope, agentExecutionId, cancellationToken))?.Continuations.SingleOrDefault(r => r.RequestId == requestId);
}
