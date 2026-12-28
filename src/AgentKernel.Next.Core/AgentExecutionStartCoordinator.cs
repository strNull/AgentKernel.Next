using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>First-start binding is distinct from continuation; only the delivery pipeline is shared.</summary>
internal sealed class AgentExecutionStartCoordinator(IAgentExecutionStartStore store,
    AgentExecutionAdmissionCoordinator admission, IAgentRunJobStore jobs, IAgentRunJobRunner runner,
    IToolExecutionStateStore? tools, ExecutionBudgetAuthority? budgetAuthority = null,
    bool managedInputAvailable = false)
{
    private const string Schema = "execution-start-v1";
    internal Func<ExecutionContinuationStage, Task>? Observer { get; set; }

    internal async Task<AgentExecutionStartResult> StartAsync(AgentExecutionStartRequest request, CancellationToken cancellationToken)
    {
        try { return await StartCoreAsync(request, cancellationToken); }
        catch (Exception e) when (e is not OperationCanceledException && e is not ArgumentException)
        { return Failure(e is InvalidOperationException ? AgentExecutionContinuationDisposition.Conflict : AgentExecutionContinuationDisposition.Unknown, "start.operation_unproven"); }
    }

    private async Task<AgentExecutionStartResult> StartCoreAsync(AgentExecutionStartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.StartRequestId) || string.IsNullOrWhiteSpace(request.AgentExecutionId) ||
            request.ExpectedExecutionVersion < 1 || request.Agent is null || request.RunRequest is null ||
            request.RunRequest.Options?.ExecutionAdmission is not null || request.RunRequest.Options?.RunId is not null ||
            request.RunRequest.Options?.VerificationFeedbackRef is not null ||
            request.RunRequest.Options?.GoalContinuity is { MaxAssessments: < 1 or > 8 } ||
            request.RunRequest.ContextRequest is not null || request.RunRequest.UserMessage.Parts.Any(p => p is not TextMessagePart) ||
            request.RunRequest.SessionId != request.Scope.SessionId || request.Agent.AgentId != request.Scope.AgentId)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.request_invalid");
        if (!ExecutionStageHandoffRules.ValidateRunOptions(request.RunRequest.Options))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.stage_handoff_enrollment_invalid");
        if (!GoalContinuityObservationProjectionRules.ValidateRunOptions(request.RunRequest.Options))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.observation_projection_enrollment_invalid");
        var frozen = JsonSerializer.Deserialize<ExecutionContinuationPayload>(JsonSerializer.Serialize(new ExecutionContinuationPayload(
            request.StartRequestId, new(request.StartRequestId, AgentRunJobKind.Run, request.Agent, request.RunRequest))))!.Payload;
        request = request with { Agent = frozen.Agent, RunRequest = frozen.RunRequest! };
        string fingerprint = Fingerprint(request);
        AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
        if (current is null) return Failure(AgentExecutionContinuationDisposition.Unknown, "start.execution_unavailable");
        if (!ExecutionIterationBudgetRules.ValidateSnapshot(current))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.budget_state_invalid");
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "execution.terminal", current.Start);
        if (current.Record.PrimaryThreadId != request.RunRequest.ThreadId)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.thread_mismatch");
        if (request.RunRequest.Options?.ManagedExternalInput is { } inputPolicy &&
            (!managedInputAvailable || inputPolicy != ManagedExternalInputPolicy.TextV1 ||
             store is not IAgentExecutionExternalInputStore || !ReferenceEquals(store, jobs) ||
             runner is not IManagedExternalInputJobRunner))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.external_input_capability_unavailable");
        if (current.Start is { } existing && (existing.RequestId != request.StartRequestId || existing.Fingerprint != fingerprint))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.request_conflict", existing);
        if (current.Start is null)
        {
            if (current.Record.Version != request.ExpectedExecutionVersion)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "start.version_conflict");
            var issues = await admission.InspectFreshStartAsync(current, cancellationToken);
            if (issues.Count > 0) return AuthorityFailure(issues);
            string runId = Guid.NewGuid().ToString("N");
            var plan = new ExecutionContinuationPlan(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), runId)
            { ActivationPayloadIdentity = AgentExecutionActivationPayloadIdentity.ForRun(request.Agent,
                request.RunRequest with { Options = (request.RunRequest.Options ?? new()) with { RunId = runId } }) };
            bool optedIn = request.RunRequest.Options?.ExecutionIterationBudget is not null;
            if (optedIn && (budgetAuthority is null || store is not IAgentExecutionIterationBudgetStore))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "start.budget_authority_unavailable");
            ExecutionBudgetBinding? budgetBinding = budgetAuthority is null ? null :
                await budgetAuthority.BindStartAsync(current, request, plan, fingerprint, cancellationToken);
            var bound = await store.TryBindStartAsync(new(request.StartRequestId, request.Scope, request.AgentExecutionId,
                request.ExpectedExecutionVersion, fingerprint, GoalContinuityObservationProjectionRules.StartSchema(ExecutionStageHandoffRules.StartSchema(ManagedExternalInputRules.StartSchema(
                    optedIn ? ExecutionIterationBudgetRules.GetStartSchema(request.RunRequest.Options!.ExecutionIterationBudget!) : Schema,
                    request.RunRequest.Options?.ManagedExternalInput), request.RunRequest.Options?.StageHandoff),
                    request.RunRequest.Options?.GoalContinuity?.ObservationProjection), plan, frozen)
                { BudgetBinding = budgetBinding }, cancellationToken);
            current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (current?.Start is not { } owner || owner.RequestId != request.StartRequestId || owner.Fingerprint != fingerprint)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "start.bind_conflict");
            await ObserveAsync(ExecutionContinuationStage.Bound);
        }
        var operation = current.Start!;
        var submitted = await ReadSubmittedAsync(current, operation, cancellationToken);
        if (submitted is not null) return submitted;
        if (!PayloadIsValid(current, operation)) return Failure(AgentExecutionContinuationDisposition.Conflict, "start.persisted_payload_changed", operation);
        if (current.IterationBudget is not null)
        {
            if (budgetAuthority is null)
                return Failure(AgentExecutionContinuationDisposition.Conflict, "start.budget_authority_unavailable", operation);
            await budgetAuthority.VerifyOperationAsync(current, operation.RequestId, cancellationToken);
        }
        if (current.Admission is null)
        {
            var issues = await admission.InspectFreshStartAsync(current, cancellationToken);
            if (issues.Count > 0) return AuthorityFailure(issues, operation);
            var reserved = await store.TryReserveAdmissionAsync(new(current.Scope, operation.AgentExecutionId,
                current.Record.Version, operation.Plan.AdmissionId, operation.Plan.RunId) { StartRequestId = operation.RequestId }, cancellationToken);
            if (reserved.Outcome is not (ExecutionAdmissionWriteOutcome.Reserved or ExecutionAdmissionWriteOutcome.Idempotent))
                return Failure(AgentExecutionContinuationDisposition.Conflict, "start.reserve_conflict", operation);
            current = reserved.Snapshot!;
            await ObserveAsync(ExecutionContinuationStage.Reserved);
        }
        if (current.Admission?.AdmissionId != operation.Plan.AdmissionId)
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.admission_conflict", operation);
        var delivery = await new AgentExecutionDeliveryPipeline(store, admission, runner).DeliverAsync(current,
            operation.Plan, current.StartPayload!.Payload, null, operation.RequestId,
            async (snapshot, token) =>
            {
                var found = await ReadSubmittedAsync(snapshot, operation, token);
                return found is null ? null : new ExecutionDeliveryResult(found.Disposition, found.Issues, found.Job);
            }, ObserveAsync, cancellationToken);
        return new(delivery.Disposition, delivery.Issues, operation, delivery.Job);
    }

    internal async Task<AgentExecutionStartResult> DiagnoseAsync(AgentExecutionScope scope, string executionId,
        string requestId, CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        try
        {
            var current = await store.GetAsync(scope, executionId, cancellationToken);
            if (current?.Start is not { } operation || operation.RequestId != requestId)
                return Failure(AgentExecutionContinuationDisposition.Unknown, "start.request_unavailable");
            return await ReadSubmittedAsync(current, operation, cancellationToken) ??
                Failure(AgentExecutionContinuationDisposition.Unknown, "start.explicit_reentry_required", operation);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { return Failure(AgentExecutionContinuationDisposition.Unknown, "start.diagnosis_unavailable"); }
    }

    private async Task<AgentExecutionStartResult?> ReadSubmittedAsync(AgentExecutionSnapshot current,
        ExecutionStartRecord operation, CancellationToken cancellationToken)
    {
        if (!PayloadIsValid(current, operation)) return Failure(AgentExecutionContinuationDisposition.Conflict, "start.persisted_payload_changed", operation);
        ExecutionAdmissionClaim? claim = current.Admission?.AdmissionId == operation.Plan.AdmissionId ? current.Admission : null;
        RunExitReceipt? history = current.ExitReceipts.SingleOrDefault(x => x.AdmissionId == operation.Plan.AdmissionId);
        long? generation = claim?.ExecutionVersion ?? history?.AdmissionGeneration;
        if (generation is null)
            return await SubmittedExecutionDeliveryObservation.ProvesNoEarlyDeliveryAsync(current, operation.Plan,
                operation.RequestId, operation.BoundExecutionVersion, null, ExecutionActivationKind.Run, jobs,
                token => store.GetAsync(current.Scope, operation.AgentExecutionId, token), cancellationToken)
                ? null : Failure(AgentExecutionContinuationDisposition.Unknown, "start.delivery_unproven", operation);
        AgentRunJobDescriptor? job;
        AgentRunJobPayload? actual;
        try { job = await jobs.GetAsync(operation.Plan.RunId, cancellationToken); actual = await jobs.GetPayloadAsync(operation.Plan.RunId, cancellationToken); }
        catch (Exception e) when (e is not OperationCanceledException)
        { return Failure(AgentExecutionContinuationDisposition.Unknown, "start.job_unreadable", operation); }
        if (job is null && actual is null) return null;
        if (job is null || actual is null) return Failure(AgentExecutionContinuationDisposition.Unknown, "start.job_incomplete", operation);
        AgentRunJobPayload source = current.StartPayload!.Payload;
        var fence = actual.RunRequest?.Options?.ExecutionAdmission;
        if (job.JobId != operation.Plan.RunId || actual.JobId != operation.Plan.RunId || job.Kind != AgentRunJobKind.Run ||
            actual.Kind != AgentRunJobKind.Run || job.AgentId != operation.Scope.AgentId || job.SessionId != operation.Scope.SessionId ||
            job.ThreadId != current.Record.PrimaryThreadId || fence is null || fence.StartRequestId != operation.RequestId ||
            fence.ContinuationRequestId is not null || fence.AgentExecutionId != operation.AgentExecutionId ||
            fence.AdmissionId != operation.Plan.AdmissionId || fence.AdmissionGeneration != generation || fence.RunId != operation.Plan.RunId ||
            fence.ActivationId != operation.Plan.ActivationId || fence.PrimaryThreadId != current.Record.PrimaryThreadId ||
            fence.Kind != ExecutionActivationKind.Run || fence.ApprovalId is not null ||
            fence.PayloadIdentity != operation.Plan.ActivationPayloadIdentity ||
            !AgentExecutionContinuationCoordinator.PayloadMatches(source, actual) ||
            AgentExecutionActivationPayloadIdentity.ForRun(actual.Agent, actual.RunRequest!) != operation.Plan.ActivationPayloadIdentity ||
            (claim is not null && (claim.EntryReceipt?.DeliveryId != operation.Plan.RunId || claim.EntryReceipt.DeliveryKind != ExecutionActivationDeliveryKind.Job ||
                claim.EntryReceipt.PayloadIdentity != operation.Plan.ActivationPayloadIdentity || claim.ActivationReceipt?.ExecutionVersion != fence.ExecutionVersion ||
                claim.ActivationReceipt.ActivationId != operation.Plan.ActivationId)) ||
            (history is not null && (history.ActivationId != operation.Plan.ActivationId || history.RunId != operation.Plan.RunId)))
            return Failure(AgentExecutionContinuationDisposition.Conflict, "start.job_identity_conflict", operation);
        ExecutionDeliveryResult observation = await SubmittedExecutionDeliveryObservation.ReadAsync(
            current, operation.Plan.AdmissionId, null, job, tools,
            token => store.GetAsync(current.Scope, operation.AgentExecutionId, token),
            token => jobs.GetAsync(operation.Plan.RunId, token), cancellationToken);
        return new(observation.Disposition, observation.Issues, operation, observation.Job);
    }

    internal static bool PayloadIsValid(AgentExecutionSnapshot current, ExecutionStartRecord operation) =>
        ExecutionIterationBudgetRules.ValidateSnapshot(current) &&
        ManagedExternalInputRules.ValidateState(current) &&
        operation.Schema == GoalContinuityObservationProjectionRules.StartSchema(ExecutionStageHandoffRules.StartSchema(ManagedExternalInputRules.StartSchema(
            current.IterationBudget is null ? Schema : ExecutionIterationBudgetRules.GetStartSchema(current.IterationBudget.Policy),
            current.ManagedExternalInputs?.Policy), ExecutionStageHandoffRules.GetPolicy(current)),
            GoalContinuityObservationProjectionRules.GetPolicy(current)) &&
        current.StartPayload?.RequestId == operation.RequestId &&
        current.StartPayload.Payload.RunRequest is { } run &&
        Fingerprint(new(operation.Scope, operation.AgentExecutionId, operation.RequestId,
            operation.ExpectedExecutionVersion, current.StartPayload.Payload.Agent, run)) == operation.Fingerprint;

    private static string Fingerprint(AgentExecutionStartRequest request)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { request.Scope, request.AgentExecutionId,
            request.StartRequestId, request.ExpectedExecutionVersion, Payload = new ExecutionContinuationPayload(request.StartRequestId,
                new(request.StartRequestId, AgentRunJobKind.Run, request.Agent, request.RunRequest)) }));
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) AgentExecutionContinuationCoordinator.WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
    private Task ObserveAsync(ExecutionContinuationStage stage) => Observer?.Invoke(stage) ?? Task.CompletedTask;
    private static AgentExecutionStartResult AuthorityFailure(IReadOnlyList<ExecutionAdmissionIssue> issues, ExecutionStartRecord? operation = null) =>
        new(issues.Any(x => x.Disposition == ExecutionAdmissionDisposition.NeedReconciliation) ? AgentExecutionContinuationDisposition.NeedReconciliation :
            issues.Any(x => x.Disposition == ExecutionAdmissionDisposition.Conflict) ? AgentExecutionContinuationDisposition.Conflict :
            AgentExecutionContinuationDisposition.Unknown, issues.Select(x => x.Code).ToArray(), operation);
    private static AgentExecutionStartResult Failure(AgentExecutionContinuationDisposition disposition, string code,
        ExecutionStartRecord? operation = null) => new(disposition, [code], operation);
}
