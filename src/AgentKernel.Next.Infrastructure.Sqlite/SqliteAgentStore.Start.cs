using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore : IAgentExecutionStartStore
{
    public async Task<ExecutionStartWriteResult> TryBindStartAsync(ExecutionStartBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null) return new(ExecutionStartWriteOutcome.NotFound);
            if (request.Payload.RunRequest?.Options?.ManagedExternalInput is not null)
                return new(ExecutionStartWriteOutcome.Conflict, current.Start, current);
            if (request.Payload.RunRequest?.Options?.ExecutionIterationBudget is { } policy &&
                (policy.VerificationFeedbackPolicy is not null || policy.EvaluationAdvicePolicy is not null))
                return new(ExecutionStartWriteOutcome.Conflict, current.Start, current);
            if (request.BudgetBinding is { } binding && binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return new(ExecutionStartWriteOutcome.Conflict, current.Start, current);
            ExecutionStartWriteResult result = ExecutionStartRules.Bind(current, request);
            if (result.Outcome != ExecutionStartWriteOutcome.Bound) return result;
            if (await PersistAdmissionCasAsync(connection, transaction, result.Snapshot!, current.Record.Version, cancellationToken) != 1)
                return new(ExecutionStartWriteOutcome.Conflict);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally { _gate.Release(); }
    }
    public async Task<ExecutionStartRecord?> GetStartAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        (await ((IAgentExecutionStore)this).GetAsync(scope, agentExecutionId, cancellationToken))?.Start is { } start && start.RequestId == requestId ? start : null;
}
