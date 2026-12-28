namespace AgentKernel.Next.Abstractions;

/// <summary>Optional joint persistence operation over the original Job and Execution authorities.
/// Implementations serialize the exact lease check with Job takeover and the boundary CAS.
/// This is not a new lease, receipt authority, or permission to dispatch.</summary>
public interface IAgentExecutionJobBoundaryStore : IAgentExecutionBoundaryStore, IAgentRunJobStore
{
    Task<ExecutionAdmissionWriteResult> CommitBoundaryWithJobLeaseAsync(
        ExecutionBoundaryCommitRequest request, AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default);
}

/// <summary>Shared identity checks; callers must hold both original authorities' mutation locks.</summary>
public static class ExecutionJobBoundaryRules
{
    public static bool Matches(AgentExecutionSnapshot execution, ExecutionBoundaryCommitRequest request,
        AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor? job)
    {
        ExecutionActivationEntryReceipt? entry = execution.Admission?.EntryReceipt;
        return job is not null && job.Status == AgentRunJobStatus.Running &&
            job.JobId == lease.JobId && job.OwnerId == lease.OwnerId && job.Attempt == lease.Attempt &&
            job.LeaseUntilUtc is { } deadline && deadline > DateTimeOffset.UtcNow &&
            job.SessionId == request.Fence.Scope.SessionId && job.AgentId == request.Fence.Scope.AgentId &&
            job.ThreadId == execution.Record.PrimaryThreadId &&
            entry?.DeliveryKind == ExecutionActivationDeliveryKind.Job && entry.DeliveryId == lease.JobId &&
            ExecutionBoundaryRules.Matches(execution, request.Fence) &&
            request.AuthoritySeal.References.JobIds.Contains(lease.JobId, StringComparer.Ordinal);
    }
}
