using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record ExecutionDeliveryResult(AgentExecutionContinuationDisposition Disposition,
    IReadOnlyList<string> Issues, AgentRunJobDescriptor? Job = null);

/// <summary>Shared delivery composition. All ownership remains in the original admission and Job authorities.</summary>
internal sealed class AgentExecutionDeliveryPipeline(IAgentExecutionAdmissionStore store,
    AgentExecutionAdmissionCoordinator admission, IAgentRunJobRunner runner)
{
    internal async Task<ExecutionDeliveryResult> DeliverAsync(AgentExecutionSnapshot current,
        ExecutionContinuationPlan plan, AgentRunJobPayload payload, string? continuationId, string? startId,
        Func<AgentExecutionSnapshot, CancellationToken, Task<ExecutionDeliveryResult?>> readSubmitted,
        Func<ExecutionContinuationStage, Task> observe, CancellationToken cancellationToken)
    {
        ExecutionActivationKind kind = payload.Kind switch
        {
            AgentRunJobKind.Run when payload.RunRequest is not null => ExecutionActivationKind.Run,
            AgentRunJobKind.ResumeApproval when payload.ApprovalResumeRequest is not null => ExecutionActivationKind.ApprovalResume,
            AgentRunJobKind.ResumeExternalInput when payload.ExternalInputResumeRequest is not null => ExecutionActivationKind.ExternalInputResume,
            _ => throw new InvalidOperationException("Delivery payload kind is unsupported.")
        };
        string? approvalId = payload.ApprovalResumeRequest?.ApprovalId;
        AgentRunRequest? run = payload.RunRequest is null ? null : payload.RunRequest with
            { Options = (payload.RunRequest.Options ?? new()) with { RunId = plan.RunId } };
        string identity = kind switch
        {
            ExecutionActivationKind.Run => AgentExecutionActivationPayloadIdentity.ForRun(payload.Agent, run!),
            ExecutionActivationKind.ApprovalResume => AgentExecutionActivationPayloadIdentity.ForApprovalResume(payload.Agent, payload.ApprovalResumeRequest!),
            _ => AgentExecutionActivationPayloadIdentity.ForExternalInputResume(payload.Agent, payload.ExternalInputResumeRequest!)
        };
        if (identity != plan.ActivationPayloadIdentity) return Failure("delivery.activation_payload_conflict");
        if (current.Admission!.Phase == ExecutionAdmissionPhase.Reserved)
        {
            var ready = await admission.TryMarkReadyAsync(new(current.Scope, current.Record.AgentExecutionId,
                current.Record.Version, plan.AdmissionId, current.Admission.ExecutionVersion, plan.RunId,
                current.Record.PrimaryThreadId, kind, approvalId)
                { ContinuationRequestId = continuationId, StartRequestId = startId }, cancellationToken);
            if (ready.Disposition != ExecutionAdmissionDisposition.Ready) return TransitionFailure(ready);
            current = ready.Snapshot!;
            await observe(ExecutionContinuationStage.Ready);
        }
        if (current.Admission!.Phase == ExecutionAdmissionPhase.Ready)
        {
            var activated = await admission.TryActivateAsync(new(current.Scope, current.Record.AgentExecutionId,
                current.Record.Version, plan.AdmissionId, current.Admission.ExecutionVersion, plan.RunId,
                ExecutionAdmissionPhase.Ready, plan.ActivationId, identity, current.Record.PrimaryThreadId, kind, approvalId)
                { ContinuationRequestId = continuationId, StartRequestId = startId }, cancellationToken);
            if (activated.Disposition != ExecutionAdmissionDisposition.Activated) return TransitionFailure(activated);
            current = activated.Snapshot!;
            await observe(ExecutionContinuationStage.Activated);
        }
        if (current.Admission!.Phase != ExecutionAdmissionPhase.Activated ||
            current.Admission.ActivationReceipt is not { } activation || activation.ActivationId != plan.ActivationId ||
            activation.PayloadIdentity != identity || current.Admission.Boundary?.HandoffIntent is not null ||
            current.Admission.Boundary?.ExitReceipt is not null) return Failure("delivery.activation_conflict");
        if (current.Admission.Boundary?.WorkItems.Count > 0)
            return new(AgentExecutionContinuationDisposition.NeedReconciliation, ["delivery.work_without_job"]);
        AgentExecutionActivationFence fence = AgentExecutionActivationFence.FromReceipt(activation) with
            { ContinuationRequestId = continuationId, StartRequestId = startId };
        string jobId = kind switch
        {
            ExecutionActivationKind.Run => plan.RunId,
            ExecutionActivationKind.ApprovalResume => DefaultAgentRunJobRunner.CreateApprovalResumeJobId(fence, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId),
            _ => DefaultAgentRunJobRunner.CreateExternalInputResumeJobId(fence, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId)
        };
        await admission.EnterActivatedFenceAsync(fence, current.Scope, current.Record.PrimaryThreadId, kind,
            approvalId, identity, payload.ApprovalResumeRequest?.Decision, ExecutionActivationDeliveryKind.Job, jobId, cancellationToken);
        await observe(ExecutionContinuationStage.Entered);
        current = (await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken))!;
        ExecutionDeliveryResult? submitted = await readSubmitted(current, cancellationToken);
        if (submitted is not null) return submitted;
        if (current.Admission?.Boundary?.WorkItems.Count > 0)
            return new(AgentExecutionContinuationDisposition.NeedReconciliation, ["delivery.work_without_job"]);
        await observe(ExecutionContinuationStage.Submitting);
        if (run is not null)
            await runner.SubmitRunAsync(payload.Agent, run with { Options = run.Options! with { ExecutionAdmission = fence } }, cancellationToken: cancellationToken);
        else if (kind == ExecutionActivationKind.ApprovalResume)
            await runner.SubmitResumeApprovalAsync(payload.Agent, payload.ApprovalResumeRequest! with { ExecutionAdmission = fence }, cancellationToken: cancellationToken);
        else if (runner is IManagedExternalInputJobRunner externalRunner)
            await externalRunner.SubmitResumeExternalInputAsync(payload.Agent, payload.ExternalInputResumeRequest! with { ExecutionAdmission = fence }, cancellationToken: cancellationToken);
        else return Failure("delivery.external_input_unsupported");
        await observe(ExecutionContinuationStage.JobSubmitted);
        current = (await store.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken))!;
        return await readSubmitted(current, cancellationToken) ?? new(AgentExecutionContinuationDisposition.Unknown, ["delivery.submission_unproven"]);
    }

    private static ExecutionDeliveryResult Failure(string code) => new(AgentExecutionContinuationDisposition.Conflict, [code]);
    private static ExecutionDeliveryResult TransitionFailure(ExecutionAdmissionTransitionResult result) => new(result.Disposition switch
    {
        ExecutionAdmissionDisposition.NeedApproval => AgentExecutionContinuationDisposition.NeedApproval,
        ExecutionAdmissionDisposition.NeedReconciliation => AgentExecutionContinuationDisposition.NeedReconciliation,
        ExecutionAdmissionDisposition.Unknown => AgentExecutionContinuationDisposition.Unknown,
        _ => AgentExecutionContinuationDisposition.Conflict
    }, result.Issues.Select(x => x.Code).ToArray());
}
