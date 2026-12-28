using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionBoundaryStore
{
    public Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.FindExecutionByThreadAsync(scope, threadId, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> BeginHandoffAsync(ExecutionHandoffBeginRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.BeginHandoffAsync(request, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> CommitBoundaryAsync(ExecutionBoundaryCommitRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.CommitBoundaryAsync(request, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> AcceptHandoffAsync(ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.AcceptHandoffAsync(request, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> SettleWorkAsync(ExecutionWorkSettleRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.SettleWorkAsync(request, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> RegisterAuthorityReferencesAsync(ExecutionAuthorityRegistrationRequest request, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.RegisterAuthorityReferencesAsync(request, cancellationToken);
    public Task<ExecutionAdmissionWriteResult> TryDispatchWorkAsync(ExecutionWorkDispatchRequest request, Action dispatch, CancellationToken cancellationToken = default) =>
        _agentExecutionStore.TryDispatchWorkAsync(request, dispatch, cancellationToken);
}
