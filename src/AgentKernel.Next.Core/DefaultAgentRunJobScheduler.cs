using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default host-facing scheduler loop for durable agent run jobs.
/// </summary>
public sealed class DefaultAgentRunJobScheduler : IAgentRunJobScheduler
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    private readonly IAgentRunJobRunner _jobRunner;
    private readonly ILogger<DefaultAgentRunJobScheduler> _logger;

    public DefaultAgentRunJobScheduler(
        IAgentRunJobRunner jobRunner,
        ILogger<DefaultAgentRunJobScheduler>? logger = null)
    {
        _jobRunner = jobRunner ?? throw new ArgumentNullException(nameof(jobRunner));
        _logger = logger ?? NullLogger<DefaultAgentRunJobScheduler>.Instance;
    }

    public async Task<AgentRunJobSchedulerTickResult> RunOnceAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new AgentRunJobSchedulerOptions();
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        IReadOnlyList<AgentRunJobDescriptor> recoveredJobs = Array.Empty<AgentRunJobDescriptor>();

        if (options.RecoverBeforeDispatch)
        {
            AgentRunJobRecoveryPolicy recoveryPolicy = (options.RecoveryPolicy ?? new AgentRunJobRecoveryPolicy()) with
            {
                NowUtc = options.RecoveryPolicy?.NowUtc ?? nowUtc
            };
            recoveredJobs = await _jobRunner.RecoverAsync(recoveryPolicy, cancellationToken);
        }

        IReadOnlyList<AgentRunJobDescriptor> dispatchedJobs = await _jobRunner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(
                options.DispatchQuery,
                options.MaxDispatchCount,
                nowUtc),
            cancellationToken);

        _logger.LogTrace(
            "Agent run job scheduler tick completed. RecoveredCount={RecoveredCount}, DispatchedCount={DispatchedCount}",
            recoveredJobs.Count,
            dispatchedJobs.Count);

        return new AgentRunJobSchedulerTickResult(
            nowUtc,
            recoveredJobs,
            dispatchedJobs);
    }

    public async Task RunAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new AgentRunJobSchedulerOptions();
        TimeSpan pollInterval = options.PollInterval ?? DefaultPollInterval;
        if (pollInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Poll interval cannot be negative.");
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await RunOnceAsync(options, cancellationToken);
                if (pollInterval == TimeSpan.Zero)
                {
                    await Task.Yield();
                    continue;
                }

                await Task.Delay(pollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogTrace("Agent run job scheduler loop stopped by cancellation.");
        }
    }
}
