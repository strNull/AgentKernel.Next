using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory memory access audit store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryMemoryAccessAuditStore : IMemoryAccessAuditStore
{
    private readonly List<MemoryAccessRecord> _records = new();

    public Task RecordAsync(
        MemoryAccessRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_records)
        {
            _records.Add(record);
        }

        return Task.CompletedTask;
    }

    public Task<MemoryAccessRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        lock (_records)
        {
            return Task.FromResult(_records.FirstOrDefault(record =>
                record.RecordId.Equals(recordId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<IReadOnlyList<MemoryAccessRecord>> QueryAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<MemoryAccessRecord>>(Array.Empty<MemoryAccessRecord>());
        }

        int take = Math.Min(query.Take, 1000);
        lock (_records)
        {
            IReadOnlyList<MemoryAccessRecord> result = _records
                .Where(record => MatchesQuery(record, query))
                .OrderByDescending(record => record.CreatedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    private static bool MatchesQuery(MemoryAccessRecord record, MemoryAccessAuditQuery query)
    {
        return Matches(record.Collection, query.Collection) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               (query.AccessKind is null || record.AccessKind == query.AccessKind) &&
               (query.IsAllowed is null || record.IsAllowed == query.IsAllowed) &&
               (query.FromUtc is null || record.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.CreatedAtUtc <= query.ToUtc);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
