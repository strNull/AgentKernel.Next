namespace AgentKernel.Next.Abstractions;

/// <summary>Immutable Start enrollment and fail-closed schema rules; no observation or execution authority is duplicated.</summary>
public static class GoalContinuityObservationProjectionRules
{
    public const string SchemaSuffix = "-observation-projection-v1";
    private const string SchemaMarker = "-observation-projection-";

    public static bool ValidatePolicy(GoalContinuityObservationProjectionPolicy? policy) =>
        policy == GoalContinuityObservationProjectionPolicy.BoundedV1;

    public static GoalContinuityObservationProjectionPolicy? GetPolicy(AgentExecutionSnapshot snapshot) =>
        snapshot.StartPayload?.Payload.RunRequest?.Options?.GoalContinuity?.ObservationProjection;

    public static string StartSchema(string baseSchema, GoalContinuityObservationProjectionPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;

    public static string ContinuationSchema(string baseSchema, GoalContinuityObservationProjectionPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;

    public static bool ValidateRunOptions(AgentRunOptions? options) => options?.GoalContinuity?.ObservationProjection is null ||
        ValidatePolicy(options.GoalContinuity.ObservationProjection) &&
        options.GoalContinuity is { MaxAssessments: >= 1 and <= 8 } &&
        options.ExecutionIterationBudget is { MaxTotalIterationSlots: > 0 };

    /// <summary>Missing policy, unknown schema and late enrollment cannot fall back to legacy projection.</summary>
    public static bool ValidateEnrollment(AgentExecutionSnapshot snapshot)
    {
        if (snapshot.Continuations is null || snapshot.ContinuationPayloads is null) return false;
        AgentRunOptions? options = snapshot.StartPayload?.Payload.RunRequest?.Options;
        GoalContinuityObservationProjectionPolicy? policy = options?.GoalContinuity?.ObservationProjection;
        if (policy is null)
            return !IsProjectionSchema(snapshot.Start?.Schema) &&
                !snapshot.Continuations.Any(c => IsProjectionSchema(c.Schema)) &&
                !snapshot.ContinuationPayloads.Any(p => p.Payload.RunRequest?.Options?.GoalContinuity?.ObservationProjection is not null);
        if (!ValidateRunOptions(options) || snapshot.Start is not { } start || snapshot.IterationBudget is not { } budget ||
            options!.ExecutionIterationBudget != budget.Policy ||
            start.Schema != StartSchema(ExecutionStageHandoffRules.StartSchema(ManagedExternalInputRules.StartSchema(
                ExecutionIterationBudgetRules.GetStartSchema(budget.Policy), options.ManagedExternalInput), options.StageHandoff), policy))
            return false;
        string continuationSchema = ContinuationSchema(ExecutionStageHandoffRules.ContinuationSchema(ManagedExternalInputRules.ContinuationSchema(
            ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy), options.ManagedExternalInput), options.StageHandoff), policy);
        return snapshot.Continuations.All(c => c.Schema == continuationSchema) &&
            snapshot.ContinuationPayloads.All(p => p.Payload.RunRequest is not { } run ||
                run.Options?.GoalContinuity?.ObservationProjection == policy && ValidateRunOptions(run.Options));
    }

    internal static bool IsProjectionSchema(string? schema) =>
        schema?.Contains(SchemaMarker, StringComparison.Ordinal) == true;
}
