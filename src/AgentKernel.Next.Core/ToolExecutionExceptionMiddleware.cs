using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Converts unexpected tool executor exceptions into standard failure results.
/// </summary>
public sealed class ToolExecutionExceptionMiddleware : IToolExecutionMiddleware
{
    public async Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        try
        {
            return await next(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            return CreateFailureResult(
                context,
                startedAtUtc,
                ToolExecutionFailureKind.Cancelled,
                $"Tool execution was cancelled: {exception.Message}",
                exception);
        }
        catch (Exception exception)
        {
            return CreateFailureResult(
                context,
                startedAtUtc,
                ToolExecutionFailureKind.Exception,
                $"Tool execution failed with {exception.GetType().Name}: {exception.Message}",
                exception);
        }
    }

    private static ToolResult CreateFailureResult(
        ToolExecutionPipelineContext context,
        DateTimeOffset startedAtUtc,
        ToolExecutionFailureKind failureKind,
        string error,
        Exception exception)
    {
        return new ToolResult(
            context.ToolCall.CallId,
            context.ToolDefinition.ToolId,
            false,
            string.Empty,
            error,
            new Dictionary<string, string>
            {
                [AgentKernelErrorMetadataKeys.ExceptionType] = exception.GetType().FullName ?? exception.GetType().Name
            },
            startedAtUtc,
            DateTimeOffset.UtcNow,
            FailureKind: failureKind,
            Code: ToolExecutionResultCodes.FromResult(false, failureKind));
    }
}
