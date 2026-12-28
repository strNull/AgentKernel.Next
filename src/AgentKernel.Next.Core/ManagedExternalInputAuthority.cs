using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Checks the original wait delivery and its input authority. A wait is not permission to dispatch.</summary>
internal static class ManagedExternalInputAuthority
{
    internal static async Task<bool> IsWaitingJobSettledAsync(AgentExecutionSnapshot snapshot,
        AgentRunJobDescriptor job, IAgentRunJobStore jobs, CancellationToken cancellationToken)
    {
        if (job.Status != AgentRunJobStatus.WaitingForExternalInput || job.CompletedAtUtc is null ||
            job.LeaseUntilUtc is not null || job.NextAttemptAtUtc is not null ||
            job.SessionId != snapshot.Scope.SessionId || job.AgentId != snapshot.Scope.AgentId ||
            job.ThreadId != snapshot.Record.PrimaryThreadId || !ManagedExternalInputRules.ValidateState(snapshot)) return false;
        AgentRunJobPayload? payload = await jobs.GetPayloadAsync(job.JobId, cancellationToken);
        AgentRunResult? result = await jobs.GetResultAsync(job.JobId, cancellationToken);
        AgentExecutionActivationFence? fence = payload?.RunRequest?.Options?.ExecutionAdmission ??
            payload?.ApprovalResumeRequest?.ExecutionAdmission ?? payload?.ExternalInputResumeRequest?.ExecutionAdmission;
        if (payload is null || payload.JobId != job.JobId || payload.Kind != job.Kind ||
            payload.Agent.AgentId != snapshot.Scope.AgentId || fence is null ||
            fence.AgentExecutionId != snapshot.Record.AgentExecutionId || fence.PrimaryThreadId != snapshot.Record.PrimaryThreadId ||
            result?.Checkpoint is not { Kind: WorkflowCheckpointKind.AwaitingExternalInput } checkpoint ||
            result.PendingExternalInput is not { } pending || result.IsCompleted) return false;
        AgentRunJobPayload? source;
        if (snapshot.Start is { } start && start.Plan.AdmissionId == fence.AdmissionId)
        {
            if (fence.StartRequestId != start.RequestId || fence.ContinuationRequestId is not null ||
                !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, start)) return false;
            source = snapshot.StartPayload?.Payload;
        }
        else
        {
            ExecutionContinuationRecord? owner = snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == fence.AdmissionId);
            if (owner is null || fence.StartRequestId is not null || fence.ContinuationRequestId != owner.RequestId ||
                !AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, owner)) return false;
            source = snapshot.ContinuationPayloads.SingleOrDefault(p => p.RequestId == owner.RequestId)?.Payload;
        }
        if (source is null || !AgentExecutionContinuationCoordinator.PayloadMatches(source, payload)) return false;
        string expectedJobId = fence.Kind switch
        {
            ExecutionActivationKind.Run when job.Kind == AgentRunJobKind.Run => fence.RunId,
            ExecutionActivationKind.ApprovalResume when job.Kind == AgentRunJobKind.ResumeApproval =>
                ExecutionContinuationRules.CreateApprovalResumeJobId(fence, job.SessionId, job.AgentId, job.ThreadId),
            ExecutionActivationKind.ExternalInputResume when job.Kind == AgentRunJobKind.ResumeExternalInput =>
                ExecutionContinuationRules.CreateExternalInputResumeJobId(fence, job.SessionId, job.AgentId, job.ThreadId),
            _ => string.Empty
        };
        if (job.JobId != expectedJobId) return false;
        ManagedExternalInputRecord? input = ManagedExternalInputRules.Find(snapshot, pending.RequestId);
        RunExitReceipt? exit = snapshot.ExitReceipts.SingleOrDefault(e => e.AdmissionId == fence.AdmissionId);
        if (input is null || input.RequestIdentity != ManagedExternalInputRules.RequestIdentity(pending) ||
            input.SourceAdmissionId != fence.AdmissionId || input.SourceAdmissionGeneration != fence.AdmissionGeneration ||
            input.SourceActivationId != fence.ActivationId || input.Request.RunId != fence.RunId ||
            input.CheckpointDigest != ExecutionCheckpointIdentity.Compute(checkpoint) ||
            exit?.Classification != ExecutionExitClassification.WaitingForHumanInput ||
            exit.ControlReference != new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, pending.RequestId) ||
            exit.AdmissionGeneration != fence.AdmissionGeneration || exit.ActivationId != fence.ActivationId || exit.RunId != fence.RunId ||
            exit.CheckpointBinding?.CheckpointId != checkpoint.CheckpointId || exit.CheckpointBinding.CanonicalDigest != input.CheckpointDigest ||
            !exit.AuthoritySeal.References.JobIds.Contains(job.JobId, StringComparer.Ordinal)) return false;
        if (input.Response is null)
            return snapshot.AcceptedExitReceipt?.ExitReceiptId == exit.ExitReceiptId &&
                snapshot.Record.LifecycleState == AgentExecutionLifecycleState.WaitingForHumanInput;
        ExecutionContinuationRecord? operation = snapshot.Continuations.SingleOrDefault(c => c.RequestId == input.Response.ContinuationRequestId);
        return operation?.Intent == ExecutionContinuationIntent.ExternalInputContinuation &&
            operation.PredecessorExitReceiptId == exit.ExitReceiptId && operation.Plan.RunId == fence.RunId &&
            AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, operation);
    }
}
