using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Read-only inspection of a durable execution. This never grants a lease or starts work.
/// Existing runtime paths are intentionally not changed by this first slice.
/// </summary>
public sealed class AgentExecutionPreflight
{
    private readonly IAgentExecutionStore? _executions;
    private readonly IThreadStateStore _threads;
    private readonly IAgentRunJobStore? _jobs;
    private readonly IApprovalStore _approvals;
    private readonly IToolExecutionStateStore? _tools;

    public AgentExecutionPreflight(
        IAgentExecutionStore? executions,
        IThreadStateStore threads,
        IAgentRunJobStore? jobs,
        IApprovalStore approvals,
        IToolExecutionStateStore? tools)
    {
        _executions = executions;
        _threads = threads ?? throw new ArgumentNullException(nameof(threads));
        _jobs = jobs;
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _tools = tools;
    }

    public async Task<AgentExecutionResumePreflightResult> InspectAsync(
        AgentExecutionResumePreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) || request.ExpectedVersion < 1)
            throw new ArgumentException("Execution ID and positive expected version are required.", nameof(request));

        List<AgentExecutionResumeIssue> issues = new();
        long? observedVersion = null;
        void Add(AgentExecutionResumeDisposition kind, string code) => issues.Add(new(kind, code));
        AgentExecutionResumePreflightResult Finish() => new(
            ChooseDisposition(issues), issues.ToArray(), observedVersion, DateTimeOffset.UtcNow);

        if (_executions is null)
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.store_unavailable");
            return Finish();
        }

        AgentExecutionSnapshot? snapshot;
        try
        {
            snapshot = await _executions.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.store_unreadable");
            return Finish();
        }

        // No distinction between missing and out-of-scope IDs is exposed.
        if (snapshot is null)
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.unavailable");
            return Finish();
        }

        if (snapshot.Record is null || snapshot.References is null)
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.snapshot_invalid");
            return Finish();
        }

        AgentExecutionRecord record = snapshot.Record;
        AgentExecutionReferences refs = snapshot.References;
        observedVersion = record.Version;
        try { AgentExecutionStoreRules.ValidateReferences(refs); }
        catch (ArgumentException)
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.references_invalid");
            return Finish();
        }
        if (record.Version < 1 || string.IsNullOrWhiteSpace(record.GoalAnchorRef) ||
            string.IsNullOrWhiteSpace(record.PrimaryThreadId) ||
            !Enum.IsDefined(record.LifecycleState))
        {
            Add(AgentExecutionResumeDisposition.Unknown, "execution.record_invalid");
            return Finish();
        }
        if (snapshot.Scope != request.Scope || record.AgentExecutionId != request.AgentExecutionId)
        {
            Add(AgentExecutionResumeDisposition.Conflict, "execution.identity_mismatch");
            return Finish();
        }
        if (record.Version != request.ExpectedVersion)
            Add(AgentExecutionResumeDisposition.Conflict, "execution.version_conflict");
        if (AgentExecutionStoreRules.IsTerminal(record.LifecycleState))
            Add(AgentExecutionResumeDisposition.Conflict, "execution.terminal");
        if (record.LifecycleState == AgentExecutionLifecycleState.WaitingForHumanInput)
            Add(AgentExecutionResumeDisposition.NeedHumanInput, "execution.human_input_required");
        if (record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation)
            Add(AgentExecutionResumeDisposition.NeedReconciliation, "execution.reconciliation_required");
        if (record.LifecycleState == AgentExecutionLifecycleState.Paused)
            Add(AgentExecutionResumeDisposition.NeedHumanInput, "execution.explicit_resume_required");

        bool trustedExit = false;
        if (snapshot.Admission is { } admission)
        {
            ExecutionBoundaryState? boundary = admission.Boundary;
            if (boundary?.HandoffIntent is not null)
                Add(AgentExecutionResumeDisposition.Conflict, "execution.handoff_in_progress");
            if (admission.Phase == ExecutionAdmissionPhase.NeedsReconciliation)
                Add(AgentExecutionResumeDisposition.NeedReconciliation, "execution.admission_reconciliation_required");
            if (admission.Phase is ExecutionAdmissionPhase.Closed or ExecutionAdmissionPhase.Yielded &&
                admission.ActivationReceipt is not null)
            {
                RunExitReceipt? exit = boundary?.ExitReceipt;
                trustedExit = exit is not null && snapshot.AcceptedExitReceipt is not null &&
                    System.Text.Json.JsonSerializer.Serialize(snapshot.AcceptedExitReceipt) == System.Text.Json.JsonSerializer.Serialize(exit) &&
                    exit.AgentExecutionId == record.AgentExecutionId && exit.AdmissionId == admission.AdmissionId &&
                    exit.AdmissionGeneration == admission.ExecutionVersion &&
                    exit.ActivationId == admission.ActivationReceipt.ActivationId &&
                    admission.EntryReceipt is not null &&
                    exit.EntryFingerprint == ExecutionBoundaryRules.EntryFingerprint(admission.EntryReceipt) &&
                    exit.CheckpointBinding is not null && boundary!.HandoffIntent is null &&
                    boundary.WorkItems.Count(w => w.Kind == ExecutionWorkKind.Runtime) == 1 &&
                    boundary.WorkItems.All(w => w.Outcome == ExecutionWorkOutcome.Settled) &&
                    exit.Classification != ExecutionExitClassification.UnsettledEffect;
                bool projectionMatches = exit?.Classification switch
                {
                    ExecutionExitClassification.Returned => admission.Phase == ExecutionAdmissionPhase.Closed && record.LifecycleState == AgentExecutionLifecycleState.Active,
                    ExecutionExitClassification.WaitingForApproval => admission.Phase == ExecutionAdmissionPhase.Yielded && record.LifecycleState == AgentExecutionLifecycleState.WaitingForApproval,
                    ExecutionExitClassification.WaitingForHumanInput => admission.Phase == ExecutionAdmissionPhase.Yielded && record.LifecycleState == AgentExecutionLifecycleState.WaitingForHumanInput,
                    ExecutionExitClassification.Paused or ExecutionExitClassification.LocalFailure or ExecutionExitClassification.CancelStopped => admission.Phase == ExecutionAdmissionPhase.Yielded && record.LifecycleState == AgentExecutionLifecycleState.Paused,
                    _ => false
                };
                projectionMatches |= admission.Phase == ExecutionAdmissionPhase.Closed &&
                    boundary?.AcceptanceReference is not null && record.LifecycleState == AgentExecutionLifecycleState.Active;
                if (!trustedExit || !projectionMatches)
                    Add(AgentExecutionResumeDisposition.Unknown, "execution.exit_boundary_unverified");
                if (admission.Phase == ExecutionAdmissionPhase.Yielded)
                    Add(AgentExecutionResumeDisposition.Conflict, "execution.handoff_not_accepted");
            }
        }

        ConversationThread? thread = await ReadAsync(
            () => _threads.GetAsync(record.PrimaryThreadId, cancellationToken),
            "thread.store_unreadable", issues);
        if (thread is null)
            Add(AgentExecutionResumeDisposition.Unknown, "execution.thread_unavailable");
        else if (thread.ThreadId != record.PrimaryThreadId ||
                 thread.SessionId != request.Scope.SessionId ||
                 thread.AgentId != request.Scope.AgentId)
            Add(AgentExecutionResumeDisposition.Conflict, "execution.thread_scope_mismatch");

        bool neverActivated = record.LifecycleState == AgentExecutionLifecycleState.Created &&
                              record.Version == 1 && refs.WorkflowCheckpointId is null &&
                              refs.RunIds.Count == 0 && refs.JobIds.Count == 0 &&
                              refs.ApprovalIds.Count == 0 && refs.ToolExecutionIds.Count == 0 &&
                              refs.EvidenceIds.Count == 0;
        if (!neverActivated && !refs.AssociationsComplete)
            Add(AgentExecutionResumeDisposition.Unknown, "execution.associations_unsealed");
        if (refs.RunIds.Count > 0 && refs.WorkflowCheckpointId is null)
            Add(AgentExecutionResumeDisposition.Unknown, "execution.checkpoint_missing");
        if (refs.WorkflowCheckpointId is not null)
        {
            WorkflowCheckpoint? checkpoint = await ReadAsync(
                () => _threads.GetCheckpointAsync(refs.WorkflowCheckpointId, cancellationToken),
                "checkpoint.store_unreadable", issues);
            if (checkpoint is null)
                Add(AgentExecutionResumeDisposition.Unknown, "execution.checkpoint_unavailable");
            else if (checkpoint.ThreadId != record.PrimaryThreadId ||
                     checkpoint.SessionId != request.Scope.SessionId ||
                     checkpoint.AgentId != request.Scope.AgentId)
                Add(AgentExecutionResumeDisposition.Conflict, "execution.checkpoint_scope_mismatch");
            else if (snapshot.AcceptedExitReceipt?.CheckpointBinding is { } binding &&
                     (binding.CheckpointId != checkpoint.CheckpointId || binding.Schema != ExecutionCheckpointIdentity.Schema ||
                      binding.PrimaryThreadId != record.PrimaryThreadId ||
                      checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) != binding.SourceRunId ||
                      ExecutionCheckpointIdentity.Compute(checkpoint) != binding.CanonicalDigest))
                Add(AgentExecutionResumeDisposition.Unknown, "execution.checkpoint_digest_mismatch");
            else if (snapshot.AcceptedExitReceipt?.CheckpointBinding is null && checkpoint.Kind is not (
                         WorkflowCheckpointKind.AwaitingApproval or
                         WorkflowCheckpointKind.ToolExecuted or
                         WorkflowCheckpointKind.ApprovalRejected or
                         WorkflowCheckpointKind.Suspended or
                         WorkflowCheckpointKind.AwaitingExternalInput or
                         WorkflowCheckpointKind.ExternalInputReceived))
                Add(AgentExecutionResumeDisposition.Unknown, "execution.checkpoint_not_safe_boundary");
        }

        if (refs.JobIds.Count > 0 && _jobs is null)
            Add(AgentExecutionResumeDisposition.Unknown, "job.store_unavailable");
        List<AgentRunJobDescriptor> observedJobs = new();
        if (_jobs is not null)
        {
            foreach (string id in refs.JobIds)
            {
                AgentRunJobDescriptor? job = await ReadAsync(
                    () => _jobs.GetAsync(id, cancellationToken), "job.store_unreadable", issues);
                if (job is null)
                    Add(AgentExecutionResumeDisposition.Unknown, "job.unavailable");
                else if (job.ThreadId != record.PrimaryThreadId ||
                         job.SessionId != request.Scope.SessionId ||
                         job.AgentId != request.Scope.AgentId)
                    Add(AgentExecutionResumeDisposition.Conflict, "job.scope_mismatch");
                else
                {
                    observedJobs.Add(job);
                    if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
                    {
                        try
                        {
                            if (!await ManagedExternalInputAuthority.IsWaitingJobSettledAsync(snapshot, job, _jobs, cancellationToken))
                                Add(AgentExecutionResumeDisposition.Unknown, "job.external_input_authority_unverified");
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        { Add(AgentExecutionResumeDisposition.Unknown, "job.external_input_authority_unreadable"); }
                    }
                    if (job.Status == AgentRunJobStatus.WaitingForApproval &&
                        refs.ApprovalIds.Count == 0)
                        Add(AgentExecutionResumeDisposition.Unknown, "job.approval_link_missing");
                    if (job.Status == AgentRunJobStatus.Queued ||
                        job.Status == AgentRunJobStatus.Running && job.LeaseUntilUtc > DateTimeOffset.UtcNow)
                        Add(AgentExecutionResumeDisposition.Conflict, "job.active_delivery");
                    else if (job.Status is AgentRunJobStatus.Running or
                             AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested)
                        Add(AgentExecutionResumeDisposition.NeedReconciliation, "job.delivery_uncertain");
                }
            }
        }

        foreach (string id in refs.ApprovalIds)
        {
            ApprovalRequest? approval = await ReadAsync(
                () => _approvals.GetAsync(id, cancellationToken), "approval.store_unreadable", issues);
            if (approval is null)
            {
                Add(AgentExecutionResumeDisposition.Unknown, "approval.unavailable");
                continue;
            }
            if (approval.Thread.ThreadId != record.PrimaryThreadId ||
                approval.Session.SessionId != request.Scope.SessionId ||
                approval.Thread.AgentId != request.Scope.AgentId)
            {
                Add(AgentExecutionResumeDisposition.Conflict, "approval.scope_mismatch");
                continue;
            }
            ApprovalResolution? resolution = await ReadAsync(
                () => _approvals.GetResolutionAsync(id, cancellationToken),
                "approval.resolution_unreadable", issues);
            if (resolution is null)
            {
                Add(AgentExecutionResumeDisposition.NeedApproval, "approval.pending");
                continue;
            }
            if (resolution.Decision is ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled)
            {
                ApprovalContinuation? settled = await ReadAsync(
                    () => _approvals.GetContinuationAsync(id, cancellationToken),
                    "approval.continuation_unreadable", issues);
                if (settled?.State == ApprovalContinuationState.Applied &&
                    snapshot.AcceptedExitReceipt?.AuthoritySeal.References.ApprovalIds.Contains(id, StringComparer.Ordinal) == true)
                    continue;
                if (settled is null && AgentExecutionDeniedApprovalProvenance.HasSettled(snapshot, id, resolution))
                    continue;
                Add(AgentExecutionResumeDisposition.NeedHumanInput, "approval.original_action_denied");
                continue;
            }
            ApprovalContinuation? continuation = await ReadAsync(
                () => _approvals.GetContinuationAsync(id, cancellationToken),
                "approval.continuation_unreadable", issues);
            if (continuation is null)
                Add(AgentExecutionResumeDisposition.Unknown, "approval.continuation_unclaimed");
            else if (continuation.State == ApprovalContinuationState.Claimed)
                Add(AgentExecutionResumeDisposition.NeedReconciliation, "approval.continuation_in_flight");
        }

        if (refs.ToolExecutionIds.Count > 0 && _tools is null)
            Add(AgentExecutionResumeDisposition.Unknown, "tool.store_unavailable");
        if (_tools is not null)
        {
            foreach (string id in refs.ToolExecutionIds)
            {
                ToolExecutionState? tool = await ReadAsync(
                    () => _tools.GetToolExecutionStateAsync(id, cancellationToken),
                    "tool.store_unreadable", issues);
                if (tool is null)
                    Add(AgentExecutionResumeDisposition.Unknown, "tool.unavailable");
                else if (tool.Preparation.ThreadId != record.PrimaryThreadId ||
                         tool.Preparation.SessionId != request.Scope.SessionId ||
                         tool.Preparation.AgentId != request.Scope.AgentId ||
                         !refs.RunIds.Contains(tool.Preparation.RunId, StringComparer.Ordinal))
                    Add(AgentExecutionResumeDisposition.Conflict, "tool.scope_mismatch");
                else if (tool.EffectKnowledge == ToolEffectKnowledge.Unknown ||
                         (tool.Lifecycle != ToolExecutionLifecycleState.Prepared &&
                          !ToolExecutionStateRules.IsCoherentTerminal(tool)))
                    Add(AgentExecutionResumeDisposition.NeedReconciliation, "tool.effect_unknown");
                else if (tool.Lifecycle == ToolExecutionLifecycleState.Prepared)
                    Add(AgentExecutionResumeDisposition.Unknown, "tool.prepared_unsettled");
            }
        }

        // There is no authoritative Execution Evidence reader in this slice. ContextEvidence
        // cannot be promoted into one, so a required reference stays Unknown.
        if (refs.EvidenceIds.Count > 0)
            Add(AgentExecutionResumeDisposition.Unknown, "evidence.reader_unavailable");

        AgentExecutionSnapshot? latest = await ReadAsync(
            () => _executions.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken),
            "execution.recheck_unreadable", issues);
        if (latest is null)
            Add(AgentExecutionResumeDisposition.Unknown, "execution.recheck_unavailable");
        else if (latest.Record.Version != record.Version)
            Add(AgentExecutionResumeDisposition.Conflict, "execution.changed_during_preflight");
        if (_jobs is not null)
        {
            foreach (AgentRunJobDescriptor observed in observedJobs)
            {
                AgentRunJobDescriptor? current = await ReadAsync(
                    () => _jobs.GetAsync(observed.JobId, cancellationToken),
                    "job.recheck_unreadable", issues);
                if (current is null)
                    Add(AgentExecutionResumeDisposition.Unknown, "job.recheck_unavailable");
                else if (current.Status != observed.Status ||
                         current.Attempt != observed.Attempt ||
                         current.OwnerId != observed.OwnerId ||
                         current.LeaseUntilUtc != observed.LeaseUntilUtc)
                    Add(AgentExecutionResumeDisposition.Conflict, "job.changed_during_preflight");
            }
        }
        // This slice does not yet integrate a trusted Run admission/association seal.
        // Even a Thread scan could not exclude an in-flight direct Run that has
        // not persisted a checkpoint or Tool state. Never issue Allowed until a later
        // slice can prove that boundary; known blockers are still classified above.
        if (issues.Count == 0 && !trustedExit)
            Add(AgentExecutionResumeDisposition.Unknown, "execution.runtime_association_unverified");
        return Finish();
    }

    private static async Task<T?> ReadAsync<T>(
        Func<Task<T?>> read, string code, List<AgentExecutionResumeIssue> issues)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            issues.Add(new AgentExecutionResumeIssue(AgentExecutionResumeDisposition.Unknown, code));
            return default;
        }
    }

    private static AgentExecutionResumeDisposition ChooseDisposition(
        IReadOnlyList<AgentExecutionResumeIssue> issues)
    {
        foreach (AgentExecutionResumeDisposition kind in new[]
                 { AgentExecutionResumeDisposition.NeedReconciliation,
                   AgentExecutionResumeDisposition.Conflict,
                   AgentExecutionResumeDisposition.Unknown,
                   AgentExecutionResumeDisposition.NeedApproval,
                   AgentExecutionResumeDisposition.NeedHumanInput })
            if (issues.Any(issue => issue.Disposition == kind)) return kind;
        return AgentExecutionResumeDisposition.Allowed;
    }
}
