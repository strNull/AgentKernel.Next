using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Rechecks existing authorities before persisting Ready or Activated. It never
/// creates a Run, Job, Approval claim, Tool execution, or external effect.
/// </summary>
internal sealed class AgentExecutionAdmissionCoordinator
{
    private const string RuntimeAssociationIssue = "execution.runtime_association_unverified";
    private readonly IAgentExecutionAdmissionStore _executions;
    private readonly IThreadStateStore _threads;
    private readonly IAgentRunJobStore? _jobs;
    private readonly IApprovalStore _approvals;
    private readonly IToolExecutionStateStore? _tools;
    private ExecutionBudgetAuthority? _budgetAuthority;

    internal void ConfigureExecutionBudgetAuthority(ExecutionBudgetAuthority? authority) => _budgetAuthority = authority;

    public AgentExecutionAdmissionCoordinator(
        IAgentExecutionAdmissionStore executions,
        IThreadStateStore threads,
        IAgentRunJobStore? jobs,
        IApprovalStore approvals,
        IToolExecutionStateStore? tools)
    {
        _executions = executions ?? throw new ArgumentNullException(nameof(executions));
        _threads = threads ?? throw new ArgumentNullException(nameof(threads));
        _jobs = jobs;
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _tools = tools;
    }

    public async Task<ExecutionAdmissionTransitionResult> TryMarkReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionReady(request);
        AgentExecutionSnapshot? current = await _executions.GetAsync(
            request.Scope, request.AgentExecutionId, cancellationToken);
        ExecutionAdmissionTransitionResult? identityFailure = ValidateIdentity(current, request);
        if (identityFailure is not null) return identityFailure;
        if (await InspectBudgetAsync(current!, cancellationToken) is { } budgetFailure) return budgetFailure;
        if (current!.Admission!.Phase is ExecutionAdmissionPhase.Ready or ExecutionAdmissionPhase.Activated &&
            ReadyReceiptMatches(current.Admission.ReadyReceipt, request))
            return Result(ExecutionAdmissionDisposition.Ready, current);

        IReadOnlyList<ExecutionAdmissionIssue> issues = await InspectAuthoritiesAsync(
            current, request.Kind, request.ApprovalId, cancellationToken);
        if (issues.Count > 0) return Result(Choose(issues), current, issues);

