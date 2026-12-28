using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory run control store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryAgentRunControlStore : IAgentRunControlStore
{
    private readonly ConcurrentDictionary<string, List<AgentRunControlSignal>> _signals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<AgentRunControlSignal>> _observations = new(StringComparer.OrdinalIgnoreCase);

    public Task SignalAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        List<AgentRunControlSignal> signals = _signals.GetOrAdd(signal.ThreadId, _ => new List<AgentRunControlSignal>());
        lock (signals)
        {
            AgentRunControlSignal observation = signal with { Metadata = signal.Metadata is null ? null : new Dictionary<string, string>(signal.Metadata) };
            _observations.GetOrAdd(signal.ThreadId, _ => new()).Add(observation);
            signals.Add(signal);
        }

        return Task.CompletedTask;
    }

    public Task<AgentRunControlSignal?> GetSignalAsync(
        string threadId, string signalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_signals.TryGetValue(threadId, out List<AgentRunControlSignal>? signals))
            return Task.FromResult<AgentRunControlSignal?>(null);
        lock (signals)
        {
            AgentRunControlSignal[] matches = _observations.GetOrAdd(threadId, _ => new())
                .Where(s => s.ThreadId == threadId && s.SignalId == signalId)
                .DistinctBy(s => System.Text.Json.JsonSerializer.Serialize(s)).Take(2).ToArray();
            return Task.FromResult(matches.Length == 1
                ? matches[0] with { Metadata = matches[0].Metadata is null ? null : new Dictionary<string, string>(matches[0].Metadata!) }
                : null);
        }
    }

    public Task<AgentRunControlSignal?> GetLatestAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        if (!_signals.TryGetValue(threadId, out List<AgentRunControlSignal>? signals))
        {
            return Task.FromResult<AgentRunControlSignal?>(null);
        }

        lock (signals)
        {
            AgentRunControlSignal? latest = signals
                .OrderByDescending(signal => signal.CreatedAtUtc)
                .FirstOrDefault(signal => signal.Kind is AgentRunControlSignalKind.Cancel or AgentRunControlSignalKind.Suspend);

            return Task.FromResult(latest);
        }
    }

    public Task ClearAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default)
    {
        if (!_signals.TryGetValue(threadId, out List<AgentRunControlSignal>? signals))
        {
            return Task.CompletedTask;
        }

        lock (signals)
        {
            if (string.IsNullOrWhiteSpace(signalId))
            {
                signals.Clear();
            }
            else
            {
                signals.RemoveAll(signal => signal.SignalId.Equals(signalId, StringComparison.OrdinalIgnoreCase));
            }
        }

        return Task.CompletedTask;
    }
}
