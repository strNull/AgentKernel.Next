using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionIterationBudgetStore
{
    public ExecutionBudgetStoreDescriptor BudgetStoreDescriptor => _agentExecutionStore.BudgetStoreDescriptor;

    public Task<ExecutionBudgetExecutionPage> ListOptedInExecutionsAsync(
        ExecutionBudgetExecutionQuery query, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.ListOptedInExecutionsAsync(query, cancellationToken);
}
