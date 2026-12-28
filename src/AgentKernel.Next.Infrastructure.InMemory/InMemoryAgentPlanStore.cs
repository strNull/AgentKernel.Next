using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// 内存版 Agent 计划存储，用于测试、Demo 和轻量 Host。
/// </summary>
public sealed class InMemoryAgentPlanStore : IAgentPlanStore
{
    private readonly List<AgentPlan> _plans = new();
    private readonly List<PlanCheckpoint> _checkpoints = new();

    public Task SavePlanAsync(
        AgentPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        lock (_plans)
        {
            _plans.RemoveAll(item => item.PlanId.Equals(plan.PlanId, StringComparison.OrdinalIgnoreCase));
            _plans.Add(plan);
        }

        return Task.CompletedTask;
    }

    public Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        lock (_plans)
        {
            AgentPlan? plan = _plans.FirstOrDefault(item =>
                item.PlanId.Equals(planId, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(plan);
        }
    }

    public Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<AgentPlan>>(Array.Empty<AgentPlan>());
        }

        int take = Math.Min(query.Take, 1000);
        lock (_plans)
        {
            IReadOnlyList<AgentPlan> result = _plans
                .Where(plan => MatchesQuery(plan, query))
                .OrderByDescending(plan => plan.CreatedAtUtc)
                .ThenBy(plan => plan.PlanId, StringComparer.OrdinalIgnoreCase)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task SavePlanCheckpointAsync(
        PlanCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        lock (_checkpoints)
        {
            _checkpoints.Add(checkpoint);
        }

        return Task.CompletedTask;
    }

    public Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        lock (_checkpoints)
        {
            PlanCheckpoint? checkpoint = _checkpoints
                .Where(item => item.PlanId.Equals(planId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.CheckpointId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            return Task.FromResult(checkpoint);
        }
    }

    private static bool MatchesQuery(AgentPlan plan, AgentPlanQuery query)
    {
        string? sessionId = plan.Metadata is not null &&
                            plan.Metadata.TryGetValue(OrchestrationEventMetadataKeys.SessionId, out string? value)
            ? value
            : null;

        return Matches(sessionId, query.SessionId) &&
               Matches(plan.ThreadId, query.ThreadId) &&
               Matches(plan.AgentId, query.AgentId) &&
               (query.FromUtc is null || plan.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || plan.CreatedAtUtc <= query.ToUtc);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
