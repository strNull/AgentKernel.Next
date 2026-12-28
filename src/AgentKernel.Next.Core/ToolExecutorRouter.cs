using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Routes tool calls to tool-specific executors registered by the host.
/// </summary>
public sealed class ToolExecutorRouter : IToolExecutor
{
    private readonly IToolExecutor? _fallbackExecutor;
    private readonly IReadOnlyDictionary<string, IToolExecutor> _routes;

    public ToolExecutorRouter(
        IReadOnlyDictionary<string, IToolExecutor> routes,
        IToolExecutor? fallbackExecutor = null)
    {
        ArgumentNullException.ThrowIfNull(routes);
        _routes = new Dictionary<string, IToolExecutor>(routes, StringComparer.OrdinalIgnoreCase);
        _fallbackExecutor = fallbackExecutor;
    }

    public Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(context);

        if (_routes.TryGetValue(toolCall.ToolId, out IToolExecutor? executor))
        {
            return executor.ExecuteAsync(toolCall, context, cancellationToken);
        }

        if (_fallbackExecutor is not null)
        {
            return _fallbackExecutor.ExecuteAsync(toolCall, context, cancellationToken);
        }

        return Task.FromResult(new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            false,
            string.Empty,
            $"No tool executor was registered for tool '{toolCall.ToolId}'.",
            FailureKind: ToolExecutionFailureKind.Unsupported,
            Code: ToolExecutionResultCodes.Unsupported));
}
}
