using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>Thread-safe decision reservations for tests. This backend cannot survive process exit.</summary>
public sealed class InMemoryAgentDecisionStore : IAgentDecisionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentDecisionRecord> _records = new(StringComparer.Ordinal);
    public bool IsDurable => false;
    public int CandidateValidationContractVersion => 1;

    public Task<AgentDecisionRecord?> GetAsync(AgentDecisionKey key, CancellationToken cancellationToken = default)
    {
        string identity = AgentDecisionStoreRules.StableKeyHash(key);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_records.TryGetValue(identity, out AgentDecisionRecord? record) && record.Key == key
                ? AgentDecisionStoreRules.Clone(record) : null);
    }

    public Task<AgentDecisionStoreResult> TryCreateAsync(AgentDecisionRecord record, CancellationToken cancellationToken = default)
    {
        record = AgentDecisionStoreRules.Clone(record);
        AgentDecisionStoreRules.ValidateCreate(record);
        cancellationToken.ThrowIfCancellationRequested();
        string key = AgentDecisionStoreRules.StableKeyHash(record.Key);
        lock (_gate)
        {
            if (_records.TryGetValue(key, out AgentDecisionRecord? current))
                return Task.FromResult(Result(AgentDecisionStoreRules.SameIdentity(current, record)
                    ? AgentDecisionOutcome.Idempotent : AgentDecisionOutcome.Conflict, current));
            _records.Add(key, record);
            return Task.FromResult(Result(AgentDecisionOutcome.Created, record));
        }
    }

    public Task<AgentDecisionStoreResult> TryUpdateAsync(AgentDecisionRecord record, long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        record = AgentDecisionStoreRules.Clone(record);
        AgentDecisionStoreRules.ValidateRecord(record);
        cancellationToken.ThrowIfCancellationRequested();
        string key = AgentDecisionStoreRules.StableKeyHash(record.Key);
        lock (_gate)
        {
            if (!_records.TryGetValue(key, out AgentDecisionRecord? current))
                return Task.FromResult(new AgentDecisionStoreResult(AgentDecisionOutcome.NotFound));
            if (expectedVersion == record.Version - 1 && AgentDecisionStoreRules.Equivalent(current, record))
                return Task.FromResult(Result(AgentDecisionOutcome.Idempotent, current));
            if (!AgentDecisionStoreRules.CanUpdate(current, record, expectedVersion))
                return Task.FromResult(Result(AgentDecisionOutcome.Conflict, current));
            _records[key] = record;
            return Task.FromResult(Result(AgentDecisionOutcome.Updated, record));
        }
    }

    private static AgentDecisionStoreResult Result(AgentDecisionOutcome outcome, AgentDecisionRecord record) =>
        new(outcome, AgentDecisionStoreRules.Clone(record));
}
