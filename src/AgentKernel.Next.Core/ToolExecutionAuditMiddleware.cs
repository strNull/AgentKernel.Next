using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Records audit entries for tool calls that pass through the execution pipeline.
/// </summary>
public sealed class ToolExecutionAuditMiddleware : IToolExecutionMiddleware
{
    private static readonly TimeSpan AuxiliaryRecordTimeout = TimeSpan.FromSeconds(2);

    private readonly IToolExecutionRecorder _recorder;

    public ToolExecutionAuditMiddleware(IToolExecutionRecorder recorder)
    {
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
    }

    public async Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        ToolResult result = await next(context, cancellationToken);
        DateTimeOffset completedAtUtc = DateTimeOffset.UtcNow;

        ToolExecutionContext executionContext = context.ExecutionContext;
        await TryRecordAfterToolResultAsync(
            new ToolExecutionRecord(
                    Guid.NewGuid().ToString("N"),
                    executionContext.Session.SessionId,
                    executionContext.Thread.ThreadId,
                    executionContext.Agent.AgentId,
                    context.ToolDefinition.CapabilityId,
                    result.ToolId,
                    result.CallId,
                    context.ToolCall.ArgumentsJson,
                    context.ApprovalId,
                    result.StartedAtUtc ?? startedAtUtc,
                    result.CompletedAtUtc ?? completedAtUtc,
                    result.Success,
                    Truncate(result.Output, 1200),
                    result.Error,
                    CreateMetadata(context, result),
                    result.ExitCode,
                    result.OutputTruncated,
                    result.FailureKind,
                    result.Artifacts,
                    ResolveResultCode(result)));

        return result;
    }

    private async Task TryRecordAfterToolResultAsync(ToolExecutionRecord record)
    {
        try
        {
            using CancellationTokenSource timeout = new(AuxiliaryRecordTimeout);
            await _recorder.RecordAsync(record, timeout.Token);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning(
                "Tool execution audit record was not persisted after tool result. ToolId={0}, CallId={1}, Reason={2}: {3}",
                record.ToolId,
                record.CallId,
                exception.GetType().Name,
                exception.Message);
        }
    }

    private static string ResolveResultCode(ToolResult result)
    {
        return !string.IsNullOrWhiteSpace(result.Code)
            ? result.Code
            : ToolExecutionResultCodes.FromResult(result.Success, result.FailureKind);
    }

    private static IReadOnlyDictionary<string, string>? CreateMetadata(
        ToolExecutionPipelineContext context,
        ToolResult result)
    {
        if ((context.Metadata is null || context.Metadata.Count == 0) &&
            result.Success)
        {
            return result.Metadata;
        }

        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase);
        if (context.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in context.Metadata)
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        if (result.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in result.Metadata)
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        if (!result.Success)
        {
            foreach (KeyValuePair<string, string> pair in AgentKernelErrorFactory.FromToolResult(result).ToMetadata())
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        metadata[OrchestrationEventMetadataKeys.ExecutionStatus] =
            result.Success ? "completed" : "failed";
        return metadata;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }
}
