using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Emits orchestration events around tool executions.
/// </summary>
public sealed class ToolExecutionEventMiddleware : IToolExecutionMiddleware
{
    private static readonly TimeSpan ToolOutcomeEventTimeout = TimeSpan.FromSeconds(2);

    private readonly IOrchestrationEventRecorder _recorder;

    public ToolExecutionEventMiddleware(IOrchestrationEventRecorder recorder)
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
        await ReportAsync(
            context,
            new OrchestrationEvent(
                OrchestrationEventType.ToolStarted,
                context.ExecutionContext.Session.SessionId,
                $"Tool '{context.ToolDefinition.DisplayName}' started.",
                startedAtUtc,
                CreateMetadata(context)),
            cancellationToken);

        try
        {
            ToolResult result = await next(context, cancellationToken);
            DateTimeOffset completedAtUtc = DateTimeOffset.UtcNow;
            Dictionary<string, string> metadata = CreateMetadata(context);
            metadata[ToolExecutionMetadataKeys.Success] = result.Success.ToString();
            metadata[ToolExecutionMetadataKeys.FailureKind] = result.FailureKind.ToString();
            metadata[ToolExecutionMetadataKeys.ResultCode] = ResolveResultCode(result);
            metadata[ToolExecutionMetadataKeys.DurationMs] = Math.Max(0, (int)(completedAtUtc - startedAtUtc).TotalMilliseconds).ToString();
            metadata[OrchestrationEventMetadataKeys.ExecutionStatus] =
                result.Success ? "completed" : "failed";
            if (!result.Success)
            {
                AddErrorMetadata(metadata, AgentKernelErrorFactory.FromToolResult(result));
            }

            await TryReportAfterToolOutcomeAsync(
                context,
                new OrchestrationEvent(
                    result.Success ? OrchestrationEventType.ToolCompleted : OrchestrationEventType.ToolFailed,
                    context.ExecutionContext.Session.SessionId,
                    $"Tool '{context.ToolDefinition.DisplayName}' completed. Success={result.Success}.",
                    completedAtUtc,
                    metadata));

            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            DateTimeOffset failedAtUtc = DateTimeOffset.UtcNow;
            Dictionary<string, string> metadata = CreateMetadata(context);
            metadata[ToolExecutionMetadataKeys.Success] = false.ToString();
            metadata[ToolExecutionMetadataKeys.FailureKind] = ToolExecutionFailureKind.Exception.ToString();
            metadata[ToolExecutionMetadataKeys.ResultCode] = ToolExecutionResultCodes.Exception;
            metadata[OrchestrationEventMetadataKeys.ExecutionStatus] = "failed";
            metadata[AgentKernelErrorMetadataKeys.ExceptionType] = exception.GetType().FullName ?? exception.GetType().Name;
            metadata[ToolExecutionMetadataKeys.DurationMs] = Math.Max(0, (int)(failedAtUtc - startedAtUtc).TotalMilliseconds).ToString();
            AddErrorMetadata(metadata, AgentKernelErrorFactory.FromException(exception, context.ToolDefinition.ToolId));

            await TryReportAfterToolOutcomeAsync(
                context,
                new OrchestrationEvent(
                    OrchestrationEventType.ToolFailed,
                    context.ExecutionContext.Session.SessionId,
                    $"Tool '{context.ToolDefinition.DisplayName}' failed with an exception.",
                    failedAtUtc,
                    metadata));

            throw;
        }
    }

    private async Task ReportAsync(
        ToolExecutionPipelineContext context,
        OrchestrationEvent @event,
        CancellationToken cancellationToken)
    {
        await _recorder.RecordAsync(@event, cancellationToken);
        context.Progress?.Report(@event);
    }

    private async Task TryReportAfterToolOutcomeAsync(
        ToolExecutionPipelineContext context,
        OrchestrationEvent @event)
    {
        Task? reportTask = null;
        try
        {
            using CancellationTokenSource timeout = new(ToolOutcomeEventTimeout);
            reportTask = ReportAsync(context, @event, timeout.Token);
            await reportTask.WaitAsync(timeout.Token);
        }
        catch (Exception exception)
        {
            ObserveLateFault(reportTask);
            System.Diagnostics.Trace.TraceWarning(
                "Tool execution event was not persisted after tool outcome. EventType={0}, ToolId={1}, CallId={2}, Reason={3}: {4}",
                @event.EventType,
                context.ToolDefinition.ToolId,
                context.ToolCall.CallId,
                exception.GetType().Name,
                exception.Message);
        }
    }

    private static void ObserveLateFault(Task? task)
    {
        if (task is null || task.IsCompleted)
        {
            return;
        }

        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static Dictionary<string, string> CreateMetadata(ToolExecutionPipelineContext context)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.ThreadId] = context.ExecutionContext.Thread.ThreadId,
            [OrchestrationEventMetadataKeys.AgentId] = context.ExecutionContext.Agent.AgentId,
            [OrchestrationEventMetadataKeys.ToolId] = context.ToolDefinition.ToolId,
            [OrchestrationEventMetadataKeys.CallId] = context.ToolCall.CallId
        };

        if (!string.IsNullOrWhiteSpace(context.ToolDefinition.CapabilityId))
        {
            metadata[OrchestrationEventMetadataKeys.CapabilityId] = context.ToolDefinition.CapabilityId;
        }

        if (!string.IsNullOrWhiteSpace(context.ApprovalId))
        {
            metadata[OrchestrationEventMetadataKeys.ApprovalId] = context.ApprovalId;
        }

        if (context.Metadata is not null)
        {
            foreach ((string key, string value) in context.Metadata)
            {
                metadata[key] = value;
            }
        }

        return metadata;
    }

    private static string ResolveResultCode(ToolResult result)
    {
        return !string.IsNullOrWhiteSpace(result.Code)
            ? result.Code
            : ToolExecutionResultCodes.FromResult(result.Success, result.FailureKind);
    }

    private static void AddErrorMetadata(
        IDictionary<string, string> metadata,
        AgentKernelError error)
    {
        foreach (KeyValuePair<string, string> pair in error.ToMetadata())
        {
            metadata[pair.Key] = pair.Value;
        }
    }
}
