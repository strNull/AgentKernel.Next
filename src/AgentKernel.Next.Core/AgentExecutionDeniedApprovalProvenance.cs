using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Proves handling of a denial without inventing an Approval continuation claim.</summary>
internal static class AgentExecutionDeniedApprovalProvenance
{
    internal static bool HasSettled(AgentExecutionSnapshot snapshot, string approvalId,
        ApprovalResolution? resolution, bool allowCurrentRuntime = false)
    {
        if (resolution?.Decision is not (ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled) ||
            resolution.ApprovalId != approvalId) return false;
        foreach (ExecutionContinuationRecord operation in snapshot.Continuations)
        {
            if (operation.Intent != ExecutionContinuationIntent.ApprovalContinuation ||
                operation.Scope != snapshot.Scope || operation.AgentExecutionId != snapshot.Record.AgentExecutionId) continue;
            AgentRunJobPayload? payload = snapshot.ContinuationPayloads.SingleOrDefault(p => p.RequestId == operation.RequestId)?.Payload;
            ApprovalResumeRequest? request = payload?.ApprovalResumeRequest;
            if (payload?.Kind != AgentRunJobKind.ResumeApproval || payload.Agent.AgentId != snapshot.Scope.AgentId ||
                request is null || request.ApprovalId != approvalId || request.Decision != resolution.Decision ||
                request.SessionId != snapshot.Scope.SessionId || request.ThreadId != snapshot.Record.PrimaryThreadId ||
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(payload.Agent, request) != operation.Plan.ActivationPayloadIdentity ||
                !snapshot.ExitReceipts.Any(r => r.ExitReceiptId == operation.PredecessorExitReceiptId &&
                    r.Classification == ExecutionExitClassification.WaitingForApproval &&
                    r.ControlReference == new ExecutionControlReference(ExecutionControlReferenceKind.Approval, approvalId))) continue;

            bool historic = snapshot.ExitReceipts.Any(r => r.AdmissionId == operation.Plan.AdmissionId &&
                r.ActivationId == operation.Plan.ActivationId && r.RunId == operation.Plan.RunId &&
                r.AgentExecutionId == snapshot.Record.AgentExecutionId &&
                r.ExitReceiptId != operation.PredecessorExitReceiptId &&
                r.Classification != ExecutionExitClassification.UnsettledEffect && r.CheckpointBinding is not null &&
                r.AuthoritySeal.BlockingReferenceIds.Count == 0 && r.AuthoritySeal.References.AssociationsComplete &&
                r.AuthoritySeal.References.ApprovalIds.Contains(approvalId, StringComparer.Ordinal));
            if (historic) return true;
            ExecutionAdmissionClaim? admission = snapshot.Admission;
            ExecutionBoundaryState? boundary = admission?.Boundary;
            if (allowCurrentRuntime && admission?.AdmissionId == operation.Plan.AdmissionId &&
                admission.ActivationReceipt?.ActivationId == operation.Plan.ActivationId &&
                admission.ActivationReceipt.Kind == ExecutionActivationKind.ApprovalResume &&
                admission.ActivationReceipt.PayloadIdentity == operation.Plan.ActivationPayloadIdentity &&
                admission.ActivationReceipt.ApprovalId == approvalId && admission.RunId == operation.Plan.RunId &&
                boundary?.ObservedCheckpoint is { } checkpoint && checkpoint.SourceRunId == operation.Plan.RunId &&
                checkpoint.ActivationId == operation.Plan.ActivationId && checkpoint.PrimaryThreadId == snapshot.Record.PrimaryThreadId &&
                boundary.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) == 1 &&
                boundary.WorkItems.All(w => w.Outcome == ExecutionWorkOutcome.Settled)) return true;
        }
        return false;
    }
}
