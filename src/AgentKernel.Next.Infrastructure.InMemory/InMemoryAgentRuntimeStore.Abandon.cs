using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

public sealed partial class InMemoryAgentRuntimeStore : IAgentExecutionAbandonStore
{
    public Task<AgentExecutionAbandonResult> TryAbandonAsync(AgentExecutionAbandonRequest request,
        CancellationToken cancellationToken = default) =>
        _agentExecutionStore.TryAbandonAsync(request, _runJobStore, cancellationToken);
}

public sealed partial class InMemoryAgentExecutionStore
{
    internal Task<AgentExecutionAbandonResult> TryAbandonAsync(AgentExecutionAbandonRequest request,
        InMemoryAgentRunJobStore jobs, CancellationToken cancellationToken)
    {
        AgentExecutionAbandonRules.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        // The original authority locks span both the proof and the terminal write.
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) ||
                current.Scope != request.Scope)
                return Task.FromResult(new AgentExecutionAbandonResult(AgentExecutionAbandonDisposition.NotFound, []));
            return jobs.WithAbandonLock(allJobs =>
            {
                AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
                    current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
                AgentRunJobDescriptor[] relevant = allJobs.Where(j =>
                    references.JobIds.Contains(j.JobId, StringComparer.Ordinal) ||
                    j.SessionId == current.Scope.SessionId && j.AgentId == current.Scope.AgentId &&
                    j.ThreadId == current.Record.PrimaryThreadId).ToArray();
                AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(Copy(current), request, relevant);
                if (result.Disposition == AgentExecutionAbandonDisposition.Abandoned)
                    _executions[request.AgentExecutionId] = Copy(result.Snapshot!);
                return Task.FromResult(result with { Snapshot = result.Snapshot is null ? null : Copy(result.Snapshot) });
            });
        }
    }
}

public sealed partial class InMemoryAgentRunJobStore
{
    internal T WithAbandonLock<T>(Func<IReadOnlyList<AgentRunJobDescriptor>, T> action)
    {
        lock (_gate) return action(_jobs.Values.ToArray());
    }
}
