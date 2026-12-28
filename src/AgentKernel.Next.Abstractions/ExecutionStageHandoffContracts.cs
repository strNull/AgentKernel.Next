namespace AgentKernel.Next.Abstractions;

/// <summary>Start-only opt-in to a model-submitted report and an explicit human handoff.
/// Requires goal continuity and the finite VerifyThenContinueV1 budget policy.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(ExecutionStageHandoffPolicyConverter))]
public sealed record ExecutionStageHandoffPolicy(string Schema)
{
    public static ExecutionStageHandoffPolicy ReportAndWaitV1 { get; } = new("execution-stage-handoff-report-and-wait-v1");
}

/// <summary>Immutable model-authored report bound to its original returned checkpoint.
/// Content is not verified fact, proof of user delivery, approval, or permission to continue.</summary>
public sealed record ExecutionStageHandoffReport(
    string ReportId,
    AgentExecutionScope Scope,
    string AgentExecutionId,
    string RunId,
    string AdmissionId,
    string ActivationId,
    string CheckpointId,
    string SourceAssistantMessageId,
    string SourceToolCallId,
    string ReportText,
    string ConfirmationPrompt)
{
    public override string ToString() => nameof(ExecutionStageHandoffReport);
}
