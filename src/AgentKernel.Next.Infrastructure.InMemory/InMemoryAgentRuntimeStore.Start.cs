using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionStartStore
{
    public Task<ExecutionStartWriteResult> TryBindStartAsync(ExecutionStartBindRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.TryBindStartAsync(request, cancellationToken);
    public Task<ExecutionStartRecord?> GetStartAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.GetStartAsync(scope, agentExecutionId, requestId, cancellationToken);
}
