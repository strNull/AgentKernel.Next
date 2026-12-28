using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentExecutionStore : IAgentExecutionIterationBudgetStore
{
    public ExecutionBudgetStoreDescriptor BudgetStoreDescriptor { get; } = new(
        "memory:" + Guid.NewGuid().ToString("N"), ExecutionIterationBudgetRules.StoreProtocol);

    public Task<ExecutionBudgetExecutionPage> ListOptedInExecutionsAsync(
        ExecutionBudgetExecutionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        AgentExecutionStoreRules.ValidateScope(query.Scope);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Take, 1000);
        if (query.AfterExecutionId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(query.AfterExecutionId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            AgentExecutionSnapshot[] scanned = _executions.Values
                .Where(snapshot => snapshot.Scope == query.Scope &&
                    (query.AfterExecutionId is null ||
                     StringComparer.Ordinal.Compare(snapshot.Record.AgentExecutionId, query.AfterExecutionId) > 0))
                .OrderBy(snapshot => snapshot.Record.AgentExecutionId, StringComparer.Ordinal)
                .Take(query.Take + 1).ToArray();
            List<string> optedIn = new();
            foreach (AgentExecutionSnapshot snapshot in scanned.Take(query.Take))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ExecutionIterationBudgetRules.ValidateSnapshot(snapshot))
                    throw new InvalidDataException("Execution budget discovery found invalid durable state.");
                if (snapshot.IterationBudget is not null)
                    optedIn.Add(snapshot.Record.AgentExecutionId);
            }
            return Task.FromResult(new ExecutionBudgetExecutionPage(optedIn,
                scanned.Length > query.Take ? scanned[query.Take - 1].Record.AgentExecutionId : null));
        }
    }
}
