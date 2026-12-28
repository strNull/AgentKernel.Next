using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Explicit first activation. Scope isolates the trusted Host, it is not an authentication credential.</summary>
public sealed record AgentExecutionStartRequest(AgentExecutionScope Scope, string AgentExecutionId,
    string StartRequestId, long ExpectedExecutionVersion, AgentProfile Agent, AgentRunRequest RunRequest);

/// <summary>
/// JobSubmitted is durable submission only, not worker, Tool, Run or Execution completion or a
/// recovery permit. Normal owned in-flight work is observable; diagnostic issues do not forbid
/// bounded read-only observation and never authorize another submission.
/// </summary>
public sealed record AgentExecutionStartResult(AgentExecutionContinuationDisposition Disposition,
    IReadOnlyList<string> Issues, ExecutionStartRecord? Request = null, AgentRunJobDescriptor? Job = null);

public sealed partial class AgentKernel
{
    internal AgentExecutionStartCoordinator? ExecutionStartCoordinator { get; set; }

    public Task<AgentExecutionStartResult> StartAgentExecutionAsync(AgentExecutionStartRequest request,
        CancellationToken cancellationToken = default) => RequireStartCoordinator().StartAsync(request, cancellationToken);

    /// <summary>Reads the original operation and Job; never reserves, activates or submits work.</summary>
    public Task<AgentExecutionStartResult> DiagnoseAgentExecutionStartAsync(AgentExecutionScope scope,
        string executionId, string startRequestId, CancellationToken cancellationToken = default) =>
        RequireStartCoordinator().DiagnoseAsync(scope, executionId, startRequestId, cancellationToken);

    private AgentExecutionStartCoordinator RequireStartCoordinator() => ExecutionStartCoordinator ??
        throw new InvalidOperationException("Start requires compatible Execution, admission and Job capabilities.");
}
