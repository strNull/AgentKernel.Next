namespace AgentKernel.Next.Abstractions;

/// <summary>Start enrollment only; a stage report grants no approval, execution or continuation authority.</summary>
public static class ExecutionStageHandoffRules
{
    public const string SchemaSuffix = "-stage-handoff-v1";
    private const string SchemaMarker = "-stage-handoff-";

    public static bool ValidatePolicy(ExecutionStageHandoffPolicy? policy) =>
        policy == ExecutionStageHandoffPolicy.ReportAndWaitV1;

    public static ExecutionStageHandoffPolicy? GetPolicy(AgentExecutionSnapshot snapshot) =>
        snapshot.StartPayload?.Payload.RunRequest?.Options?.StageHandoff;

    public static string StartSchema(string baseSchema, ExecutionStageHandoffPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;

    public static string ContinuationSchema(string baseSchema, ExecutionStageHandoffPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;

    public static bool ValidateRunOptions(AgentRunOptions? options) => options?.StageHandoff is null ||
        ValidatePolicy(options.StageHandoff) && options.GoalContinuity is { MaxAssessments: >= 1 and <= 8 } &&
        options.ExecutionIterationBudget is { MaxTotalIterationSlots: > 0, VerificationFeedbackPolicy: { } verification } &&
        ExecutionVerificationFeedbackRules.ValidatePolicy(verification) &&
        verification.BudgetExhaustedVerification == ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1;

    /// <summary>Missing or changed enrollment cannot silently downgrade an enrolled durable execution.</summary>
    public static bool ValidateEnrollment(AgentExecutionSnapshot snapshot)
    {
        if (snapshot.Continuations is null || snapshot.ContinuationPayloads is null) return false;
        AgentRunOptions? options = snapshot.StartPayload?.Payload.RunRequest?.Options;
        ExecutionStageHandoffPolicy? policy = options?.StageHandoff;
        if (policy is null)
            return !IsStageSchema(snapshot.Start?.Schema) &&
                !snapshot.Continuations.Any(c => IsStageSchema(c.Schema)) &&
                !snapshot.ContinuationPayloads.Any(p => p.Payload.RunRequest?.Options?.StageHandoff is not null);
        if (!ValidateRunOptions(options) || snapshot.Start is not { } start || snapshot.IterationBudget is not { } budget ||
            options!.ExecutionIterationBudget != budget.Policy ||
            start.Schema != GoalContinuityObservationProjectionRules.StartSchema(StartSchema(ManagedExternalInputRules.StartSchema(
                ExecutionIterationBudgetRules.GetStartSchema(budget.Policy), options.ManagedExternalInput), policy),
                options.GoalContinuity?.ObservationProjection))
            return false;
        string continuationSchema = GoalContinuityObservationProjectionRules.ContinuationSchema(ContinuationSchema(ManagedExternalInputRules.ContinuationSchema(
            ExecutionIterationBudgetRules.GetContinuationSchema(budget.Policy), options.ManagedExternalInput), policy),
            options.GoalContinuity?.ObservationProjection);
        return snapshot.Continuations.All(c => c.Schema == continuationSchema) &&
            snapshot.ContinuationPayloads.All(p => p.Payload.RunRequest is not { } run ||
                run.Options?.StageHandoff == policy && ValidateRunOptions(run.Options));
    }

    internal static bool IsStageSchema(string? schema) =>
        schema?.Contains(SchemaMarker, StringComparison.Ordinal) == true;
}
