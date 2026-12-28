using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory orchestration event store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryOrchestrationEventStore : IOrchestrationEventStore
{
    private readonly List<OrchestrationEvent> _events = new();

    public Task RecordAsync(
        OrchestrationEvent @event,
        CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            _events.Add(@event);
        }

        return Task.CompletedTask;
    }

    public Task<OrchestrationEvent?> GetAsync(
        string eventId,
        CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            return Task.FromResult(_events.FirstOrDefault(@event =>
                @event.EventId.Equals(eventId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<IReadOnlyList<OrchestrationEvent>> QueryAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<OrchestrationEvent>>(Array.Empty<OrchestrationEvent>());
        }

        int take = Math.Min(query.Take, 1000);

        lock (_events)
        {
            IReadOnlyList<OrchestrationEvent> result = _events
                .Where(@event => MatchesQuery(@event, query))
                .OrderByDescending(@event => @event.CreatedAtUtc)
                .ThenBy(@event => @event.EventType)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    private static bool MatchesQuery(OrchestrationEvent @event, OrchestrationEventQuery query)
    {
        return Matches(@event.SessionId, query.SessionId) &&
               Matches(GetThreadId(@event), query.ThreadId) &&
               (query.EventType is null || @event.EventType == query.EventType) &&
               (query.FromUtc is null || @event.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || @event.CreatedAtUtc <= query.ToUtc);
    }

    private static string? GetThreadId(OrchestrationEvent @event)
    {
        return @event.Metadata is not null &&
               @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.ThreadId, out string? threadId)
            ? threadId
            : null;
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
