using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory tool execution audit store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryToolExecutionAuditStore : IToolExecutionAuditStore
{
    private readonly List<ToolExecutionRecord> _records = new();

    public Task RecordAsync(
        ToolExecutionRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_records)
        {
            _records.Add(record);
        }

        return Task.CompletedTask;
    }

    public Task<ToolExecutionRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        lock (_records)
        {
            ToolExecutionRecord? record = _records.FirstOrDefault(item =>
                item.RecordId.Equals(recordId, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<ToolExecutionRecord>> QueryAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<ToolExecutionRecord>>(Array.Empty<ToolExecutionRecord>());
        }

        int take = Math.Min(query.Take, 1000);
        lock (_records)
        {
            IReadOnlyList<ToolExecutionRecord> result = _records
                .Where(record => MatchesQuery(record, query))
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    private static bool MatchesQuery(ToolExecutionRecord record, ToolExecutionAuditQuery query)
    {
        return Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.CapabilityId, query.CapabilityId) &&
               Matches(record.ToolId, query.ToolId) &&
               (query.Success is null || record.Success == query.Success) &&
               (query.FailureKind is null || record.FailureKind == query.FailureKind) &&
               Matches(record.Code, query.Code) &&
               (query.FromUtc is null || record.StartedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.StartedAtUtc <= query.ToUtc);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
