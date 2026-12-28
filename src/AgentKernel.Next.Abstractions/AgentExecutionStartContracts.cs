using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Durable bootstrap ownership. It grants no Job, Approval or Tool authority.</summary>
public sealed record ExecutionStartRecord(string RequestId, AgentExecutionScope Scope,
    string AgentExecutionId, long ExpectedExecutionVersion, string Fingerprint, string Schema,
    ExecutionContinuationPlan Plan, long BoundExecutionVersion, DateTimeOffset CreatedAt);
public sealed record ExecutionStartBindRequest(string RequestId, AgentExecutionScope Scope,
    string AgentExecutionId, long ExpectedExecutionVersion, string Fingerprint, string Schema,
    ExecutionContinuationPlan Plan, AgentRunJobPayload Payload)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionBudgetBinding? BudgetBinding { get; init; }
}
public enum ExecutionStartWriteOutcome { Bound, Idempotent, Conflict, NotFound }
public sealed record ExecutionStartWriteResult(ExecutionStartWriteOutcome Outcome,
    ExecutionStartRecord? Start = null, AgentExecutionSnapshot? Snapshot = null);
public interface IAgentExecutionStartStore : IAgentExecutionBoundaryStore
{
    Task<ExecutionStartWriteResult> TryBindStartAsync(ExecutionStartBindRequest request, CancellationToken cancellationToken = default);
    Task<ExecutionStartRecord?> GetStartAsync(AgentExecutionScope scope, string agentExecutionId, string requestId, CancellationToken cancellationToken = default);
}

