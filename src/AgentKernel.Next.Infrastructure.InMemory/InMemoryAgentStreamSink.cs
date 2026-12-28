using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory stream sink for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryAgentStreamSink : IAgentStreamSink
{
    private readonly List<AgentStreamEvent> _events = new();

    public IReadOnlyList<AgentStreamEvent> Events
    {
        get
        {
            lock (_events)
            {
                return _events.ToArray();
            }
        }
    }

    public Task PublishAsync(
        AgentStreamEvent @event,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        lock (_events)
        {
            _events.Add(@event);
        }

        return Task.CompletedTask;
    }
}
