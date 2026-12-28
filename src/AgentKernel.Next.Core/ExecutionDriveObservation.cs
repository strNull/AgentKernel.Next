using System.Text.Json;
using System.Text.Json.Serialization;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Exact current delivery observation. Never admission, scheduling, or effect permission.</summary>
internal sealed class ExecutionDriveObservation(IAgentExecutionStore executions,
    IAgentRunJobStore? jobs, IToolExecutionStateStore? tools)
{
    private static readonly JsonSerializerOptions ObservationJson = CreateObservationJson();
    public async Task<AgentExecutionDriveSnapshot?> ReadAsync(AgentExecutionScope scope, string id,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        AgentExecutionDriveSnapshot projection = new(scope, id, 0, AgentExecutionDriveObservationState.Unknown);
        try
        {
            AgentExecutionSnapshot? current = await executions.GetAsync(scope, id, cancellationToken);
            if (current is null) return null;
            if (current.Scope != scope || current.Record.AgentExecutionId != id)
                return Unknown(projection, "drive.scope_unproven");
            projection = projection with { ExecutionVersion = current.Record.Version };
            if (!ExecutionIterationBudgetRules.ValidateSnapshot(current) || !ManagedExternalInputRules.ValidateState(current))
                return Unknown(projection, "drive.budget_state_invalid");
            projection = projection with { IterationBudget = current.IterationBudget };

            ExecutionContinuationRecord? continuation = current.Continuations.OrderByDescending(x => x.BoundExecutionVersion).FirstOrDefault();
            ExecutionStartRecord? start = continuation is null ? current.Start : null;
            ExecutionContinuationPlan? plan = continuation?.Plan ?? start?.Plan;
            if ((continuation is not null && !AgentExecutionContinuationCoordinator.PayloadIsValid(current, continuation)) ||
                (start is not null && !AgentExecutionStartCoordinator.PayloadIsValid(current, start)))
                return Unknown(projection, "drive.source_unproven");
            long? boundVersion = continuation?.BoundExecutionVersion ?? start?.BoundExecutionVersion;
            if (boundVersion > current.Record.Version || current.Continuations.GroupBy(x => x.BoundExecutionVersion).Any(x => x.Count() != 1))
                return Unknown(projection, "drive.bound_version_unproven");
            string? sourceId = continuation?.RequestId ?? start?.RequestId;
            ExecutionBudgetActivationOrigin? origin = continuation is not null ? continuation.Intent switch
            {
                ExecutionContinuationIntent.NormalResume => ExecutionBudgetActivationOrigin.ExplicitNormalResume,
                ExecutionContinuationIntent.ApprovalContinuation => ExecutionBudgetActivationOrigin.ApprovalContinuation,
                ExecutionContinuationIntent.BudgetSegment => ExecutionBudgetActivationOrigin.BudgetSegment,
                ExecutionContinuationIntent.VerificationFeedback => ExecutionBudgetActivationOrigin.VerificationFeedback,
                ExecutionContinuationIntent.ExternalInputContinuation => ExecutionBudgetActivationOrigin.ExternalInputContinuation,
                _ => null
            } : start is not null ? ExecutionBudgetActivationOrigin.InitialStart : null;
            ExecutionAdmissionClaim? claim = current.Admission;
            string? admissionId = plan?.AdmissionId ?? claim?.AdmissionId;
            projection = projection with
            {
                Origin = origin, SourceRequestId = sourceId, CurrentAdmissionId = admissionId,
                CurrentActivationId = plan?.ActivationId ?? claim?.ActivationReceipt?.ActivationId,
                RunId = plan?.RunId ?? claim?.RunId,
                BudgetSegment = admissionId is null ? null : ExecutionIterationBudgetRules.CreateSegmentProof(current, admissionId),
                VerificationFeedback = admissionId is null ? null :
                    ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(current, admissionId),
                PreviousSettledBoundary = SettledBoundary(current)
            };

            // A newly bound successor is current even while the old Admission/Job is still retained.
            if (plan is not null && claim?.AdmissionId != plan.AdmissionId)
            {
                if (jobs is null || !await SubmittedExecutionDeliveryObservation.ProvesNoEarlyDeliveryAsync(
                    current, plan, sourceId!, boundVersion!.Value, continuation?.PredecessorExitReceiptId,
                    ActivationKind(continuation?.Intent),
                    jobs, token => executions.GetAsync(scope, id, token), cancellationToken))
                    return Unknown(projection, "drive.pending_delivery_unproven");
                return Bound(projection, current, plan.RunId);
            }
            if (claim is null)
            {
                if (current.ExitReceipts.Count != 0 || current.AcceptedExitReceipt is not null ||
                    current.References.RunIds.Count != 0 || current.References.JobIds.Count != 0)
                    return Unknown(projection, "drive.delivery_history_unproven");
                return await StableExecutionAsync(current, cancellationToken)
                    ? projection with { ObservationState = AgentExecutionDriveObservationState.NoDelivery }
                    : Unknown(projection, "drive.observation_changed");
            }
            if (!ClaimMatches(current, claim, plan)) return Unknown(projection, "drive.admission_unproven");
            ExecutionActivationReceipt? activation = claim.ActivationReceipt;
            ExecutionActivationEntryReceipt? entry = claim.EntryReceipt;
            if (entry is null)
            {
                if (plan is not null && jobs is not null)
                {
                    string pendingId = PlannedJobId(current, claim, plan, continuation);
                    if (!await StableAbsenceAsync(current, pendingId, cancellationToken))
                        return Unknown(projection, "drive.pending_delivery_unproven");
                }
                else if (plan is not null || !await StableExecutionAsync(current, cancellationToken))
                    return Unknown(projection, "drive.pending_delivery_unproven");
                return Bound(projection, current, claim.RunId);
            }
            if (activation is null || !EntryMatches(current, claim, activation, entry) || jobs is null)
                return Unknown(projection, "drive.entry_unproven");
            projection = projection with { EntryReceipt = entry };
            if (entry.DeliveryKind != ExecutionActivationDeliveryKind.Job)
                return Unknown(projection, "drive.non_job_delivery");
            AgentRunJobDescriptor? job = await jobs.GetAsync(entry.DeliveryId, cancellationToken);
            AgentRunJobPayload? payload = await jobs.GetPayloadAsync(entry.DeliveryId, cancellationToken);
            AgentRunResult? result = await jobs.GetResultAsync(entry.DeliveryId, cancellationToken);
            if (job is null && payload is null && result is null)
                return await StableAbsenceAsync(current, entry.DeliveryId, cancellationToken)
                    ? Bound(projection, current, claim.RunId) : Unknown(projection, "drive.observation_changed");
            if (job is null || payload is null || !JobMatches(current, claim, activation, entry, job, payload, start, continuation))
                return Unknown(projection, "drive.delivery_unproven");
            if (!ResultMatches(current, entry, job, result)) return Unknown(projection, "drive.result_unproven");
            ExecutionDeliveryResult observed = await SubmittedExecutionDeliveryObservation.ReadAsync(current, claim.AdmissionId,
                continuation?.PredecessorExitReceiptId, job, tools,
                token => executions.GetAsync(scope, id, token), token => jobs.GetAsync(entry.DeliveryId, token), cancellationToken);
            if (observed.Disposition != AgentExecutionContinuationDisposition.JobSubmitted)
                return Unknown(projection, "drive.authority_unproven");
            AgentExecutionSnapshot? again = await executions.GetAsync(scope, id, cancellationToken);
            AgentRunJobDescriptor? jobAgain = await jobs.GetAsync(entry.DeliveryId, cancellationToken);
            AgentRunJobPayload? payloadAgain = await jobs.GetPayloadAsync(entry.DeliveryId, cancellationToken);
            AgentRunResult? resultAgain = await jobs.GetResultAsync(entry.DeliveryId, cancellationToken);
            if (!Same(current, again) || !Same(job, jobAgain) || !Same(payload, payloadAgain) || !Same(result, resultAgain))
                return Unknown(projection, "drive.observation_changed");
            return projection with { ObservationState = AgentExecutionDriveObservationState.Submitted, CurrentJob = job, CurrentRunResult = result };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Do not expose exception text: store errors may contain paths or request content.
            return Unknown(projection, "drive.observation_unavailable");
        }
    }

    private static bool ClaimMatches(AgentExecutionSnapshot current, ExecutionAdmissionClaim claim, ExecutionContinuationPlan? plan) =>
        claim.Scope == current.Scope && claim.AgentExecutionId == current.Record.AgentExecutionId &&
        claim.ExecutionVersion <= current.Record.Version && Enum.IsDefined(claim.Phase) &&
        (plan is null || claim.AdmissionId == plan.AdmissionId && claim.RunId == plan.RunId &&
            (claim.ActivationReceipt is null || claim.ActivationReceipt.ActivationId == plan.ActivationId));

    private static bool EntryMatches(AgentExecutionSnapshot current, ExecutionAdmissionClaim claim,
        ExecutionActivationReceipt activation, ExecutionActivationEntryReceipt entry) =>
        activation.AgentExecutionId == current.Record.AgentExecutionId && activation.AdmissionId == claim.AdmissionId &&
        activation.AdmissionGeneration == claim.ExecutionVersion && activation.RunId == claim.RunId &&
        activation.PrimaryThreadId == current.Record.PrimaryThreadId && Enum.IsDefined(activation.Kind) &&
        activation.ExecutionVersion > claim.ExecutionVersion && entry.ExecutionVersion > activation.ExecutionVersion &&
        entry.ExecutionVersion <= current.Record.Version && entry.AgentExecutionId == current.Record.AgentExecutionId &&
        entry.AdmissionId == claim.AdmissionId && entry.AdmissionGeneration == claim.ExecutionVersion &&
        entry.RunId == claim.RunId && entry.ActivationId == activation.ActivationId && entry.PayloadIdentity == activation.PayloadIdentity &&
        !string.IsNullOrWhiteSpace(entry.DeliveryId) && Enum.IsDefined(entry.DeliveryKind);

    private static bool JobMatches(AgentExecutionSnapshot current, ExecutionAdmissionClaim claim,
        ExecutionActivationReceipt activation, ExecutionActivationEntryReceipt entry, AgentRunJobDescriptor job,
        AgentRunJobPayload payload, ExecutionStartRecord? start, ExecutionContinuationRecord? continuation)
    {
        AgentExecutionActivationFence expected = AgentExecutionActivationFence.FromReceipt(activation) with
        { StartRequestId = start?.RequestId, ContinuationRequestId = continuation?.RequestId };
        AgentExecutionActivationFence? actual = payload.RunRequest?.Options?.ExecutionAdmission ?? payload.ApprovalResumeRequest?.ExecutionAdmission ??
            payload.ExternalInputResumeRequest?.ExecutionAdmission;
        AgentRunJobKind kind = activation.Kind switch
        {
            ExecutionActivationKind.Run => AgentRunJobKind.Run,
            ExecutionActivationKind.ApprovalResume => AgentRunJobKind.ResumeApproval,
            ExecutionActivationKind.ExternalInputResume => AgentRunJobKind.ResumeExternalInput,
            _ => (AgentRunJobKind)(-1)
        };
        string expectedId = kind switch
        {
            AgentRunJobKind.Run => claim.RunId,
            AgentRunJobKind.ResumeApproval => ExecutionContinuationRules.CreateApprovalResumeJobId(
                expected, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId),
            AgentRunJobKind.ResumeExternalInput => ExecutionContinuationRules.CreateExternalInputResumeJobId(
                expected, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId),
            _ => string.Empty
        };
        if (entry.DeliveryId != expectedId || job.JobId != expectedId || payload.JobId != expectedId ||
            job.Kind != kind || payload.Kind != kind || !Enum.IsDefined(job.Status) ||
            job.SessionId != current.Scope.SessionId || job.ThreadId != current.Record.PrimaryThreadId || job.AgentId != current.Scope.AgentId ||
            payload.Agent.AgentId != current.Scope.AgentId || !Same(actual, expected)) return false;
        string identity;
        if (kind == AgentRunJobKind.Run)
        {
            if (payload.RunRequest is not { } run || payload.ApprovalResumeRequest is not null || payload.ExternalInputResumeRequest is not null ||
                run.SessionId != current.Scope.SessionId || run.ThreadId != current.Record.PrimaryThreadId || run.Options?.RunId != claim.RunId) return false;
            identity = AgentExecutionActivationPayloadIdentity.ForRun(payload.Agent, run);
        }
        else if (kind == AgentRunJobKind.ResumeApproval)
        {
            if (payload.ApprovalResumeRequest is not { } approval || payload.RunRequest is not null || payload.ExternalInputResumeRequest is not null ||
                approval.SessionId != current.Scope.SessionId || approval.ThreadId != current.Record.PrimaryThreadId ||
                approval.ApprovalId != activation.ApprovalId) return false;
            identity = AgentExecutionActivationPayloadIdentity.ForApprovalResume(payload.Agent, approval);
        }
        else if (kind == AgentRunJobKind.ResumeExternalInput)
        {
            if (payload.ExternalInputResumeRequest is not { } external || payload.RunRequest is not null ||
                payload.ApprovalResumeRequest is not null || activation.ApprovalId is not null ||
                external.SessionId != current.Scope.SessionId || external.ThreadId != current.Record.PrimaryThreadId)
                return false;
            identity = AgentExecutionActivationPayloadIdentity.ForExternalInputResume(payload.Agent, external);
        }
        else return false;
        AgentRunJobPayload? source = continuation is not null
            ? current.ContinuationPayloads.Single(x => x.RequestId == continuation.RequestId).Payload
            : start is not null ? current.StartPayload!.Payload : null;
        return identity == activation.PayloadIdentity && (source is null || AgentExecutionContinuationCoordinator.PayloadMatches(source, payload));
    }

    private static bool ResultMatches(AgentExecutionSnapshot current, ExecutionActivationEntryReceipt entry,
        AgentRunJobDescriptor job, AgentRunResult? result)
    {
        if (result is null) return job.Status is not (AgentRunJobStatus.Completed or AgentRunJobStatus.WaitingForApproval or AgentRunJobStatus.WaitingForExternalInput) &&
            (job.Status != AgentRunJobStatus.Failed || job.Error is not null);
        if (job.Status is AgentRunJobStatus.Queued or AgentRunJobStatus.Running ||
            result.Session.SessionId != current.Scope.SessionId || result.Thread.ThreadId != current.Record.PrimaryThreadId ||
            result.Checkpoint is { } checkpoint &&
                checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) != entry.RunId) return false;
        RunExitReceipt? exit = current.AcceptedExitReceipt?.AdmissionId == entry.AdmissionId ? current.AcceptedExitReceipt : null;
        if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
        {
            if (result.PendingExternalInput is not { } pending ||
                ManagedExternalInputRules.Find(current, pending.RequestId) is not { } input ||
                input.SourceAdmissionId != entry.AdmissionId || input.SourceAdmissionGeneration != entry.AdmissionGeneration ||
                input.SourceActivationId != entry.ActivationId || pending.RunId != entry.RunId ||
                !Same(pending, input.Request) || result.IsCompleted ||
                exit?.Classification != ExecutionExitClassification.WaitingForHumanInput ||
                exit.ControlReference != new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, pending.RequestId))
                return false;
        }
        return exit?.CheckpointBinding is not { } binding || result.Checkpoint is { } actual &&
            actual.CheckpointId == binding.CheckpointId && ExecutionCheckpointIdentity.Compute(actual) == binding.CanonicalDigest;
    }

    private static string PlannedJobId(AgentExecutionSnapshot current, ExecutionAdmissionClaim claim,
        ExecutionContinuationPlan plan, ExecutionContinuationRecord? continuation)
    {
        ExecutionActivationKind kind = ActivationKind(continuation?.Intent);
        if (kind == ExecutionActivationKind.Run) return plan.RunId;
        AgentExecutionActivationFence fence = new(current.Record.AgentExecutionId, plan.AdmissionId,
            claim.ExecutionVersion, 0, plan.RunId, plan.ActivationId, plan.ActivationPayloadIdentity, current.Record.PrimaryThreadId,
            kind);
        return kind == ExecutionActivationKind.ExternalInputResume
            ? ExecutionContinuationRules.CreateExternalInputResumeJobId(fence, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId)
            : ExecutionContinuationRules.CreateApprovalResumeJobId(fence, current.Scope.SessionId, current.Scope.AgentId, current.Record.PrimaryThreadId);
    }

    private static ExecutionActivationKind ActivationKind(ExecutionContinuationIntent? intent) => intent switch
    {
        ExecutionContinuationIntent.ApprovalContinuation => ExecutionActivationKind.ApprovalResume,
        ExecutionContinuationIntent.ExternalInputContinuation => ExecutionActivationKind.ExternalInputResume,
        _ => ExecutionActivationKind.Run
    };

    private async Task<bool> StableAbsenceAsync(AgentExecutionSnapshot current, string jobId, CancellationToken cancellationToken) =>
        jobs is not null && await jobs.GetAsync(jobId, cancellationToken) is null &&
        await jobs.GetPayloadAsync(jobId, cancellationToken) is null && await jobs.GetResultAsync(jobId, cancellationToken) is null &&
        await StableExecutionAsync(current, cancellationToken) && await jobs.GetAsync(jobId, cancellationToken) is null &&
        await jobs.GetPayloadAsync(jobId, cancellationToken) is null && await jobs.GetResultAsync(jobId, cancellationToken) is null;

    private async Task<bool> StableExecutionAsync(AgentExecutionSnapshot current, CancellationToken cancellationToken) =>
        Same(current, await executions.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken));

    private static RunExitReceipt? SettledBoundary(AgentExecutionSnapshot current) =>
        current.AcceptedExitReceipt is { } exit && exit.Classification != ExecutionExitClassification.UnsettledEffect &&
        exit.AgentExecutionId == current.Record.AgentExecutionId && Enum.IsDefined(exit.Classification) &&
        exit.CommittedExecutionVersion == exit.ExpectedExecutionVersion + 1 && exit.CommittedExecutionVersion <= current.Record.Version &&
        exit.CheckpointBinding is { } binding && binding.PrimaryThreadId == current.Record.PrimaryThreadId &&
        binding.SourceRunId == exit.RunId && binding.ActivationId == exit.ActivationId &&
        exit.AuthoritySeal.BlockingReferenceIds.Count == 0 && exit.AuthoritySeal.References.AssociationsComplete &&
        current.ExitReceipts.Count(x => x.ExitReceiptId == exit.ExitReceiptId && Same(x, exit)) == 1 ? exit : null;

    private static AgentExecutionDriveSnapshot Bound(AgentExecutionDriveSnapshot projection, AgentExecutionSnapshot current, string runId) =>
        projection with { ObservationState = AgentExecutionDriveObservationState.Bound,
            PendingReservation = current.IterationBudget?.Reservations.SingleOrDefault(x => x.RunId == runId), CurrentJob = null, CurrentRunResult = null };

    private static AgentExecutionDriveSnapshot Unknown(AgentExecutionDriveSnapshot projection, string issue) =>
        projection with { ObservationState = AgentExecutionDriveObservationState.Unknown, CurrentJob = null, CurrentRunResult = null, Issues = [issue] };

    private static bool Same<T>(T? left, T? right) =>
        JsonSerializer.Serialize(left, ObservationJson) == JsonSerializer.Serialize(right, ObservationJson);

    private static JsonSerializerOptions CreateObservationJson()
    {
        JsonSerializerOptions options = new();
        options.Converters.Add(new MessagePartObservationConverter());
        return options;
    }

    // Full-content comparison remains private; only typed issue codes leave this reader.
    private sealed class MessagePartObservationConverter : JsonConverter<MessagePart>
    {
        public override MessagePart Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Observation identity is write-only.");
        public override void Write(Utf8JsonWriter writer, MessagePart value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}
