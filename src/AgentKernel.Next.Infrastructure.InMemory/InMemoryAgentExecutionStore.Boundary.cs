using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentExecutionStore : IAgentExecutionBoundaryStore
{
    public Task<AgentExecutionSnapshot?> FindExecutionByThreadAsync(AgentExecutionScope scope, string threadId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            AgentExecutionSnapshot? found = _executions.Values.SingleOrDefault(s => s.Scope == scope && s.Record.PrimaryThreadId == threadId && !AgentExecutionStoreRules.IsTerminal(s.Record.LifecycleState));
            return Task.FromResult(found is null ? null : Copy(found));
        }
    }
    public Task<ExecutionAdmissionWriteResult> BeginHandoffAsync(ExecutionHandoffBeginRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Begin(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> CommitBoundaryAsync(ExecutionBoundaryCommitRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Commit(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> AcceptHandoffAsync(ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Accept(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> SettleWorkAsync(ExecutionWorkSettleRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Settle(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> RegisterAuthorityReferencesAsync(ExecutionAuthorityRegistrationRequest request, CancellationToken cancellationToken = default) =>
        ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Register(current, request), null, cancellationToken);

    public Task<ExecutionAdmissionWriteResult> TryDispatchWorkAsync(ExecutionWorkDispatchRequest request, Action dispatch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        return ApplyBoundaryAsync(request.Fence, current => ExecutionBoundaryRules.Dispatch(current, request), dispatch, cancellationToken);
    }

    private Task<ExecutionAdmissionWriteResult> ApplyBoundaryAsync(ExecutionBoundaryFence fence,
        Func<AgentExecutionSnapshot, ExecutionAdmissionWriteResult> transition, Action? dispatch, CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(fence.Scope);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(fence.AgentExecutionId, out AgentExecutionSnapshot? current) || current.Scope != fence.Scope)
                return Task.FromResult(new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound));
            ExecutionAdmissionWriteResult result = transition(Copy(current));
            if (result.Outcome == ExecutionAdmissionWriteOutcome.Updated)
            {
                AgentExecutionReferences references = ExecutionBoundaryRules.Union(result.Snapshot!.References, result.Claim!.Boundary!.RuntimeReferences);
                if (_executions.Values.Any(other => other.Record.AgentExecutionId != fence.AgentExecutionId && HasAuthorityReferenceCollision(references, ExecutionBoundaryRules.Union(other.References, other.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty))))
                    return Task.FromResult(new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, Copy(current)));
                _executions[fence.AgentExecutionId] = Copy(result.Snapshot!);
                // A callback exception deliberately leaves the durable work InFlight.
                dispatch?.Invoke();
            }
            return Task.FromResult(result);
        }
    }
}
