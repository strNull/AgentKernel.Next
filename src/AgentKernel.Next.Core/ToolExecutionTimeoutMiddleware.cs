using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Applies cooperative timeout handling to tool executions.
/// </summary>
public sealed class ToolExecutionTimeoutMiddleware : IToolExecutionMiddleware
{
    private readonly TimeSpan? _defaultTimeout;

    public ToolExecutionTimeoutMiddleware(TimeSpan? defaultTimeout = null)
    {
        _defaultTimeout = defaultTimeout;
    }

    public async Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        TimeSpan? timeout = ResolveTimeout(context.ToolDefinition);
        if (timeout is null)
        {
            return await next(context, cancellationToken);
        }

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        using CancellationTokenSource? timeoutCts = context.ToolDefinition.SupportsCancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        timeoutCts?.CancelAfter(timeout.Value);
        CancellationToken toolCancellationToken = timeoutCts?.Token ?? cancellationToken;

        try
        {
            Task<ToolResult> execution = next(context, toolCancellationToken);
            return await execution.WaitAsync(timeout.Value, cancellationToken);
        }
        catch (TimeoutException)
        {
            return CreateTimeoutResult(context, startedAtUtc, timeout.Value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                timeoutCts is not null &&
                                                timeoutCts.IsCancellationRequested)
        {
            return CreateTimeoutResult(context, startedAtUtc, timeout.Value);
        }
    }

    private static ToolResult CreateTimeoutResult(
        ToolExecutionPipelineContext context,
        DateTimeOffset startedAtUtc,
        TimeSpan timeout)
    {
        string timeoutText = FormatTimeout(timeout);
        return new ToolResult(
            context.ToolCall.CallId,
            context.ToolDefinition.ToolId,
            false,
            string.Empty,
            $"Tool execution timed out after {timeoutText}.",
            new Dictionary<string, string>
            {
                [ToolExecutionMetadataKeys.Timeout] = timeoutText,
                [ToolExecutionMetadataKeys.SupportsCancellation] = context.ToolDefinition.SupportsCancellation.ToString()
            },
            startedAtUtc,
            DateTimeOffset.UtcNow,
            FailureKind: ToolExecutionFailureKind.Timeout,
            Code: ToolExecutionResultCodes.Timeout);
    }

    private TimeSpan? ResolveTimeout(ToolDefinition definition)
    {
        if (definition.DefaultTimeoutSeconds is > 0)
        {
            return TimeSpan.FromSeconds(definition.DefaultTimeoutSeconds.Value);
        }

        return _defaultTimeout is { TotalMilliseconds: > 0 }
            ? _defaultTimeout
            : null;
    }

    private static string FormatTimeout(TimeSpan timeout)
    {
        if (timeout.TotalSeconds >= 1 && Math.Abs(timeout.TotalSeconds - Math.Round(timeout.TotalSeconds)) < 0.001)
        {
            return $"{(int)Math.Round(timeout.TotalSeconds)} seconds";
        }

        return $"{(int)Math.Ceiling(timeout.TotalMilliseconds)} milliseconds";
    }
}