public static class ExecutionStartRules
{
    public static ExecutionStartWriteResult Bind(AgentExecutionSnapshot current, ExecutionStartBindRequest request)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (new[] { request.RequestId, request.AgentExecutionId, request.Fingerprint, request.Schema,
            request.Plan.AdmissionId, request.Plan.ActivationId, request.Plan.RunId, request.Plan.ActivationPayloadIdentity }.Any(string.IsNullOrWhiteSpace) ||
            request.ExpectedExecutionVersion < 1) throw new ArgumentException("Complete Start identity required.", nameof(request));
        if (current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId) return new(ExecutionStartWriteOutcome.NotFound);
        ManagedExternalInputPolicy? inputPolicy = request.Payload.RunRequest?.Options?.ManagedExternalInput;
        ExecutionStageHandoffPolicy? stageHandoffPolicy = request.Payload.RunRequest?.Options?.StageHandoff;
        GoalContinuityObservationProjectionPolicy? projectionPolicy = request.Payload.RunRequest?.Options?.GoalContinuity?.ObservationProjection;
        if (AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) || !ExecutionIterationBudgetRules.ValidateSnapshot(current) ||
            !ManagedExternalInputRules.ValidateState(current) ||
            !ExecutionStageHandoffRules.ValidateRunOptions(request.Payload.RunRequest?.Options) ||
            !GoalContinuityObservationProjectionRules.ValidateRunOptions(request.Payload.RunRequest?.Options) ||
            inputPolicy is not null && (!ManagedExternalInputRules.ValidatePolicy(inputPolicy) ||
                !request.Schema.EndsWith(ManagedExternalInputRules.SchemaSuffix +
                    (stageHandoffPolicy is null ? "" : ExecutionStageHandoffRules.SchemaSuffix) +
                    (projectionPolicy is null ? "" : GoalContinuityObservationProjectionRules.SchemaSuffix), StringComparison.Ordinal)))
            return new(ExecutionStartWriteOutcome.Conflict, current.Start, current);
        if (current.Start is { } existing)
        {
            bool same = ExecutionIterationBudgetRules.StartRetryMatches(current, request) &&
                existing.RequestId == request.RequestId && existing.ExpectedExecutionVersion == request.ExpectedExecutionVersion &&
                existing.Fingerprint == request.Fingerprint && existing.Schema == request.Schema &&
                JsonSerializer.Serialize(current.StartPayload) == JsonSerializer.Serialize(new ExecutionContinuationPayload(request.RequestId, request.Payload));
            return new(same ? ExecutionStartWriteOutcome.Idempotent : ExecutionStartWriteOutcome.Conflict, existing, current);
        }
        if (current.Record.Version != request.ExpectedExecutionVersion || current.Record.Version != 1 ||
            current.Record.LifecycleState != AgentExecutionLifecycleState.Created || current.Admission is not null ||
            current.AcceptedExitReceipt is not null || current.AcceptedHandoffReference is not null || current.ExitReceipts.Count != 0 ||
            current.Continuations.Count != 0 || current.ManagedExternalInputs is not null || !Empty(current.References))
            return new(ExecutionStartWriteOutcome.Conflict, null, current);
        long version = checked(current.Record.Version + 1);
        if (!ExecutionIterationBudgetRules.TryBindStart(current, request, version, out ExecutionIterationBudgetState? budget))
            return new(ExecutionStartWriteOutcome.Conflict, null, current);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ExecutionStartRecord record = new(request.RequestId, request.Scope, request.AgentExecutionId,
            request.ExpectedExecutionVersion, request.Fingerprint, request.Schema, request.Plan, version, now);
        AgentExecutionSnapshot updated = current with { Record = current.Record with { Version = version, UpdatedAt = now },
            Start = record, StartPayload = new(request.RequestId, request.Payload), IterationBudget = budget,
            ManagedExternalInputs = inputPolicy is null ? null : new(inputPolicy, Array.Empty<ManagedExternalInputRecord>()) };
        return new(ExecutionStartWriteOutcome.Bound, record, updated);
    }

    public static bool IsBootstrap(AgentExecutionSnapshot current) =>
        current.Start is { } start && start.BoundExecutionVersion == start.ExpectedExecutionVersion + 1 &&
        start.ExpectedExecutionVersion == 1 && current.ExitReceipts.Count == 0 && current.AcceptedExitReceipt is null &&
        current.Continuations.Count == 0 && current.Record.LifecycleState == AgentExecutionLifecycleState.Created &&
        (current.Admission is null ? Empty(current.References) :
            current.Admission.AdmissionId == start.Plan.AdmissionId && current.Admission.RunId == start.Plan.RunId &&
            current.Admission.Phase is ExecutionAdmissionPhase.Reserved or ExecutionAdmissionPhase.Ready &&
            current.Admission.Boundary is null && current.Admission.ActivationReceipt is null &&
            current.References.RunIds.Count == 1 && current.References.RunIds[0] == start.Plan.RunId &&
            Empty(current.References with { RunIds = Array.Empty<string>() }));

    private static bool Empty(AgentExecutionReferences references) =>
        references.WorkflowCheckpointId is null && !references.AssociationsComplete &&
        references.RunIds.Count == 0 && references.JobIds.Count == 0 && references.ApprovalIds.Count == 0 &&
        references.ToolExecutionIds.Count == 0 && references.EvidenceIds.Count == 0;

    public static bool Owns(AgentExecutionSnapshot current, string? requestId, string admissionId) =>
        current.Start is not { } owner ? requestId is null :
        owner.Plan.AdmissionId == admissionId ? owner.RequestId == requestId :
        requestId is null && current.ExitReceipts.Any(r => r.AdmissionId == owner.Plan.AdmissionId);

    private static bool PlanMatches(AgentExecutionSnapshot current, string admissionId, string runId,
        ExecutionActivationKind? kind = null, string? activationId = null, string? approvalId = null) =>
        current.Start is not { } owner || owner.Plan.AdmissionId != admissionId ||
        owner.Plan.RunId == runId && (kind is null || kind == ExecutionActivationKind.Run) &&
        approvalId is null && (activationId is null || owner.Plan.ActivationId == activationId);

    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionReserveRequest request) =>
        ExecutionIterationBudgetRules.AllowsOwner(current, request.AdmissionId, request.StartRequestId, request.ContinuationRequestId) &&
        ExecutionIterationBudgetRules.Allows(current, request.AdmissionId, request.RunId) &&
        Owns(current, request.StartRequestId, request.AdmissionId) && PlanMatches(current, request.AdmissionId, request.RunId) &&
        (request.StartRequestId is null || request.PredecessorExitReceiptId is null);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionPhaseUpdateRequest request) =>
        ExecutionIterationBudgetRules.AllowsOwner(current, request.AdmissionId, request.StartRequestId, request.ContinuationRequestId) &&
        ExecutionIterationBudgetRules.Allows(current, request.AdmissionId) && Owns(current, request.StartRequestId, request.AdmissionId);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionReadyRequest request) =>
        ExecutionIterationBudgetRules.AllowsOwner(current, request.AdmissionId, request.StartRequestId, request.ContinuationRequestId) &&
        ExecutionIterationBudgetRules.Allows(current, request.AdmissionId, request.RunId) &&
        Owns(current, request.StartRequestId, request.AdmissionId) &&
        PlanMatches(current, request.AdmissionId, request.RunId, request.Kind, approvalId: request.ApprovalId);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionAdmissionActivationRequest request) =>
        ExecutionIterationBudgetRules.AllowsOwner(current, request.AdmissionId, request.StartRequestId, request.ContinuationRequestId) &&
        ExecutionIterationBudgetRules.Allows(current, request.AdmissionId, request.RunId, request.ActivationId) &&
        Owns(current, request.StartRequestId, request.AdmissionId) &&
        PlanMatches(current, request.AdmissionId, request.RunId, request.Kind, request.ActivationId, request.ApprovalId) &&
        (request.StartRequestId is null || current.Start!.Plan.ActivationPayloadIdentity == request.PayloadIdentity);
    public static bool Allows(AgentExecutionSnapshot current, ExecutionActivationEntryRequest request) =>
        ExecutionIterationBudgetRules.AllowsOwner(current, request.AdmissionId, request.StartRequestId, request.ContinuationRequestId) &&
        ExecutionIterationBudgetRules.Allows(current, request.AdmissionId, request.RunId, request.ActivationId) &&
        Owns(current, request.StartRequestId, request.AdmissionId) &&
        PlanMatches(current, request.AdmissionId, request.RunId, activationId: request.ActivationId) &&
        (request.StartRequestId is null || request.DeliveryKind == ExecutionActivationDeliveryKind.Job && request.DeliveryId == request.RunId);
}