        ExecutionAdmissionWriteResult written = await _executions.TryMarkAdmissionReadyAsync(
            request, cancellationToken);
        return FromWrite(written, ExecutionAdmissionDisposition.Ready);
    }

    public async Task<ExecutionAdmissionTransitionResult> TryActivateAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionActivation(request);
        AgentExecutionSnapshot? current = await _executions.GetAsync(
            request.Scope, request.AgentExecutionId, cancellationToken);
        ExecutionAdmissionTransitionResult? identityFailure = ValidateIdentity(current, request);
        if (identityFailure is not null) return identityFailure;
        if (await InspectBudgetAsync(current!, cancellationToken) is { } budgetFailure) return budgetFailure;
        if (current!.Admission!.Phase == ExecutionAdmissionPhase.Activated)
        {
            return ActivationReceiptMatches(current.Admission.ActivationReceipt, request)
                ? Result(ExecutionAdmissionDisposition.Activated, current)
                : Issue(ExecutionAdmissionDisposition.Conflict,
                    "execution.activation_receipt_mismatch", current);
        }

        IReadOnlyList<ExecutionAdmissionIssue> issues = await InspectAuthoritiesAsync(
            current, request.Kind, request.ApprovalId, cancellationToken);
        if (issues.Count > 0) return Result(Choose(issues), current, issues);

        ExecutionAdmissionWriteResult written = await _executions.TryActivateAdmissionAsync(
            request, cancellationToken);
        return FromWrite(written, ExecutionAdmissionDisposition.Activated);
    }

    public async Task<ExecutionAdmissionTransitionResult> ClassifyRecoveryAsync(
        ExecutionAdmissionRecoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            string.IsNullOrWhiteSpace(request.AdmissionId) ||
            request.AdmissionGeneration < 1 || string.IsNullOrWhiteSpace(request.RunId))
            throw new ArgumentException("A complete admission identity is required.", nameof(request));

        AgentExecutionSnapshot? current;
        try
        {
            current = await _executions.GetAsync(
                request.Scope, request.AgentExecutionId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Issue(ExecutionAdmissionDisposition.Unknown, "execution.store_unreadable");
        }
        if (current?.Admission is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "execution.admission_unavailable");
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState))
            return Issue(ExecutionAdmissionDisposition.Conflict, "execution.terminal", current);
        ExecutionAdmissionClaim claim = current.Admission;
        if (claim.AdmissionId != request.AdmissionId ||
            claim.ExecutionVersion != request.AdmissionGeneration ||
            claim.RunId != request.RunId)
            return Issue(ExecutionAdmissionDisposition.Conflict, "execution.admission_identity_mismatch", current);
        if (claim.Phase == ExecutionAdmissionPhase.NeedsReconciliation)
            return Issue(ExecutionAdmissionDisposition.NeedReconciliation,
                "execution.admission_reconciliation_required", current);
        if (claim.Phase is ExecutionAdmissionPhase.Closed or ExecutionAdmissionPhase.Yielded)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.admission_not_resumable", current);
        if (claim.ActivationReceipt is not null && request.PayloadIdentity is not null &&
            claim.ActivationReceipt.PayloadIdentity != request.PayloadIdentity)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.activation_payload_mismatch", current);
        if (claim.Phase == ExecutionAdmissionPhase.Activated &&
            (claim.ActivationReceipt is null ||
             string.IsNullOrWhiteSpace(request.PayloadIdentity)))
            return Issue(ExecutionAdmissionDisposition.Unknown,
                "execution.activation_payload_unverified", current);

        ExecutionActivationKind recoveryKind =
            claim.ActivationReceipt?.Kind ?? ExecutionActivationKind.Run;
        string? recoveryApprovalId = claim.ActivationReceipt?.ApprovalId;
        IReadOnlyList<ExecutionAdmissionIssue> authorityIssues =
            await InspectAuthoritiesAsync(
                current, recoveryKind, recoveryApprovalId, cancellationToken,
                recoveryMode: true);
        if (authorityIssues.Count > 0)
            return Result(Choose(authorityIssues), current, authorityIssues);

        ExecutionAdmissionTransitionResult? toolBlock = await InspectRecoveryToolsAsync(
            current, cancellationToken);
        if (toolBlock is not null) return toolBlock;
        ExecutionAdmissionTransitionResult? jobBlock = await InspectRecoveryJobsAsync(
            current, cancellationToken);
        if (jobBlock is not null) return jobBlock;
        if (claim.EntryReceipt?.DeliveryKind == ExecutionActivationDeliveryKind.Direct)
            return Issue(ExecutionAdmissionDisposition.NeedReconciliation,
                "execution.direct_delivery_entered", current);
        return Result(ExecutionAdmissionDisposition.ResumeSameAdmissionPossible, current);
    }

    internal async Task<ExecutionAdmissionWriteOutcome> EnterActivatedFenceAsync(
        AgentExecutionActivationFence fence,
        AgentExecutionScope scope,
        string primaryThreadId,
        ExecutionActivationKind kind,
        string? approvalId,
        string payloadIdentity,
        ApprovalDecisionKind? approvalDecision,
        ExecutionActivationDeliveryKind deliveryKind,
        string deliveryId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
            throw new ArgumentException("A delivery identity is required.", nameof(deliveryId));
        AgentExecutionSnapshot current = await GetAndValidateActivatedFenceAsync(
            fence, scope, primaryThreadId, kind, approvalId, payloadIdentity,
            requireEntry: false, cancellationToken,
            enteringDeliveryKind: deliveryKind,
            enteringDeliveryId: deliveryId);
        await ValidateCurrentAuthoritiesAsync(
            current, kind, approvalId, approvalDecision, admittedLease: null, cancellationToken);

        ExecutionAdmissionWriteResult entered = await _executions.TryEnterActivatedAdmissionAsync(
            new ExecutionActivationEntryRequest(
                scope,
                fence.AgentExecutionId,
                fence.ExecutionVersion,
                fence.AdmissionId,
                fence.AdmissionGeneration,
                fence.RunId,
                fence.ActivationId,
                fence.PayloadIdentity,
                deliveryKind,
            deliveryId) { ContinuationRequestId = fence.ContinuationRequestId, StartRequestId = fence.StartRequestId },
            cancellationToken);

        bool permitted = entered.Outcome == ExecutionAdmissionWriteOutcome.Updated ||
            deliveryKind == ExecutionActivationDeliveryKind.Job &&
            entered.Outcome == ExecutionAdmissionWriteOutcome.Idempotent;
        if (!permitted)
            throw new InvalidOperationException(
                "The AgentExecution activation was already consumed or lost its entry CAS.");
        return entered.Outcome;
    }

    internal async Task ValidateActivatedJobFenceAsync(
        AgentExecutionActivationFence fence,
        AgentExecutionScope scope,
        string primaryThreadId,
        ExecutionActivationKind kind,
        string? approvalId,
        string payloadIdentity,
        ApprovalDecisionKind? approvalDecision,
        AgentRunJobLeaseIdentity jobLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobLease);
        AgentExecutionSnapshot current = await GetAndValidateActivatedFenceAsync(
            fence, scope, primaryThreadId, kind, approvalId, payloadIdentity,
            requireEntry: true, cancellationToken);
        ExecutionActivationEntryReceipt entry = current.Admission!.EntryReceipt!;
        if (entry.DeliveryKind != ExecutionActivationDeliveryKind.Job ||
            entry.DeliveryId != jobLease.JobId)
            throw new InvalidOperationException(
                "The AgentExecution activation entry does not match the active Job lease.");
        await ValidateCurrentAuthoritiesAsync(
            current, kind, approvalId, approvalDecision, jobLease, cancellationToken);
    }

    private async Task<AgentExecutionSnapshot> GetAndValidateActivatedFenceAsync(
        AgentExecutionActivationFence fence,
        AgentExecutionScope scope,
        string primaryThreadId,
        ExecutionActivationKind kind,
        string? approvalId,
        string payloadIdentity,
        bool requireEntry,
        CancellationToken cancellationToken,
        ExecutionActivationDeliveryKind? enteringDeliveryKind = null,
        string? enteringDeliveryId = null)
    {
        ArgumentNullException.ThrowIfNull(fence);
        AgentExecutionSnapshot? current = await _executions.GetAsync(
            scope, fence.AgentExecutionId, cancellationToken);
        ExecutionAdmissionClaim? claim = current?.Admission;
        ExecutionActivationReceipt? receipt = claim?.ActivationReceipt;
        ExecutionActivationEntryReceipt? entry = claim?.EntryReceipt;
        bool existingJobEntryMatches = !requireEntry &&
            enteringDeliveryKind == ExecutionActivationDeliveryKind.Job &&
            entry is not null &&
            entry.DeliveryKind == ExecutionActivationDeliveryKind.Job &&
            entry.DeliveryId == enteringDeliveryId &&
            EntryMatches(entry, fence);
        bool versionMatches = current is not null &&
            (requireEntry
                ? entry is not null && current.Record.Version >= entry.ExecutionVersion
                : entry is null
                    ? current.Record.Version == fence.ExecutionVersion
                    : existingJobEntryMatches &&
                      current.Record.Version >= entry.ExecutionVersion);
        bool valid = current is not null && current.Scope == scope && versionMatches &&
            !AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) &&
            ExecutionContinuationRules.Owns(current, fence.ContinuationRequestId, fence.AdmissionId) &&
            ExecutionStartRules.Owns(current, fence.StartRequestId, fence.AdmissionId) &&
            current.Record.PrimaryThreadId == primaryThreadId &&
            claim?.Phase == ExecutionAdmissionPhase.Activated &&
            claim.Boundary?.HandoffIntent is null && claim.Boundary?.ExitReceipt is null &&
            claim.ExecutionVersion == fence.AdmissionGeneration &&
            claim.AdmissionId == fence.AdmissionId && claim.RunId == fence.RunId &&
            receipt is not null && receipt.ExecutionVersion == fence.ExecutionVersion &&
            receipt.ActivationId == fence.ActivationId &&
            receipt.PayloadIdentity == fence.PayloadIdentity &&
            receipt.PayloadIdentity == payloadIdentity &&
            receipt.PrimaryThreadId == fence.PrimaryThreadId &&
            receipt.PrimaryThreadId == primaryThreadId &&
            receipt.Kind == fence.Kind && receipt.Kind == kind &&
            receipt.ApprovalId == fence.ApprovalId && receipt.ApprovalId == approvalId &&
            (!requireEntry || EntryMatches(entry!, fence));
        if (!valid)
            throw new InvalidOperationException(
                "The AgentExecution activation fence is missing, stale, consumed, or does not match this request.");
        await VerifyBudgetAsync(current!, cancellationToken);
        return current!;
    }

    private async Task<ExecutionAdmissionTransitionResult?> InspectBudgetAsync(AgentExecutionSnapshot current,
        CancellationToken cancellationToken)
    {
        try { await VerifyBudgetAsync(current, cancellationToken); return null; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Issue(ExecutionAdmissionDisposition.Conflict, "execution.budget_authorization_unproven", current);
        }
    }

    private async Task VerifyBudgetAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        if (!ExecutionIterationBudgetRules.ValidateSnapshot(current))
            throw new InvalidOperationException("Execution budget state is invalid.");
        if (current.IterationBudget is null) return;
        if (_budgetAuthority is null || current.Admission is null)
            throw new InvalidOperationException("Execution budget authority is unavailable.");
        string requestId = current.Start?.Plan.AdmissionId == current.Admission.AdmissionId ? current.Start.RequestId :
            current.Continuations.Single(c => c.Plan.AdmissionId == current.Admission.AdmissionId).RequestId;
        await _budgetAuthority.VerifyOperationAsync(current, requestId, cancellationToken);
    }

    private async Task ValidateCurrentAuthoritiesAsync(
        AgentExecutionSnapshot current,
        ExecutionActivationKind kind,
        string? approvalId,
        ApprovalDecisionKind? approvalDecision,
        AgentRunJobLeaseIdentity? admittedLease,
        CancellationToken cancellationToken)
    {
        if (kind == ExecutionActivationKind.ExternalInputResume && !OwnsExternalInput(snapshot: current))
            throw new InvalidOperationException("External input activation has no matching durable response.");
        ExecutionAdmissionTransitionResult? jobBlock = await InspectGateJobsAsync(
            current, kind, approvalId, admittedLease, cancellationToken);
        if (jobBlock is not null)
            throw new InvalidOperationException(
                "The AgentExecution activation is blocked by conflicting Job delivery authority.");
        List<ExecutionAdmissionIssue> approvalIssues = new();
        await InspectApprovalsAsync(
            current, kind, approvalId, approvalDecision,
            allowPendingActivationTarget: true, approvalIssues, cancellationToken);
        if (approvalIssues.Count > 0)
            throw new InvalidOperationException(
                "The AgentExecution activation is blocked by Approval authority.");
        ExecutionAdmissionTransitionResult? toolBlock = await InspectRecoveryToolsAsync(
            current, cancellationToken);
        if (toolBlock is not null)
            throw new InvalidOperationException(
                "The AgentExecution activation is blocked because Tool effect authority requires reconciliation.");
    }

    private bool OwnsExternalInput(AgentExecutionSnapshot snapshot)
    {
        if (_executions is not IAgentExecutionExternalInputStore || !ManagedExternalInputRules.ValidateState(snapshot) ||
            snapshot.Admission is null) return false;
        ExecutionContinuationRecord? operation = snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == snapshot.Admission.AdmissionId);
        if (operation is not { Intent: ExecutionContinuationIntent.ExternalInputContinuation }) return false;
        ManagedExternalInputRecord? input = snapshot.ManagedExternalInputs?.Requests.SingleOrDefault(r => r.Response?.ContinuationRequestId == operation?.RequestId);
        return operation is { Intent: ExecutionContinuationIntent.ExternalInputContinuation } &&
            input?.Response is not null && input.Request.RunId == snapshot.Admission.RunId &&
            operation.Plan.RunId == snapshot.Admission.RunId && AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, operation);
    }

    private static bool EntryMatches(
        ExecutionActivationEntryReceipt entry,
        AgentExecutionActivationFence fence) =>
        entry.AgentExecutionId == fence.AgentExecutionId &&
        entry.AdmissionId == fence.AdmissionId &&
        entry.AdmissionGeneration == fence.AdmissionGeneration &&
        entry.RunId == fence.RunId && entry.ActivationId == fence.ActivationId &&
        entry.PayloadIdentity == fence.PayloadIdentity;

    private async Task<IReadOnlyList<ExecutionAdmissionIssue>> InspectAuthoritiesAsync(
        AgentExecutionSnapshot snapshot,
        ExecutionActivationKind kind,
        string? approvalId,
        CancellationToken cancellationToken,
        bool recoveryMode = false)
    {
        if (kind == ExecutionActivationKind.ExternalInputResume && !OwnsExternalInput(snapshot))
            return [new(ExecutionAdmissionDisposition.Conflict, "execution.external_input_source_invalid")];
        // A durable first-start binding is the only no-checkpoint exception. It is not NormalResume.
        if (!recoveryMode && kind == ExecutionActivationKind.Run && approvalId is null &&
            ExecutionStartRules.IsBootstrap(snapshot))
            return await InspectFreshStartAsync(snapshot, cancellationToken);
        List<ExecutionAdmissionIssue> issues = new();
        AgentExecutionResumePreflightResult preflight = await new AgentExecutionPreflight(
            _executions, _threads, _jobs, _approvals, _tools).InspectAsync(new(
                snapshot.Record.AgentExecutionId, snapshot.Record.Version, snapshot.Scope),
                cancellationToken);
        foreach (AgentExecutionResumeIssue issue in preflight.Issues)
        {
            if (issue.Code == RuntimeAssociationIssue) continue;
            if (kind == ExecutionActivationKind.ApprovalResume &&
                (issue.Code == "approval.continuation_unclaimed" ||
                 issue.Code == "approval.pending" ||
                 issue.Code == "approval.original_action_denied" ||
                 issue.Code == "job.active_delivery")) continue;
            if (recoveryMode && issue.Code.StartsWith(
                    "job.", StringComparison.Ordinal))
                continue;
            issues.Add(new(Map(issue.Disposition), issue.Code));
        }

        if (!snapshot.References.AssociationsComplete)
            Add(issues, ExecutionAdmissionDisposition.Unknown, "execution.associations_unsealed");
        if (!snapshot.References.RunIds.Contains(snapshot.Admission!.RunId, StringComparer.Ordinal))
            Add(issues, ExecutionAdmissionDisposition.Conflict, "execution.admission_run_unbound");
        if (snapshot.References.WorkflowCheckpointId is null)
            Add(issues, ExecutionAdmissionDisposition.Unknown, "execution.checkpoint_missing");

        if (!recoveryMode)
            await InspectJobsAsync(snapshot, kind, approvalId, issues, cancellationToken);
        await InspectApprovalsAsync(
            snapshot, kind, approvalId, expectedDecision: null,
            allowPendingActivationTarget: true, issues, cancellationToken);
        await InspectToolsAsync(snapshot, issues, cancellationToken);
        return issues
            .GroupBy(issue => (issue.Disposition, issue.Code))
            .Select(group => group.First())
            .ToArray();
    }

    internal async Task<IReadOnlyList<ExecutionAdmissionIssue>> InspectFreshStartAsync(
        AgentExecutionSnapshot snapshot, CancellationToken cancellationToken)
    {
        List<ExecutionAdmissionIssue> issues = new();
        if (snapshot.Start is not null && !ExecutionStartRules.IsBootstrap(snapshot))
            Add(issues, ExecutionAdmissionDisposition.Conflict, "start.bootstrap_identity_invalid");
        if (snapshot.Start is null && (snapshot.Record.LifecycleState != AgentExecutionLifecycleState.Created ||
            snapshot.Record.Version != 1 || snapshot.Admission is not null || snapshot.AcceptedExitReceipt is not null ||
            snapshot.ExitReceipts.Count != 0 || snapshot.Continuations.Count != 0))
            Add(issues, ExecutionAdmissionDisposition.Conflict, "start.execution_not_fresh");
        var refs = snapshot.References;
        bool ownReservedRun = snapshot.Start is { } start && snapshot.Admission?.AdmissionId == start.Plan.AdmissionId &&
            refs.RunIds.Count == 1 && refs.RunIds[0] == start.Plan.RunId;
        if (refs.WorkflowCheckpointId is not null || (refs.RunIds.Count != 0 && !ownReservedRun) || refs.JobIds.Count != 0 ||
            refs.ApprovalIds.Count != 0 || refs.ToolExecutionIds.Count != 0 || refs.EvidenceIds.Count != 0)
            Add(issues, ExecutionAdmissionDisposition.Conflict, "start.authority_references_not_empty");
        try
        {
            var thread = await _threads.GetAsync(snapshot.Record.PrimaryThreadId, cancellationToken);
            if (thread is null) Add(issues, ExecutionAdmissionDisposition.Unknown, "start.thread_unavailable");
            else if (thread.ThreadId != snapshot.Record.PrimaryThreadId || thread.SessionId != snapshot.Scope.SessionId || thread.AgentId != snapshot.Scope.AgentId)
                Add(issues, ExecutionAdmissionDisposition.Conflict, "start.thread_scope_mismatch");
            if (await _threads.GetLatestCheckpointAsync(snapshot.Record.PrimaryThreadId, cancellationToken) is not null)
                Add(issues, ExecutionAdmissionDisposition.Conflict, "start.preexisting_checkpoint");
            if (_jobs is null) Add(issues, ExecutionAdmissionDisposition.Unknown, "job.store_unavailable");
            else if ((await _jobs.QueryAsync(new(snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId, snapshot.Scope.AgentId, Take: 1000), cancellationToken)).Count != 0)
                Add(issues, ExecutionAdmissionDisposition.Conflict, "start.preexisting_job");
            if ((await _approvals.QueryAsync(new(snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId, snapshot.Scope.AgentId, Take: 1000), cancellationToken)).Count != 0)
                Add(issues, ExecutionAdmissionDisposition.Conflict, "start.preexisting_approval");
            if (_tools is null) Add(issues, ExecutionAdmissionDisposition.Unknown, "tool.store_unavailable");
            else if ((await _tools.QueryToolExecutionStatesAsync(new(snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId, snapshot.Scope.AgentId, Take: 1000), cancellationToken)).Count != 0)
                Add(issues, ExecutionAdmissionDisposition.NeedReconciliation, "start.preexisting_tool_effect");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { Add(issues, ExecutionAdmissionDisposition.Unknown, "start.authority_unreadable"); }
        return issues;
    }

    private async Task InspectJobsAsync(
        AgentExecutionSnapshot snapshot,
        ExecutionActivationKind kind,
        string? approvalId,
        List<ExecutionAdmissionIssue> issues,
        CancellationToken cancellationToken)
    {
        if (_jobs is null)
        {
            if (snapshot.References.JobIds.Count > 0)
                Add(issues, ExecutionAdmissionDisposition.Unknown, "job.store_unavailable");
            return;
        }
        IReadOnlyList<AgentRunJobDescriptor>? jobs = await ReadAsync(
            () => _jobs.QueryAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (jobs is null)
        {
            Add(issues, ExecutionAdmissionDisposition.Unknown, "job.store_unreadable");
            return;
        }
        foreach (AgentRunJobDescriptor job in jobs)
        {
            if (!snapshot.References.JobIds.Contains(job.JobId, StringComparer.Ordinal))
                Add(issues, ExecutionAdmissionDisposition.Unknown, "job.association_missing");
            if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
            {
                if (!await ManagedExternalInputAuthority.IsWaitingJobSettledAsync(snapshot, job, _jobs, cancellationToken))
                    Add(issues, ExecutionAdmissionDisposition.Unknown, "job.external_input_authority_unverified");
                continue;
            }
            bool allowedApprovalWait = kind == ExecutionActivationKind.ApprovalResume &&
                job.Status == AgentRunJobStatus.WaitingForApproval &&
                await IsWaitingForTargetApprovalAsync(job, approvalId, cancellationToken);
            if (allowedApprovalWait) continue;
            if (job.Status == AgentRunJobStatus.WaitingForApproval)
            {
                bool? settled = await IsHistoricalApprovalWaitSettledAsync(snapshot, job, cancellationToken);
                if (settled == true) continue;
                if (settled is null) Add(issues, ExecutionAdmissionDisposition.Unknown, "job.waiting_authority_unreadable");
            }
            if (job.Status is AgentRunJobStatus.Queued or AgentRunJobStatus.WaitingForApproval ||
                job.Status == AgentRunJobStatus.Running && job.LeaseUntilUtc > DateTimeOffset.UtcNow)
                Add(issues, ExecutionAdmissionDisposition.Conflict, "job.active_delivery");
            else if (job.Status is AgentRunJobStatus.Running or
                     AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested)
                Add(issues, ExecutionAdmissionDisposition.NeedReconciliation,
                    "job.delivery_uncertain");
        }
    }

    private async Task InspectApprovalsAsync(
        AgentExecutionSnapshot snapshot,
        ExecutionActivationKind kind,
        string? approvalId,
        ApprovalDecisionKind? expectedDecision,
        bool allowPendingActivationTarget,
        List<ExecutionAdmissionIssue> issues,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ApprovalRequest>? approvals = await ReadAsync(
            () => _approvals.QueryAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (approvals is null)
        {
            Add(issues, ExecutionAdmissionDisposition.Unknown, "approval.store_unreadable");
            return;
        }
        if (kind == ExecutionActivationKind.ApprovalResume &&
            (approvalId is null || !snapshot.References.ApprovalIds.Contains(
                approvalId, StringComparer.Ordinal)))
            Add(issues, ExecutionAdmissionDisposition.Conflict,
                "approval.activation_link_missing");
        foreach (ApprovalRequest approval in approvals)
        {
            if (!snapshot.References.ApprovalIds.Contains(approval.ApprovalId, StringComparer.Ordinal))
                Add(issues, ExecutionAdmissionDisposition.Unknown, "approval.association_missing");
            ApprovalResolution? resolution = await ReadAsync(
                () => _approvals.GetResolutionAsync(approval.ApprovalId, cancellationToken));
            bool isActivationApproval = kind == ExecutionActivationKind.ApprovalResume &&
                                        approval.ApprovalId == approvalId;
            if (resolution is null)
            {
                if (!(isActivationApproval && allowPendingActivationTarget))
                    Add(issues, ExecutionAdmissionDisposition.NeedApproval, "approval.pending");
                continue;
            }
            if (isActivationApproval && expectedDecision is not null &&
                resolution.Decision != expectedDecision)
            {
                Add(issues, ExecutionAdmissionDisposition.Conflict,
                    "approval.decision_mismatch");
                continue;
            }
            ApprovalContinuation? continuation;
            try { continuation = await _approvals.GetContinuationAsync(approval.ApprovalId, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Add(issues, ExecutionAdmissionDisposition.Unknown, "approval.continuation_unreadable");
                continue;
            }
            if (continuation is null && !isActivationApproval &&
                !AgentExecutionDeniedApprovalProvenance.HasSettled(snapshot, approval.ApprovalId, resolution))
                Add(issues, ExecutionAdmissionDisposition.Unknown,
                    "approval.continuation_unclaimed");
            else if (continuation?.State == ApprovalContinuationState.Claimed)
                Add(issues, ExecutionAdmissionDisposition.NeedReconciliation,
                    "approval.continuation_in_flight");
            else if (continuation?.State == ApprovalContinuationState.Applied && isActivationApproval)
                Add(issues, ExecutionAdmissionDisposition.Conflict,
                    "approval.continuation_already_applied");
        }
    }

    private async Task InspectToolsAsync(
        AgentExecutionSnapshot snapshot,
        List<ExecutionAdmissionIssue> issues,
        CancellationToken cancellationToken)
    {
        if (_tools is null)
        {
            if (snapshot.References.ToolExecutionIds.Count > 0)
                Add(issues, ExecutionAdmissionDisposition.Unknown, "tool.store_unavailable");
            return;
        }
        IReadOnlyList<ToolExecutionState>? tools = await ReadAsync(
            () => _tools.QueryToolExecutionStatesAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (tools is null)
        {
            Add(issues, ExecutionAdmissionDisposition.Unknown, "tool.store_unreadable");
            return;
        }
        foreach (ToolExecutionState tool in tools)
        {
            if (!snapshot.References.ToolExecutionIds.Contains(
                    tool.ExecutionId, StringComparer.Ordinal))
                Add(issues, ExecutionAdmissionDisposition.Unknown,
                    "tool.association_missing");
            if (tool.EffectKnowledge == ToolEffectKnowledge.Unknown ||
                (tool.Lifecycle != ToolExecutionLifecycleState.Prepared &&
                 !ToolExecutionStateRules.IsCoherentTerminal(tool)))
                Add(issues, ExecutionAdmissionDisposition.NeedReconciliation,
                    "tool.effect_unknown");
            else if (tool.Lifecycle == ToolExecutionLifecycleState.Prepared)
                Add(issues, ExecutionAdmissionDisposition.Unknown,
                    "tool.prepared_unsettled");
        }
    }

    private async Task<ExecutionAdmissionTransitionResult?> InspectRecoveryToolsAsync(
        AgentExecutionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (_tools is null)
            return snapshot.References.ToolExecutionIds.Count == 0 ? null :
                Issue(ExecutionAdmissionDisposition.Unknown, "tool.store_unavailable", snapshot);
        IReadOnlyList<ToolExecutionState>? tools = await ReadAsync(
            () => _tools.QueryToolExecutionStatesAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (tools is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "tool.store_unreadable", snapshot);
        if (tools.Any(tool => tool.EffectKnowledge == ToolEffectKnowledge.Unknown ||
                              !ToolExecutionStateRules.IsCoherentTerminal(tool)))
            return Issue(ExecutionAdmissionDisposition.NeedReconciliation,
                "tool.effect_unknown", snapshot);
        return null;
    }

    private async Task<ExecutionAdmissionTransitionResult?> InspectRecoveryJobsAsync(
        AgentExecutionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (_jobs is null)
            return snapshot.References.JobIds.Count == 0 ? null :
                Issue(ExecutionAdmissionDisposition.Unknown, "job.store_unavailable", snapshot);
        IReadOnlyList<AgentRunJobDescriptor>? jobs = await ReadAsync(
            () => _jobs.QueryAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (jobs is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "job.store_unreadable", snapshot);
        if (jobs.Any(job =>
                !snapshot.References.JobIds.Contains(job.JobId, StringComparer.Ordinal) &&
                !(snapshot.Admission?.Phase == ExecutionAdmissionPhase.Activated &&
                  snapshot.Admission.EntryReceipt?.DeliveryKind ==
                      ExecutionActivationDeliveryKind.Job &&
                  job.JobId == snapshot.Admission.EntryReceipt.DeliveryId)))
            return Issue(ExecutionAdmissionDisposition.Unknown,
                "job.association_missing", snapshot);
        HashSet<string> observedJobIds = jobs
            .Select(job => job.JobId)
            .ToHashSet(StringComparer.Ordinal);
        if (snapshot.References.JobIds.Any(id =>
                !observedJobIds.Contains(id) &&
                !IsPermittedMissingDeliveryReference(snapshot.Admission, id)))
            return Issue(ExecutionAdmissionDisposition.Unknown,
                "job.referenced_state_missing", snapshot);
        if (jobs.Any(job => job.Status == AgentRunJobStatus.Running &&
                            job.LeaseUntilUtc > DateTimeOffset.UtcNow))
            return Issue(ExecutionAdmissionDisposition.Conflict, "job.active_delivery", snapshot);
        if (jobs.Any(job => job.Status is AgentRunJobStatus.Running or
                            AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested))
            return Issue(ExecutionAdmissionDisposition.NeedReconciliation,
                "job.delivery_uncertain", snapshot);
        return null;
    }

    private static bool IsPermittedMissingDeliveryReference(
        ExecutionAdmissionClaim? admission,
        string jobId)
    {
        if (admission?.Phase != ExecutionAdmissionPhase.Activated)
            return false;
        if (admission.EntryReceipt is
            {
                DeliveryKind: ExecutionActivationDeliveryKind.Job
            } entry)
            return entry.DeliveryId == jobId;
        return admission.EntryReceipt is null &&
               admission.ActivationReceipt?.Kind == ExecutionActivationKind.Run &&
               admission.RunId == jobId;
    }

    private async Task<ExecutionAdmissionTransitionResult?> InspectGateJobsAsync(
        AgentExecutionSnapshot snapshot,
        ExecutionActivationKind kind,
        string? approvalId,
        AgentRunJobLeaseIdentity? admittedLease,
        CancellationToken cancellationToken)
    {
        if (_jobs is null)
            return admittedLease is null && snapshot.References.JobIds.Count == 0
                ? null
                : Issue(ExecutionAdmissionDisposition.Unknown, "job.store_unavailable", snapshot);
        IReadOnlyList<AgentRunJobDescriptor>? jobs = await ReadAsync(
            () => _jobs.QueryAsync(new(
                snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId,
                snapshot.Scope.AgentId, Take: 1000), cancellationToken));
        if (jobs is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "job.store_unreadable", snapshot);

        bool observedAdmittedLease = admittedLease is null;
        foreach (AgentRunJobDescriptor job in jobs)
        {
            bool isAdmittedAttempt = admittedLease is not null &&
                job.JobId == admittedLease.JobId &&
                job.Attempt == admittedLease.Attempt &&
                job.OwnerId == admittedLease.OwnerId &&
                job.Status == AgentRunJobStatus.Running &&
                job.LeaseUntilUtc > DateTimeOffset.UtcNow;
            if (isAdmittedAttempt)
            {
                observedAdmittedLease = true;
                continue;
            }
            if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
            {
                if (!await ManagedExternalInputAuthority.IsWaitingJobSettledAsync(snapshot, job, _jobs, cancellationToken))
                    return Issue(ExecutionAdmissionDisposition.Unknown, "job.external_input_authority_unverified", snapshot);
                continue;
            }
            bool allowedApprovalWait = kind == ExecutionActivationKind.ApprovalResume &&
                job.Status == AgentRunJobStatus.WaitingForApproval &&
                await IsWaitingForTargetApprovalAsync(job, approvalId, cancellationToken);
            if (allowedApprovalWait) continue;
            if (job.Status == AgentRunJobStatus.WaitingForApproval)
            {
                bool? settled = await IsHistoricalApprovalWaitSettledAsync(snapshot, job, cancellationToken);
                if (settled == true) continue;
                if (settled is null) return Issue(ExecutionAdmissionDisposition.Unknown, "job.waiting_authority_unreadable", snapshot);
            }
            if (job.Status is AgentRunJobStatus.Queued or
                AgentRunJobStatus.WaitingForApproval ||
                job.Status == AgentRunJobStatus.Running &&
                job.LeaseUntilUtc > DateTimeOffset.UtcNow)
                return Issue(
                    ExecutionAdmissionDisposition.Conflict, "job.active_delivery", snapshot);
            if (job.Status is AgentRunJobStatus.Running or
                AgentRunJobStatus.CancelRequested or
                AgentRunJobStatus.SuspendRequested)
                return Issue(
                    ExecutionAdmissionDisposition.NeedReconciliation,
                    "job.delivery_uncertain",
                    snapshot);
        }
        return observedAdmittedLease
            ? null
            : Issue(ExecutionAdmissionDisposition.Conflict, "job.lease_not_current", snapshot);
    }

    private async Task<bool?> IsHistoricalApprovalWaitSettledAsync(AgentExecutionSnapshot snapshot,
        AgentRunJobDescriptor job, CancellationToken cancellationToken)
    {
        if (_jobs is null) return null;
        try
        {
            AgentRunResult? previous = await _jobs.GetResultAsync(job.JobId, cancellationToken);
            if (previous?.PendingApproval?.ApprovalId is not { } approvalId ||
                !snapshot.References.ApprovalIds.Contains(approvalId, StringComparer.Ordinal)) return false;
            ApprovalResolution? resolution = await _approvals.GetResolutionAsync(approvalId, cancellationToken);
            ApprovalContinuation? continuation = await _approvals.GetContinuationAsync(approvalId, cancellationToken);
            return resolution is not null && (continuation?.State == ApprovalContinuationState.Applied ||
                continuation is null && AgentExecutionDeniedApprovalProvenance.HasSettled(snapshot, approvalId, resolution));
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
    }

    private async Task<bool> IsWaitingForTargetApprovalAsync(
        AgentRunJobDescriptor job,
        string? approvalId,
        CancellationToken cancellationToken)
    {
        if (_jobs is null || string.IsNullOrWhiteSpace(approvalId))
            return false;
        AgentRunResult? result = await ReadAsync(
            () => _jobs.GetResultAsync(job.JobId, cancellationToken));
        return result?.PendingApproval?.ApprovalId == approvalId;
    }

    private static ExecutionAdmissionTransitionResult? ValidateIdentity(
        AgentExecutionSnapshot? snapshot,
        ExecutionAdmissionReadyRequest request)
    {
        if (snapshot is not null && AgentExecutionStoreRules.IsTerminal(snapshot.Record.LifecycleState))
            return Issue(ExecutionAdmissionDisposition.Conflict, "execution.terminal", snapshot);
        if (snapshot?.Admission is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "execution.admission_unavailable");
        if (snapshot.Record.AgentExecutionId != request.AgentExecutionId ||
            snapshot.Scope != request.Scope ||
            snapshot.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
            snapshot.Admission.AdmissionId != request.AdmissionId ||
            snapshot.Admission.ExecutionVersion != request.AdmissionGeneration ||
            snapshot.Admission.RunId != request.RunId)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.admission_identity_mismatch", snapshot);
        if (snapshot.Record.Version != request.ExpectedExecutionVersion &&
            snapshot.Admission.Phase == ExecutionAdmissionPhase.Reserved)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.version_conflict", snapshot);
        return null;
    }

    private static ExecutionAdmissionTransitionResult? ValidateIdentity(
        AgentExecutionSnapshot? snapshot,
        ExecutionAdmissionActivationRequest request)
    {
        if (snapshot is not null && AgentExecutionStoreRules.IsTerminal(snapshot.Record.LifecycleState))
            return Issue(ExecutionAdmissionDisposition.Conflict, "execution.terminal", snapshot);
        if (snapshot?.Admission is null)
            return Issue(ExecutionAdmissionDisposition.Unknown, "execution.admission_unavailable");
        if (snapshot.Record.AgentExecutionId != request.AgentExecutionId ||
            snapshot.Scope != request.Scope ||
            snapshot.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
            snapshot.Admission.AdmissionId != request.AdmissionId ||
            snapshot.Admission.ExecutionVersion != request.AdmissionGeneration ||
            snapshot.Admission.RunId != request.RunId)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.admission_identity_mismatch", snapshot);
        if (snapshot.Record.Version != request.ExpectedExecutionVersion &&
            snapshot.Admission.Phase != ExecutionAdmissionPhase.Activated)
            return Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.version_conflict", snapshot);
        return null;
    }

    private static ExecutionAdmissionTransitionResult FromWrite(
        ExecutionAdmissionWriteResult write,
        ExecutionAdmissionDisposition success) => write.Outcome switch
        {
            ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent =>
                new(success, Array.Empty<ExecutionAdmissionIssue>(), write.Claim, write.Snapshot),
            ExecutionAdmissionWriteOutcome.NotFound =>
                Issue(ExecutionAdmissionDisposition.Unknown,
                    "execution.admission_unavailable", write.Snapshot),
            _ => Issue(ExecutionAdmissionDisposition.Conflict,
                "execution.admission_cas_conflict", write.Snapshot)
        };

    private static bool ReadyReceiptMatches(
        ExecutionAdmissionReadyReceipt? receipt,
        ExecutionAdmissionReadyRequest request) =>
        receipt is not null && receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool ActivationReceiptMatches(
        ExecutionActivationReceipt? receipt,
        ExecutionAdmissionActivationRequest request) =>
        receipt is not null && receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId && receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static ExecutionAdmissionDisposition Map(AgentExecutionResumeDisposition disposition) =>
        disposition switch
        {
            AgentExecutionResumeDisposition.NeedApproval => ExecutionAdmissionDisposition.NeedApproval,
            AgentExecutionResumeDisposition.NeedReconciliation => ExecutionAdmissionDisposition.NeedReconciliation,
            AgentExecutionResumeDisposition.Conflict or AgentExecutionResumeDisposition.NeedHumanInput =>
                ExecutionAdmissionDisposition.Conflict,
            _ => ExecutionAdmissionDisposition.Unknown
        };

    private static ExecutionAdmissionDisposition Choose(IReadOnlyList<ExecutionAdmissionIssue> issues)
    {
        foreach (ExecutionAdmissionDisposition disposition in new[]
                 { ExecutionAdmissionDisposition.NeedReconciliation,
                   ExecutionAdmissionDisposition.Conflict,
                   ExecutionAdmissionDisposition.Unknown,
                   ExecutionAdmissionDisposition.NeedApproval })
            if (issues.Any(issue => issue.Disposition == disposition)) return disposition;
        return ExecutionAdmissionDisposition.Unknown;
    }

    private static void Add(
        ICollection<ExecutionAdmissionIssue> issues,
        ExecutionAdmissionDisposition disposition,
        string code) => issues.Add(new(disposition, code));

    private static ExecutionAdmissionTransitionResult Result(
        ExecutionAdmissionDisposition disposition,
        AgentExecutionSnapshot snapshot,
        IReadOnlyList<ExecutionAdmissionIssue>? issues = null) =>
        new(disposition, issues ?? Array.Empty<ExecutionAdmissionIssue>(),
            snapshot.Admission, snapshot);

    private static ExecutionAdmissionTransitionResult Issue(
        ExecutionAdmissionDisposition disposition,
        string code,
        AgentExecutionSnapshot? snapshot = null) =>
        new(disposition, new[] { new ExecutionAdmissionIssue(disposition, code) },
            snapshot?.Admission, snapshot);

    private static async Task<T?> ReadAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return default;
        }
    }
}
