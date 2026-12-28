using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 不持久化任何计划的空实现。
/// </summary>
public sealed class NullAgentPlanStore : IAgentPlanStore
{
    public static NullAgentPlanStore Instance { get; } = new();

    private NullAgentPlanStore()
    {
    }

    public Task SavePlanAsync(
        AgentPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AgentPlan?>(null);
    }

    public Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<AgentPlan>>(Array.Empty<AgentPlan>());
    }

    public Task SavePlanCheckpointAsync(
        PlanCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<PlanCheckpoint?>(null);
    }
}
