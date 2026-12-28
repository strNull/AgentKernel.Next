using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default composable tool execution pipeline.
/// </summary>
public sealed class DefaultToolExecutionPipeline : IToolExecutionPipeline
{
    private readonly IToolExecutor _toolExecutor;
    private readonly IReadOnlyList<IToolExecutionMiddleware> _middlewares;
    private Func<Func<AgentProfile, CancellationToken, Task>?>? _captureBudgetVerifier;

    internal void ConfigureExecutionBudgetVerifier(
        Func<Func<AgentProfile, CancellationToken, Task>?> captureVerifier) =>
        _captureBudgetVerifier = captureVerifier;

    public DefaultToolExecutionPipeline(
        IToolExecutor toolExecutor,
        IEnumerable<IToolExecutionMiddleware>? middlewares = null)
    {
        _toolExecutor = toolExecutor ?? throw new ArgumentNullException(nameof(toolExecutor));
        _middlewares = middlewares?.ToArray() ?? Array.Empty<IToolExecutionMiddleware>();
    }

    public Task<ToolResult> ExecuteAsync(
        ToolExecutionPipelineContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Capture ownership before user middleware runs; suppressing ExecutionContext
        // flow in middleware must not silently turn managed work into a legacy dispatch.
        AgentExecutionWorkContext? execution = AgentExecutionWorkContext.Current;
        ToolEffectReportingScope? effects = ToolEffectReportingScope.Current;
        Func<AgentProfile, CancellationToken, Task>? verifyBudget = _captureBudgetVerifier?.Invoke();
        ToolExecutionContext originalContext = context.ExecutionContext;
        string? originalRunId = context.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId);
        ToolExecutionDelegate terminal = async (pipelineContext, token) =>
        {
            if (verifyBudget is not null)
            {
                ToolExecutionContext actual = pipelineContext.ExecutionContext;
                if (actual.Session.SessionId != originalContext.Session.SessionId ||
                    actual.Session.AgentId != originalContext.Session.AgentId ||
                    actual.Thread.ThreadId != originalContext.Thread.ThreadId ||
                    actual.Thread.SessionId != originalContext.Thread.SessionId ||
                    actual.Thread.AgentId != originalContext.Thread.AgentId ||
                    pipelineContext.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) != originalRunId)
                    throw new InvalidOperationException("Tool middleware changed the execution owner identity.");
                await verifyBudget(actual.Agent, token);
            }
            effects?.NoteDispatch();
            ToolResult result = execution is null
                ? await _toolExecutor.ExecuteAsync(pipelineContext.ToolCall, pipelineContext.ExecutionContext, token)
                : await execution.DispatchCoreAsync(ExecutionWorkKind.Tool,
                    () => _toolExecutor.ExecuteAsync(pipelineContext.ToolCall, pipelineContext.ExecutionContext, token), token);
            effects?.ObserveReport(result);
            return result;
        };

        for (int index = _middlewares.Count - 1; index >= 0; index--)
        {
            IToolExecutionMiddleware middleware = _middlewares[index];
            ToolExecutionDelegate next = terminal;
            terminal = (pipelineContext, token) =>
                middleware.InvokeAsync(pipelineContext, next, token);
        }

        return terminal(context, cancellationToken);
    }
}
