using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record ExecutionBoundaryAuthorityInspection(
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> PendingApprovals,
    IReadOnlyList<string> UnsettledTools,
    IReadOnlyList<string> UnsettledJobs)
{
    public bool IsSafe => Issues.Count == 0;
}

/// <summary>Reads original authorities. No copied effect, approval, or job state is persisted.</summary>
internal sealed class ExecutionBoundaryAuthorityReader(
    IAgentRunJobStore? jobs,
    IApprovalStore approvals,
    IToolExecutionStateStore? tools)
{
    private const int QueryLimit = 1000;

    public async Task<ExecutionBoundaryAuthorityInspection> InspectAsync(
        AgentExecutionSnapshot snapshot,
        AgentExecutionReferences references,
        string? allowedPendingApproval,
        bool allowDecidedContinuation,
        CancellationToken cancellationToken,
        AgentRunJobLeaseIdentity? exitingLease = null)
    {
        List<string> issues = [];
        List<string> pendingApprovals = [];
        List<string> unsettledTools = [];
        List<string> unsettledJobs = [];
        HashSet<string> settledDenials = new(StringComparer.Ordinal);
        AgentExecutionScope scope = snapshot.Scope;
        string threadId = snapshot.Record.PrimaryThreadId;
        if (!references.AssociationsComplete) issues.Add("boundary.associations_unsealed");
        if (references.EvidenceIds.Count > 0) issues.Add("evidence.reader_unavailable");

        try
        {
            if (tools is null)
            {
                // An unavailable reader cannot prove that a managed runtime's effects settled.
                issues.Add("tool.store_unavailable");
            }
            else
            {
                IReadOnlyList<ToolExecutionState> observed = await tools.QueryToolExecutionStatesAsync(
                    new(scope.SessionId, threadId, scope.AgentId, Take: QueryLimit), cancellationToken);
                if (observed.Count >= QueryLimit) issues.Add("tool.query_incomplete");
                foreach (ToolExecutionState tool in observed)
                    if (!references.ToolExecutionIds.Contains(tool.ExecutionId, StringComparer.Ordinal))
                        issues.Add("tool.association_missing");
                foreach (string id in references.ToolExecutionIds)
                {
                    ToolExecutionState? tool = await tools.GetToolExecutionStateAsync(id, cancellationToken);
                    if (tool is null) { issues.Add("tool.unavailable"); continue; }
                    if (tool.Preparation.SessionId != scope.SessionId ||
                        tool.Preparation.AgentId != scope.AgentId || tool.Preparation.ThreadId != threadId ||
                        !references.RunIds.Contains(tool.Preparation.RunId, StringComparer.Ordinal))
                        issues.Add("tool.scope_mismatch");
                    if (tool.EffectKnowledge == ToolEffectKnowledge.Unknown ||
                        !ToolExecutionStateRules.IsCoherentTerminal(tool))
                    {
                        unsettledTools.Add(id);
                        issues.Add("tool.effect_unsettled");
                    }
                }
            }

            IReadOnlyList<ApprovalRequest> observedApprovals = await approvals.QueryAsync(
                new(scope.SessionId, threadId, scope.AgentId, Take: QueryLimit), cancellationToken);
            if (observedApprovals.Count >= QueryLimit) issues.Add("approval.query_incomplete");
            foreach (ApprovalRequest approval in observedApprovals)
                if (!references.ApprovalIds.Contains(approval.ApprovalId, StringComparer.Ordinal))
                    issues.Add("approval.association_missing");
            foreach (string id in references.ApprovalIds)
            {
                ApprovalRequest? approval = await approvals.GetAsync(id, cancellationToken);
                if (approval is null) { issues.Add("approval.unavailable"); continue; }
                if (approval.Session.SessionId != scope.SessionId || approval.Thread.AgentId != scope.AgentId ||
                    approval.Thread.ThreadId != threadId)
                    issues.Add("approval.scope_mismatch");
                ApprovalResolution? resolution = await approvals.GetResolutionAsync(id, cancellationToken);
                ApprovalContinuation? continuation = await approvals.GetContinuationAsync(id, cancellationToken);
                if (AgentExecutionDeniedApprovalProvenance.HasSettled(snapshot, id, resolution,
                    allowCurrentRuntime: exitingLease is not null)) settledDenials.Add(id);
                if (resolution is null)
                {
                    pendingApprovals.Add(id);
                    if (id != allowedPendingApproval) issues.Add("approval.pending");
                }
                // Rejection/cancellation never claims continuation or executes the
                // original Tool. Require its decision AND exact managed completion provenance.
                else if (continuation is null && !settledDenials.Contains(id) &&
                         !(allowDecidedContinuation && id == allowedPendingApproval))
                    issues.Add("approval.continuation_unsettled");
                if (continuation?.State == ApprovalContinuationState.Claimed)
                    issues.Add("approval.continuation_in_flight");
            }

            if (jobs is null)
            {
                if (references.JobIds.Count > 0 ||
                    snapshot.Admission?.EntryReceipt?.DeliveryKind == ExecutionActivationDeliveryKind.Job)
                    issues.Add("job.store_unavailable");
            }
            else
            {
                IReadOnlyList<AgentRunJobDescriptor> observedJobs = await jobs.QueryAsync(
                    new(scope.SessionId, threadId, scope.AgentId, Take: QueryLimit), cancellationToken);
                if (observedJobs.Count >= QueryLimit) issues.Add("job.query_incomplete");
                foreach (AgentRunJobDescriptor job in observedJobs)
                    if (!references.JobIds.Contains(job.JobId, StringComparer.Ordinal))
                        issues.Add("job.association_missing");
                foreach (string id in references.JobIds)
                {
                    AgentRunJobDescriptor? job = await jobs.GetAsync(id, cancellationToken);
                    if (job is null) { issues.Add("job.unavailable"); continue; }
                    if (job.SessionId != scope.SessionId || job.ThreadId != threadId || job.AgentId != scope.AgentId)
                        issues.Add("job.scope_mismatch");
                    if (job.Status == AgentRunJobStatus.WaitingForApproval)
                    {
                        AgentRunResult? result = await jobs.GetResultAsync(id, cancellationToken);
                        string? priorApproval = result?.PendingApproval?.ApprovalId;
                        bool applied = priorApproval is not null &&
                            references.ApprovalIds.Contains(priorApproval, StringComparer.Ordinal) &&
                            (await approvals.GetContinuationAsync(priorApproval, cancellationToken))?.State == ApprovalContinuationState.Applied;
                        bool denied = priorApproval is not null && settledDenials.Contains(priorApproval);
                        if (!applied && !denied && (allowedPendingApproval is null || priorApproval != allowedPendingApproval))
                        {
                            unsettledJobs.Add(id);
                            issues.Add("job.waiting_authority_mismatch");
                        }
                    }
                    else if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
                    {
                        if (!await ManagedExternalInputAuthority.IsWaitingJobSettledAsync(snapshot, job, jobs, cancellationToken))
                        {
                            unsettledJobs.Add(id);
                            issues.Add("job.external_input_authority_mismatch");
                        }
                    }
                    else if (job.Status is AgentRunJobStatus.Queued or AgentRunJobStatus.Running or
                             AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested)
                    {
                        // Only the internal finalizing delivery may remain Running. The
                        // caller separately proves quiescence and fences its final CAS.
                        if (exitingLease is not null && job.Status == AgentRunJobStatus.Running &&
                            job.JobId == exitingLease.JobId && job.Attempt == exitingLease.Attempt &&
                            job.OwnerId == exitingLease.OwnerId && job.LeaseUntilUtc > DateTimeOffset.UtcNow &&
                            snapshot.Admission?.EntryReceipt?.DeliveryId == job.JobId)
                            continue;
                        unsettledJobs.Add(id);
                        issues.Add("job.delivery_unsettled");
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            issues.Add("boundary.authority_unreadable");
        }

        return new(issues.Distinct(StringComparer.Ordinal).ToArray(),
            pendingApprovals, unsettledTools, unsettledJobs);
    }

}
