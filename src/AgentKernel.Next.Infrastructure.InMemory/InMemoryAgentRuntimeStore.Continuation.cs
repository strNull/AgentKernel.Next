using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionContinuationStore
{
    public Task<ExecutionContinuationWriteResult> TryBindContinuationAsync(ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.TryBindContinuationAsync(request, cancellationToken);
    public Task<ExecutionContinuationRecord?> GetContinuationAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.GetContinuationAsync(scope, agentExecutionId, requestId, cancellationToken);
}
