using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed record AgentExecutionBoundaryRequest(
    ExecutionBoundaryFence Fence,
    string ExitReceiptId,
    ExecutionExitClassification Classification,
    WorkflowCheckpoint? Checkpoint,
    string? ExpectedCheckpointDigest,
    string CheckpointSchema = ExecutionCheckpointIdentity.Schema,
    ExecutionControlReference? ControlReference = null);

public sealed record AgentExecutionBoundaryResult(
    ExecutionAdmissionWriteResult Write,
    IReadOnlyList<string> Issues);

/// <summary>Explicit handoff only. This coordinator never resumes or dispatches work.</summary>
internal sealed class AgentExecutionBoundaryCoordinator(
    IAgentExecutionBoundaryStore store,
    IThreadStateStore threads,
    IAgentRunJobStore? jobs,
    IApprovalStore approvals,
    IToolExecutionStateStore? tools,
    IExternalInputStore? externalInputs,
    IAgentRunControlStore controls)
{
    private readonly ExecutionBoundaryAuthorityReader _authorities = new(jobs, approvals, tools);

    internal Func<string, Task>? ManagedExitStageObserver { get; set; }
    internal bool SupportsManagedExit => ReferenceEquals(store, jobs) && store is IAgentExecutionJobBoundaryStore;

    // Inputs are original runtime/Job identities only. No Host checkpoint, digest,
    // effect or completeness assertion is accepted by the managed exit path.
    internal async Task<AgentExecutionBoundaryResult> CompleteManagedAsync(
        AgentExecutionScope scope, AgentExecutionActivationFence activation,
        AgentRunJobLeaseIdentity lease, CancellationToken cancellationToken)
    {
        if (!SupportsManagedExit)
            return Failure(null, "managed_exit.atomic_job_boundary_unavailable");
        AgentExecutionSnapshot? snapshot = await store.GetAsync(scope, activation.AgentExecutionId, cancellationToken);
        if (snapshot?.Admission?.ActivationReceipt is not { } receipt ||
            receipt.ActivationId != activation.ActivationId || snapshot.Admission.AdmissionId != activation.AdmissionId ||
            snapshot.Admission.ExecutionVersion != activation.AdmissionGeneration ||
            snapshot.Admission.EntryReceipt?.DeliveryId != lease.JobId)
            return Failure(snapshot, "managed_exit.owner_conflict");
        ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(snapshot);
        string exitId = AgentExecutionWorkContext.ExitReceiptId(fence);
        if (snapshot.ExitReceipts.Any(x => x.ExitReceiptId == exitId))
            return new(new(ExecutionAdmissionWriteOutcome.Idempotent, snapshot.Admission, snapshot), []);
        if (await ReadExitingLeaseAsync(snapshot, lease, cancellationToken) is null)
            return Failure(snapshot, "managed_exit.lease_unverified");
        if (snapshot.Admission.Boundary?.HandoffIntent is { } intent)
        {
            if (intent.ExitReceiptId != exitId) return Failure(snapshot, "managed_exit.handoff_conflict");
        }
        else
        {
            ExecutionAdmissionWriteResult begun = await BeginAsync(new(fence, exitId), cancellationToken);
            if (begun.Outcome is not (ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent))
                return new(begun, ["managed_exit.handoff_conflict"]);
            snapshot = begun.Snapshot!;
        }
        fence = ExecutionBoundaryRules.CreateFence(snapshot);
        ExecutionCheckpointBinding? observed = snapshot.Admission?.Boundary?.ObservedCheckpoint;
        WorkflowCheckpoint? checkpoint = observed is null ? null :
            await threads.GetCheckpointAsync(observed.CheckpointId, cancellationToken);
        ExecutionExitClassification classification = checkpoint?.Kind switch
        {
            WorkflowCheckpointKind.Completed or WorkflowCheckpointKind.ApprovalRejected => ExecutionExitClassification.Returned,
            WorkflowCheckpointKind.AwaitingApproval => ExecutionExitClassification.WaitingForApproval,
            WorkflowCheckpointKind.AwaitingExternalInput when snapshot.ManagedExternalInputs is not null => ExecutionExitClassification.WaitingForHumanInput,
            _ => ExecutionExitClassification.UnsettledEffect
        };
        ExecutionControlReference? control = classification switch
        {
            ExecutionExitClassification.WaitingForApproval when checkpoint?.ApprovalId is { } approval => new(ExecutionControlReferenceKind.Approval, approval),
            ExecutionExitClassification.WaitingForHumanInput when checkpoint?.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.ExternalInputRequestId) is { } input => new(ExecutionControlReferenceKind.ExternalInput, input),
            _ => null
        };
        if (ManagedExitStageObserver is { } before) await before("BeforeCommit");
        AgentExecutionBoundaryResult result = await CommitCoreAsync(new(fence, exitId, classification,
            checkpoint, observed?.CanonicalDigest, observed?.Schema ?? ExecutionCheckpointIdentity.Schema, control),
            cancellationToken, lease);
        if (ManagedExitStageObserver is { } after) await after("Committed");
        return result;
    }

    private async Task<AgentRunJobDescriptor?> ReadExitingLeaseAsync(AgentExecutionSnapshot snapshot,
        AgentRunJobLeaseIdentity lease, CancellationToken cancellationToken)
    {
        AgentRunJobDescriptor? job = jobs is null ? null : await jobs.GetAsync(lease.JobId, cancellationToken);
        return job is not null && job.Status == AgentRunJobStatus.Running &&
            job.JobId == snapshot.Admission?.EntryReceipt?.DeliveryId &&
            job.Attempt == lease.Attempt && job.OwnerId == lease.OwnerId &&
            job.LeaseUntilUtc > DateTimeOffset.UtcNow && job.SessionId == snapshot.Scope.SessionId &&
            job.AgentId == snapshot.Scope.AgentId && job.ThreadId == snapshot.Record.PrimaryThreadId ? job : null;
    }

    public Task<ExecutionAdmissionWriteResult> BeginAsync(
        ExecutionHandoffBeginRequest request, CancellationToken cancellationToken) =>
        store.BeginHandoffAsync(request, cancellationToken);

    public Task<AgentExecutionBoundaryResult> CommitAsync(
        AgentExecutionBoundaryRequest request, CancellationToken cancellationToken) =>
        CommitCoreAsync(request, cancellationToken, null);

    private async Task<AgentExecutionBoundaryResult> CommitCoreAsync(
        AgentExecutionBoundaryRequest request, CancellationToken cancellationToken,
        AgentRunJobLeaseIdentity? exitingLease)
    {
        AgentExecutionSnapshot? current = await store.GetAsync(
            request.Fence.Scope, request.Fence.AgentExecutionId, cancellationToken);
        RunExitReceipt? historical = current?.ExitReceipts.FirstOrDefault(
            receipt => receipt.ExitReceiptId == request.ExitReceiptId);
        if (historical is not null && current is not null)
            return historical.CandidateIdentity == CandidateIdentity(request)
                ? new(new(ExecutionAdmissionWriteOutcome.Idempotent, current.Admission, current), [])
                : Failure(current, "boundary.retry_content_conflict");
        if (current is null || !ExecutionBoundaryRules.Matches(current, request.Fence))
            return Failure(current, "boundary.identity_conflict");
        ExecutionBoundaryState? state = current.Admission!.Boundary;
        RunExitReceipt? prior = state?.ExitReceipt;
        if (prior is not null)
        {
            if (prior.ExitReceiptId != request.ExitReceiptId || prior.CandidateIdentity != CandidateIdentity(request) ||
                prior.ExpectedExecutionVersion != request.Fence.ExecutionVersion ||
                prior.ControlReference != request.ControlReference)
                return Failure(current, "boundary.retry_content_conflict");
            return new(await store.CommitBoundaryAsync(new(request.Fence, request.ExitReceiptId,
                prior.Classification, prior.CheckpointBinding, prior.AuthoritySeal, prior.ControlReference)
                { CandidateIdentity = prior.CandidateIdentity }, cancellationToken), []);
        }
        if (state?.HandoffIntent?.ExitReceiptId != request.ExitReceiptId ||
            current.Record.Version != request.Fence.ExecutionVersion)
            return Failure(current, "boundary.handoff_or_version_conflict");

        // Bootstrap has no predecessor seal. Its durable fresh-identity binding,
        // exact managed ownership and complete runtime ledger are the candidate
        // provenance; original authority queries below must still validate it.
        bool initialManagedRun = exitingLease is not null && current.Start is { } start &&
            start.ExpectedExecutionVersion == 1 && start.BoundExecutionVersion == 2 &&
            start.Scope == current.Scope && start.AgentExecutionId == current.Record.AgentExecutionId &&
            start.Plan.AdmissionId == request.Fence.AdmissionId && start.Plan.ActivationId == request.Fence.ActivationId &&
            start.Plan.RunId == request.Fence.RunId && current.ExitReceipts.Count == 0 &&
            current.AcceptedExitReceipt is null && current.Continuations.Count == 0;
        AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
            state.RuntimeReferences) with
        {
            AssociationsComplete = (current.References.AssociationsComplete || initialManagedRun) &&
                state.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) == 1 &&
                state.WorkItems.All(w => w.Outcome == ExecutionWorkOutcome.Settled)
        };
        List<string> issues = [];
        ExecutionCheckpointBinding? binding = Bind(request, current);
        if (request.Classification != ExecutionExitClassification.UnsettledEffect)
        {
            if (state.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) != 1 ||
                state.WorkItems.Any(w => w.Outcome != ExecutionWorkOutcome.Settled))
                issues.Add("boundary.work_unsettled");
            if (binding is null || binding != state.ObservedCheckpoint ||
                !await VerifyCheckpointAsync(request, current, cancellationToken))
                issues.Add("checkpoint.binding_unverified");
        }

        string? waitingApproval = request.Classification == ExecutionExitClassification.WaitingForApproval
            ? request.ControlReference?.Id : null;
        ExecutionBoundaryAuthorityInspection inspection = await _authorities.InspectAsync(
            current, references, waitingApproval, false, cancellationToken, exitingLease);
        issues.AddRange(inspection.Issues);
        if (issues.Count == 0 && request.Classification != ExecutionExitClassification.UnsettledEffect &&
            !await ValidateControlAsync(request, current, cancellationToken))
            issues.Add("boundary.control_authority_unverified");
        if (issues.Count == 0 && request.Classification != ExecutionExitClassification.UnsettledEffect &&
            !await VerifyExactBindingAsync(current, binding, cancellationToken))
            issues.Add("checkpoint.changed_during_authority_check");

        ExecutionExitClassification classification = issues.Count > 0
            ? ExecutionExitClassification.UnsettledEffect : request.Classification;
        string[] blockers = inspection.UnsettledTools.Concat(inspection.UnsettledJobs)
            .Concat(inspection.PendingApprovals.Where(id => id != waitingApproval))
            .Concat(state.WorkItems.Where(w => w.Outcome != ExecutionWorkOutcome.Settled).Select(w => w.WorkId))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        references = references with { WorkflowCheckpointId = binding?.CheckpointId ?? references.WorkflowCheckpointId };
        AgentRunJobDescriptor? exitingJob = exitingLease is null ? null :
            await ReadExitingLeaseAsync(current, exitingLease, cancellationToken);
        if (exitingLease is not null && exitingJob is null)
            return Failure(current, "managed_exit.lease_changed");
        ExecutionBoundaryCommitRequest commit = new(request.Fence,
            request.ExitReceiptId, classification,
            classification == ExecutionExitClassification.UnsettledEffect ? null : binding,
            new(references, blockers), request.ControlReference)
            { CandidateIdentity = CandidateIdentity(request), JobLeaseNotAfterUtc = exitingJob?.LeaseUntilUtc };
        ExecutionAdmissionWriteResult write = exitingLease is null
            ? await store.CommitBoundaryAsync(commit, cancellationToken)
            : ReferenceEquals(store, jobs) && store is IAgentExecutionJobBoundaryStore joint
                ? await joint.CommitBoundaryWithJobLeaseAsync(commit, exitingLease, cancellationToken)
                : new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
        return new(write, issues);
    }

    private static string CandidateIdentity(AgentExecutionBoundaryRequest request)
    {
        string material = System.Text.Json.JsonSerializer.Serialize(new
        {
            request.Fence, request.ExitReceiptId, request.Classification,
            request.ExpectedCheckpointDigest, request.CheckpointSchema, request.ControlReference,
            ActualCheckpointDigest = request.Checkpoint is null ? null : ExecutionCheckpointIdentity.Compute(request.Checkpoint)
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    private static ExecutionCheckpointBinding? Bind(
        AgentExecutionBoundaryRequest request, AgentExecutionSnapshot snapshot) =>
        request.Checkpoint is null || string.IsNullOrWhiteSpace(request.ExpectedCheckpointDigest)
            ? null : new(request.Checkpoint.CheckpointId, request.ExpectedCheckpointDigest,
                request.CheckpointSchema, request.Fence.RunId, request.Fence.ActivationId,
                snapshot.Record.PrimaryThreadId)
            {
                VerificationBoundary = ProjectVerificationBoundary(request.Checkpoint,
                    snapshot.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification ==
                        ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1)
            };

    internal static ExecutionVerificationBoundaryKind? ProjectVerificationBoundary(WorkflowCheckpoint checkpoint,
        bool enabled)
    {
        if (!enabled) return null;
        string? value = checkpoint.Metadata?.GetValueOrDefault("goalContinuityStopReason");
        if (value is null) return ExecutionVerificationBoundaryKind.Other;
        if (!Enum.TryParse(value, out GoalContinuityStopReason reason) || !Enum.IsDefined(reason) ||
            value != reason.ToString()) return null;
        return reason == GoalContinuityStopReason.BudgetExhausted
            ? checkpoint.Kind == WorkflowCheckpointKind.Completed ? ExecutionVerificationBoundaryKind.BudgetExhausted : null
            : ExecutionVerificationBoundaryKind.Other;
    }

    private async Task<bool> VerifyCheckpointAsync(AgentExecutionBoundaryRequest request,
        AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        WorkflowCheckpoint? checkpoint = request.Checkpoint;
        if (checkpoint is null || request.CheckpointSchema != ExecutionCheckpointIdentity.Schema ||
            checkpoint.SessionId != current.Scope.SessionId || checkpoint.AgentId != current.Scope.AgentId ||
            checkpoint.ThreadId != current.Record.PrimaryThreadId ||
            checkpoint.Metadata is null ||
            !checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? sourceRun) ||
            sourceRun != request.Fence.RunId ||
            ExecutionCheckpointIdentity.Compute(checkpoint) != request.ExpectedCheckpointDigest ||
            !MatchesClassification(checkpoint.Kind, request.Classification)) return false;
        try
        {
            // Never overwrite an existing same-ID checkpoint to hide a previous mutation.
            WorkflowCheckpoint? before = await threads.GetCheckpointAsync(checkpoint.CheckpointId, cancellationToken);
            if (before is not null && ExecutionCheckpointIdentity.Compute(before) != request.ExpectedCheckpointDigest)
                return false;
            try { await threads.SaveCheckpointAsync(checkpoint, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failed acknowledgement is resolved only by rereading this exact ID.
            }
            WorkflowCheckpoint? read = await threads.GetCheckpointAsync(checkpoint.CheckpointId, cancellationToken);
            return read is not null && ExecutionCheckpointIdentity.Compute(read) == request.ExpectedCheckpointDigest;
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    private static bool MatchesClassification(WorkflowCheckpointKind kind, ExecutionExitClassification classification) =>
        classification switch
        {
            ExecutionExitClassification.Returned => kind is WorkflowCheckpointKind.Completed or WorkflowCheckpointKind.ApprovalRejected,
            ExecutionExitClassification.WaitingForApproval => kind == WorkflowCheckpointKind.AwaitingApproval,
            ExecutionExitClassification.WaitingForHumanInput => kind == WorkflowCheckpointKind.AwaitingExternalInput,
            ExecutionExitClassification.Paused => kind == WorkflowCheckpointKind.Suspended,
            ExecutionExitClassification.LocalFailure => kind == WorkflowCheckpointKind.Failed,
            ExecutionExitClassification.CancelStopped => kind == WorkflowCheckpointKind.Cancelled,
            _ => false
        };

    private async Task<bool> ValidateControlAsync(AgentExecutionBoundaryRequest request,
        AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        ExecutionControlReference? control = request.ControlReference;
        try
        {
            switch (request.Classification)
            {
                case ExecutionExitClassification.Returned:
                    return control is null;
                case ExecutionExitClassification.WaitingForApproval:
                    if (control?.Kind != ExecutionControlReferenceKind.Approval ||
                        request.Checkpoint?.ApprovalId != control.Id) return false;
                    ApprovalRequest? approval = await approvals.GetAsync(control.Id, cancellationToken);
                    return approval is not null && approval.Checkpoint.CheckpointId == request.Checkpoint.CheckpointId &&
                        ExecutionCheckpointIdentity.Compute(approval.Checkpoint) == request.ExpectedCheckpointDigest &&
                        await approvals.GetResolutionAsync(control.Id, cancellationToken) is null;
                case ExecutionExitClassification.WaitingForHumanInput:
                    if (current.ManagedExternalInputs is not null)
                    {
                        if (control?.Kind != ExecutionControlReferenceKind.ExternalInput || store is not IAgentExecutionExternalInputStore managed) return false;
                        ManagedExternalInputRecord? record = await managed.GetManagedExternalInputAsync(current.Scope,
                            current.Record.AgentExecutionId, control.Id, cancellationToken);
                        return record is not null && record.Response is null &&
                            record.SourceAdmissionId == request.Fence.AdmissionId && record.SourceAdmissionGeneration == request.Fence.AdmissionGeneration &&
                            record.SourceActivationId == request.Fence.ActivationId && record.CheckpointDigest == request.ExpectedCheckpointDigest &&
                            record.Request.SessionId == current.Scope.SessionId && record.Request.AgentId == current.Scope.AgentId &&
                            record.Request.ThreadId == current.Record.PrimaryThreadId && record.Request.RunId == request.Fence.RunId &&
                            record.Request.Checkpoint.CheckpointId == request.Checkpoint?.CheckpointId &&
                            ExecutionCheckpointIdentity.Compute(record.Request.Checkpoint) == request.ExpectedCheckpointDigest;
                    }
                    if (control?.Kind != ExecutionControlReferenceKind.ExternalInput || externalInputs is null) return false;
                    ExternalInputRequest? input = await externalInputs.GetRequestAsync(control.Id, cancellationToken);
                    return input is not null && input.SessionId == current.Scope.SessionId &&
                        input.AgentId == current.Scope.AgentId && input.ThreadId == current.Record.PrimaryThreadId &&
                        input.RunId == request.Fence.RunId && input.Checkpoint.CheckpointId == request.Checkpoint?.CheckpointId &&
                        ExecutionCheckpointIdentity.Compute(input.Checkpoint) == request.ExpectedCheckpointDigest &&
                        await externalInputs.GetResolutionAsync(control.Id, cancellationToken) is null;
                case ExecutionExitClassification.Paused:
                case ExecutionExitClassification.CancelStopped:
                    if (control?.Kind != ExecutionControlReferenceKind.RunControl) return false;
                    AgentRunControlSignal? signal = await controls.GetSignalAsync(current.Record.PrimaryThreadId, control.Id, cancellationToken);
                    return SignalMatches(signal, current, control.Id) &&
                        signal!.Kind == (request.Classification == ExecutionExitClassification.Paused
                            ? AgentRunControlSignalKind.Suspend : AgentRunControlSignalKind.Cancel) &&
                        request.Checkpoint?.Metadata?.GetValueOrDefault(AgentRunControlMetadataKeys.ControlSignalId) == signal.SignalId;
                case ExecutionExitClassification.LocalFailure:
                    // A persisted failed checkpoint is the explicit retry-needed anchor, not a business verdict.
                    return control?.Kind == ExecutionControlReferenceKind.HostDecision && control.Id == request.Checkpoint?.CheckpointId;
                default:
                    return false;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    public async Task<AgentExecutionBoundaryResult> AcceptAsync(
        ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? current = await store.GetAsync(request.Fence.Scope,
            request.Fence.AgentExecutionId, cancellationToken);
        if (current is null || !ExecutionBoundaryRules.Matches(current, request.Fence))
            return Failure(current, "boundary.identity_conflict");
        ExecutionBoundaryState? state = current.Admission!.Boundary;
        RunExitReceipt? receipt = state?.ExitReceipt;
        if (receipt?.ExitReceiptId != request.ExitReceiptId ||
            receipt.Classification == ExecutionExitClassification.UnsettledEffect ||
            !await VerifyAcceptedCheckpointAsync(current, cancellationToken))
            return Failure(current, "boundary.accepted_checkpoint_unverified");
        if (current.Admission.Phase == ExecutionAdmissionPhase.Closed && state!.AcceptanceReference == request.AcceptanceReference)
            return new(await store.AcceptHandoffAsync(request, cancellationToken), []);
        if (current.Admission.Phase != ExecutionAdmissionPhase.Yielded ||
            current.Record.Version != request.Fence.ExecutionVersion)
            return Failure(current, "boundary.accept_version_conflict");
        string? approvalId = receipt.Classification == ExecutionExitClassification.WaitingForApproval
            ? receipt.ControlReference?.Id : null;
        ExecutionBoundaryAuthorityInspection inspection = await _authorities.InspectAsync(current,
            receipt.AuthoritySeal.References, approvalId, true, cancellationToken);
        if (!inspection.IsSafe) return Failure(current, inspection.Issues.ToArray());
        if (!await ValidateAcceptanceAsync(current, receipt, request.AcceptanceReference, cancellationToken))
            return Failure(current, "boundary.wait_not_released");
        return new(await store.AcceptHandoffAsync(request, cancellationToken), []);
    }

    private async Task<bool> ValidateAcceptanceAsync(AgentExecutionSnapshot current, RunExitReceipt receipt,
        ExecutionControlReference acceptance, CancellationToken cancellationToken)
    {
        try
        {
            switch (receipt.Classification)
            {
                case ExecutionExitClassification.WaitingForApproval:
                    return acceptance.Kind == ExecutionControlReferenceKind.Approval &&
                        acceptance.Id == receipt.ControlReference?.Id &&
                        await approvals.GetResolutionAsync(acceptance.Id, cancellationToken) is not null;
                case ExecutionExitClassification.WaitingForHumanInput:
                    // Enrolled input consumption and handoff are one joint CAS; the ordinary
                    // resolution interface cannot release a managed wait independently.
                    if (current.ManagedExternalInputs is not null) return false;
                    if (acceptance.Kind != ExecutionControlReferenceKind.ExternalInput || externalInputs is null ||
                        acceptance.Id != receipt.ControlReference?.Id) return false;
                    ExternalInputResolution? input = await externalInputs.GetResolutionAsync(acceptance.Id, cancellationToken);
                    ExternalInputRequest? pending = await externalInputs.GetRequestAsync(acceptance.Id, cancellationToken);
                    return input is not null && pending is not null && pending.SessionId == current.Scope.SessionId &&
                        pending.AgentId == current.Scope.AgentId && pending.ThreadId == current.Record.PrimaryThreadId &&
                        pending.Checkpoint.CheckpointId == receipt.CheckpointBinding?.CheckpointId;
                case ExecutionExitClassification.Paused:
                case ExecutionExitClassification.LocalFailure:
                case ExecutionExitClassification.CancelStopped:
                    if (acceptance.Kind != ExecutionControlReferenceKind.RunControl) return false;
                    AgentRunControlSignal? signal = await controls.GetSignalAsync(current.Record.PrimaryThreadId, acceptance.Id, cancellationToken);
                    return SignalMatches(signal, current, acceptance.Id) && signal!.Kind == AgentRunControlSignalKind.None &&
                        signal.ExecutionExitReceiptId == receipt.ExitReceiptId;
                default: return false;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    private static bool SignalMatches(AgentRunControlSignal? signal, AgentExecutionSnapshot current, string id) =>
        signal is not null && signal.SignalId == id && signal.ThreadId == current.Record.PrimaryThreadId &&
        signal.SessionId == current.Scope.SessionId && signal.AgentId == current.Scope.AgentId;

    internal async Task<bool> VerifyAcceptedCheckpointAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        ExecutionCheckpointBinding? binding = current.AcceptedExitReceipt?.CheckpointBinding;
        if (binding is null || binding.Schema != ExecutionCheckpointIdentity.Schema ||
            binding.PrimaryThreadId != current.Record.PrimaryThreadId ||
            current.References.WorkflowCheckpointId != binding.CheckpointId) return false;
        return await VerifyExactBindingAsync(current, binding, cancellationToken);
    }

    internal async Task<bool> VerifyExactBindingAsync(AgentExecutionSnapshot current,
        ExecutionCheckpointBinding? binding, CancellationToken cancellationToken)
    {
        if (binding is null || binding.Schema != ExecutionCheckpointIdentity.Schema) return false;
        try
        {
            WorkflowCheckpoint? checkpoint = await threads.GetCheckpointAsync(binding.CheckpointId, cancellationToken);
            bool projectsVerificationBoundary = current.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification ==
                ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1;
            ExecutionVerificationBoundaryKind? projected = checkpoint is null ? null :
                ProjectVerificationBoundary(checkpoint, projectsVerificationBoundary);
            return checkpoint is not null && checkpoint.SessionId == current.Scope.SessionId &&
                checkpoint.AgentId == current.Scope.AgentId && checkpoint.ThreadId == binding.PrimaryThreadId &&
                checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) == binding.SourceRunId &&
                (!projectsVerificationBoundary || projected is not null) && binding.VerificationBoundary == projected &&
                ExecutionCheckpointIdentity.Compute(checkpoint) == binding.CanonicalDigest;
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    public async Task<AgentExecutionBoundaryResult> ReserveSuccessorAsync(
        ExecutionAdmissionReserveRequest request, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (current?.Admission is { } existing &&
            AgentExecutionStoreRules.IsSameAdmission(existing, request) &&
            request.PredecessorExitReceiptId is not null &&
            current.AcceptedExitReceipt?.ExitReceiptId == request.PredecessorExitReceiptId)
            return new(await store.TryReserveAdmissionAsync(request, cancellationToken), []);
        if (current is null || current.Record.Version != request.ExpectedExecutionVersion ||
            !ExecutionBoundaryRules.CanReserve(current, request) ||
            !await VerifyAcceptedCheckpointAsync(current, cancellationToken))
            return Failure(current, "boundary.predecessor_unverified");
        RunExitReceipt receipt = current.AcceptedExitReceipt!;
        string? approvalId = receipt.Classification == ExecutionExitClassification.WaitingForApproval
            ? receipt.ControlReference?.Id : null;
        ExecutionBoundaryAuthorityInspection inspection = await _authorities.InspectAsync(current,
            current.References, approvalId, true, cancellationToken);
        if (!inspection.IsSafe) return Failure(current, inspection.Issues.ToArray());
        return new(await store.TryReserveAdmissionAsync(request, cancellationToken), []);
    }

    private static AgentExecutionBoundaryResult Failure(AgentExecutionSnapshot? current, params string[] issues) =>
        new(new(current is null ? ExecutionAdmissionWriteOutcome.NotFound : ExecutionAdmissionWriteOutcome.Conflict,
            current?.Admission, current), issues);
}
