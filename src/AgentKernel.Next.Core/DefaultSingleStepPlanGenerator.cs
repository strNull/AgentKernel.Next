using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认单步骤计划生成器。
/// </summary>
/// <remarks>
/// 这个实现只把当前用户目标包装成一个通用计划，不做垂直领域规划。
/// 复杂规划可以通过替换 <see cref="IAgentPlanGenerator"/> 接入。
/// </remarks>
public sealed class DefaultSingleStepPlanGenerator : IAgentPlanGenerator
{
    public static DefaultSingleStepPlanGenerator Instance { get; } = new();

    private DefaultSingleStepPlanGenerator()
    {
    }

    public Task<AgentPlan> GeneratePlanAsync(
        AgentPlanGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string? goal = request.TurnAnchorMessage.GetPrimaryText();
        AgentPlan plan = AgentPlan.CreateSingleStep(
            request.Thread.ThreadId,
            request.Agent.AgentId,
            goal,
            metadata: CreateMetadata(request));

        return Task.FromResult(plan);
    }

    private static IReadOnlyDictionary<string, string> CreateMetadata(
        AgentPlanGenerationRequest request)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.SessionId] = request.Session.SessionId,
            [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
        };

        if (request.Metadata is not null)
        {
            foreach ((string key, string value) in request.Metadata)
            {
                metadata[key] = value;
            }
        }

        return metadata;
    }
}
