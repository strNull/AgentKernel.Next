using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// No-op run control store used when the host does not need external cancellation or suspension.
/// </summary>
public sealed class NullAgentRunControlStore : IAgentRunControlStore
{
    public static NullAgentRunControlStore Instance { get; } = new();

    private NullAgentRunControlStore()
    {
    }

    public Task SignalAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task<AgentRunControlSignal?> GetLatestAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<AgentRunControlSignal?>(null);
    }

    public Task ClearAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
