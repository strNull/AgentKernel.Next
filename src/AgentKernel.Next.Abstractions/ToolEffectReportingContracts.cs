namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Invocation-local reporting capability supplied only to an explicitly trusted
/// executor. This is not permission to execute or retry. A report asserts that
/// the entire logical action has not entered any effectful phase and that no
/// outstanding work can produce an effect after return. Exceptions, cancellation,
/// timeouts, partial execution and uncertain background work cannot make this claim.
/// </summary>
public sealed class ToolEffectBoundary
{
    private readonly Func<ToolResult, ToolResult> _report;
    internal ToolEffectBoundary(Func<ToolResult, ToolResult> report) => _report = report;

    /// <summary>
    /// Report a failed, normally returned result before any effectful action.
    /// Retains Success=false and the original error. Kernel validates the source,
    /// current dispatch and unchanged result before accepting the report.
    /// </summary>
    public ToolResult ReportNotStarted(ToolResult result) => _report(result);
}

/// <summary>
/// Opaque, non-durable report. Only the Kernel can construct it. Copying a report
/// to another invocation or changing its result does not transfer its validity.
/// </summary>
public sealed class ToolEffectNotStartedReport
{
    internal ToolEffectNotStartedReport(object invocation, object source, string resultIdentity)
    { Invocation = invocation; Source = source; ResultIdentity = resultIdentity; }
    internal object Invocation { get; }
    internal object Source { get; }
    internal string ResultIdentity { get; }
}

/// <summary>
/// Kernel-accepted provenance stored in the original ToolExecution aggregate.
/// SourceId identifies a Host-registered producer, not a model/Tool output claim.
/// The existing preparation and exact start claim remain the execution authority.
/// </summary>
public sealed record ToolEffectNotStartedEvidence(
    string SourceId, string ExecutionId, string StartClaimId)
{
    public const string CurrentSchema = "trusted-pre-effect-v1";
    public string Schema { get; init; } = CurrentSchema;
}
