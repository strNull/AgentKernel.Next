using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Validates tool call arguments before invoking the concrete tool executor.
/// </summary>
public sealed class ToolArgumentValidationMiddleware : IToolExecutionMiddleware
{
    private readonly IToolArgumentValidator _validator;

    public ToolArgumentValidationMiddleware(IToolArgumentValidator? validator = null)
    {
        _validator = validator ?? DefaultToolArgumentValidator.Instance;
    }

    public Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        ToolArgumentValidationResult validation = _validator.Validate(
            context.ToolDefinition,
            context.ToolCall);
        if (validation.IsValid)
        {
            return next(context, cancellationToken);
        }

        string error = validation.Error ?? "Tool call arguments are invalid.";
        Dictionary<string, string> metadata = validation.Metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(validation.Metadata, StringComparer.OrdinalIgnoreCase);
        metadata[ToolExecutionMetadataKeys.ResultCode] = validation.Code ?? ToolExecutionResultCodes.InvalidArguments;
        metadata[ToolExecutionMetadataKeys.ValidationError] = error;

        return Task.FromResult(new ToolResult(
            context.ToolCall.CallId,
            context.ToolDefinition.ToolId,
            false,
            string.Empty,
            error,
            metadata,
            FailureKind: ToolExecutionFailureKind.InvalidArguments,
            Code: validation.Code ?? ToolExecutionResultCodes.InvalidArguments));
    }
}
