using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    private static readonly TimeSpan StreamingErrorCleanupTimeout = TimeSpan.FromSeconds(2);

    public Task<AgentRunResult> RunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Orchestrator.RunAsync(agent, request, progress, cancellationToken);
    }

    public async Task<AgentRunStartResult> TryRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        AgentRunPreflightResult preflight = await PreflightRunAsync(
            new AgentRunPreflightRequest(agent, request),
            cancellationToken);
        if (!preflight.CanRun)
        {
            return new AgentRunStartResult(preflight);
        }

        AgentRunResult result = await RunAsync(agent, request, progress, cancellationToken);
        return new AgentRunStartResult(preflight, result);
    }

    public async Task<AgentRunResult> RunStreamingAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(streamSink);

        await streamSink.PublishAsync(CreateRunStreamEvent(
            AgentStreamEventKind.RunStarted,
            agent,
            request.SessionId,
            request.ThreadId,
            "Agent run started."), cancellationToken);

        AgentStreamProgressBridge progress = new(streamSink, cancellationToken);
        try
        {
            AgentRunResult result = await RunAsync(agent, request, progress, cancellationToken);
            await progress.FlushAsync();
            await streamSink.PublishAsync(CreateRunStreamEvent(
                result.IsCompleted ? AgentStreamEventKind.RunCompleted : AgentStreamEventKind.Diagnostic,
                agent,
                result.Session.SessionId,
                result.Thread.ThreadId,
                result.IsCompleted ? "Agent run completed." : $"Agent run stopped with status '{result.Thread.Status}'.",
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ThreadStatus] = result.Thread.Status.ToString(),
                    [OrchestrationEventMetadataKeys.IsCompleted] = result.IsCompleted.ToString()
                }), cancellationToken);

            return result;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            await TryFlushWithoutReplacingPrimaryExceptionAsync(progress, exception);
            throw;
        }
        catch (Exception exception)
        {
            await TryFlushWithoutReplacingPrimaryExceptionAsync(progress, exception);
            IReadOnlyDictionary<string, string> metadata = AgentKernelErrorFactory
                .FromException(exception, "agent.run")
                .ToMetadata();
            await TryPublishFailureWithoutReplacingPrimaryExceptionAsync(streamSink, CreateRunStreamEvent(
                AgentStreamEventKind.RunFailed,
                agent,
                request.SessionId,
                request.ThreadId,
                exception.Message,
                metadata),
                exception);
            throw;
        }
    }

    public async Task<AgentRunStartResult> TryRunStreamingAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamSink);

        AgentRunPreflightResult preflight = await PreflightRunAsync(
            new AgentRunPreflightRequest(agent, request, RequireStreaming: true),
            cancellationToken);
        if (!preflight.CanRun)
        {
            return new AgentRunStartResult(preflight);
        }

        AgentRunResult result = await RunStreamingAsync(agent, request, streamSink, cancellationToken);
        return new AgentRunStartResult(preflight, result);
    }

    public Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Orchestrator.ResumeApprovalAsync(agent, request, progress, cancellationToken);
    }

    public Task<ExternalInputResumePreflightResult> PreflightResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        CancellationToken cancellationToken = default)
    {
        return RequireExternalInputRuntime().PreflightResumeExternalInputAsync(
            agent,
            request,
            cancellationToken);
    }

    public Task<AgentRunResult> ResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RequireExternalInputRuntime().ResumeExternalInputAsync(
            agent,
            request,
            progress,
            cancellationToken);
    }

    public async Task<ApprovalResumeResult> TryResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ApprovalResumePreflightResult preflight = await PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, request),
            cancellationToken);
        if (!preflight.CanResume)
        {
            return new ApprovalResumeResult(preflight);
        }

        AgentRunResult result = await ResumeApprovalAsync(agent, request, progress, cancellationToken);
        return new ApprovalResumeResult(preflight, result);
    }

    private IExternalInputResumableAgentRuntime RequireExternalInputRuntime()
    {
        return Orchestrator as IExternalInputResumableAgentRuntime ??
            throw new NotSupportedException(
                "The configured orchestrator does not support external input resume.");
    }

    public async Task<AgentRunResult> ResumeApprovalStreamingAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(streamSink);

        await streamSink.PublishAsync(CreateRunStreamEvent(
            AgentStreamEventKind.RunStarted,
            agent,
            request.SessionId,
            request.ThreadId,
            "Approval resume started.",
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ApprovalId] = request.ApprovalId }), cancellationToken);

        AgentStreamProgressBridge progress = new(streamSink, cancellationToken);
        try
        {
            AgentRunResult result = await ResumeApprovalAsync(agent, request, progress, cancellationToken);
            await progress.FlushAsync();
            await streamSink.PublishAsync(CreateRunStreamEvent(
                result.IsCompleted ? AgentStreamEventKind.RunCompleted : AgentStreamEventKind.Diagnostic,
                agent,
                result.Session.SessionId,
                result.Thread.ThreadId,
                result.IsCompleted ? "Approval resume completed." : $"Approval resume stopped with status '{result.Thread.Status}'.",
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ApprovalId] = request.ApprovalId,
                    [OrchestrationEventMetadataKeys.ThreadStatus] = result.Thread.Status.ToString(),
                    [OrchestrationEventMetadataKeys.IsCompleted] = result.IsCompleted.ToString()
                }), cancellationToken);

            return result;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            await TryFlushWithoutReplacingPrimaryExceptionAsync(progress, exception);
            throw;
        }
        catch (Exception exception)
        {
            await TryFlushWithoutReplacingPrimaryExceptionAsync(progress, exception);
            Dictionary<string, string> metadata = new(AgentKernelErrorFactory
                .FromException(exception, "agent.approval-resume")
                .ToMetadata(), StringComparer.OrdinalIgnoreCase)
            {
                [OrchestrationEventMetadataKeys.ApprovalId] = request.ApprovalId
            };
            await TryPublishFailureWithoutReplacingPrimaryExceptionAsync(streamSink, CreateRunStreamEvent(
                AgentStreamEventKind.RunFailed,
                agent,
                request.SessionId,
                request.ThreadId,
                exception.Message,
                metadata),
                exception);
            throw;
        }
    }

    public async Task<ApprovalResumeResult> TryResumeApprovalStreamingAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamSink);

        ApprovalResumePreflightResult preflight = await PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, request),
            cancellationToken);
        if (!preflight.CanResume)
        {
            return new ApprovalResumeResult(preflight);
        }

        AgentRunResult result = await ResumeApprovalStreamingAsync(agent, request, streamSink, cancellationToken);
        return new ApprovalResumeResult(preflight, result);
    }

    public Task<AgentRunResult> RunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(agent, HostAdapter.ToRunRequest(input), progress, cancellationToken);
    }

    public Task<AgentRunStartResult> TryRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TryRunAsync(agent, HostAdapter.ToRunRequest(input), progress, cancellationToken);
    }

    public Task<AgentRunResult> RunStreamingAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        return RunStreamingAsync(agent, HostAdapter.ToRunRequest(input), streamSink, cancellationToken);
    }

    public Task<AgentRunStartResult> TryRunStreamingAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TryRunStreamingAsync(agent, HostAdapter.ToRunRequest(input), streamSink, cancellationToken);
    }

    public Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return ResumeApprovalAsync(agent, HostAdapter.ToApprovalResumeRequest(input), progress, cancellationToken);
    }

    public Task<ApprovalResumeResult> TryResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TryResumeApprovalAsync(
            agent,
            HostAdapter.ToApprovalResumeRequest(input),
            progress,
            cancellationToken);
    }

    public Task<AgentRunResult> ResumeApprovalStreamingAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        return ResumeApprovalStreamingAsync(agent, HostAdapter.ToApprovalResumeRequest(input), streamSink, cancellationToken);
    }

    public Task<ApprovalResumeResult> TryResumeApprovalStreamingAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TryResumeApprovalStreamingAsync(
            agent,
            HostAdapter.ToApprovalResumeRequest(input),
            streamSink,
            cancellationToken);
    }

    private static async Task TryFlushWithoutReplacingPrimaryExceptionAsync(
        AgentStreamProgressBridge progress,
        Exception primaryException)
    {
        Task? flushTask = null;
        try
        {
            using CancellationTokenSource timeout = new(StreamingErrorCleanupTimeout);
            flushTask = progress.FlushAsync();
            await flushTask.WaitAsync(timeout.Token);
        }
        catch (Exception flushException)
        {
            ObserveLateFault(flushTask);
            System.Diagnostics.Trace.TraceWarning(
                "Agent stream progress flush failed after {0}: {1}",
                primaryException.GetType().Name,
                flushException.Message);
        }
    }

    private static async Task TryPublishFailureWithoutReplacingPrimaryExceptionAsync(
        IAgentStreamSink streamSink,
        AgentStreamEvent failureEvent,
        Exception primaryException)
    {
        Task? publishTask = null;
        try
        {
            using CancellationTokenSource timeout = new(StreamingErrorCleanupTimeout);
            publishTask = streamSink.PublishAsync(failureEvent, timeout.Token);
            await publishTask.WaitAsync(timeout.Token);
        }
        catch (Exception publishException)
        {
            ObserveLateFault(publishTask);
            System.Diagnostics.Trace.TraceWarning(
                "Agent stream failure event publish failed after {0}: {1}",
                primaryException.GetType().Name,
                publishException.Message);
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

}
