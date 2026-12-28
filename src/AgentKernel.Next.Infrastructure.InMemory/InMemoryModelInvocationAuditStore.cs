using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory model invocation audit store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryModelInvocationAuditStore : IModelInvocationAuditStore
{
    private readonly List<ModelInvocationRecord> _records = new();

    public Task RecordAsync(
        ModelInvocationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_records)
        {
            _records.Add(record);
        }

        return Task.CompletedTask;
    }

    public Task<ModelInvocationRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        lock (_records)
        {
            return Task.FromResult(_records.FirstOrDefault(record =>
                record.RecordId.Equals(recordId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<IReadOnlyList<ModelInvocationRecord>> QueryAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<ModelInvocationRecord>>(Array.Empty<ModelInvocationRecord>());
        }

        int take = Math.Min(query.Take, 1000);
        lock (_records)
        {
            IReadOnlyList<ModelInvocationRecord> result = _records
                .Where(record => MatchesQuery(record, query))
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    private static bool MatchesQuery(ModelInvocationRecord record, ModelInvocationAuditQuery query)
    {
        return Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.ProviderName, query.ProviderName) &&
               Matches(record.ModelName, query.ModelName) &&
               (query.Kind is null || record.Kind == query.Kind) &&
               (query.Success is null || record.Success == query.Success) &&
               (query.FromUtc is null || record.StartedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.StartedAtUtc <= query.ToUtc);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
