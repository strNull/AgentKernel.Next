using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Agent 推理循环策略。
/// </summary>
/// <remarks>
/// Kernel 负责提供会话、上下文、模型、工具、审批、检查点等通用基础设施；
/// 策略负责决定一次 Agent 运行如何推进，例如 ReAct、Plan-and-Execute 或 Tool-use-only。
/// </remarks>
public interface IAgentReasoningStrategy
{
    /// <summary>
    /// 策略标识，用于日志、审计和诊断。
    /// </summary>
    string StrategyId { get; }

    /// <summary>
    /// 执行一次 Agent 推理流程。
    /// </summary>
    Task<AgentRunResult> ExecuteAsync(
        AgentReasoningStrategyContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 内置推理策略标识。
/// </summary>
public static class AgentReasoningStrategyIds
{
    public const string ReAct = "react";
    public const string PlanAndExecute = "plan-and-execute";
    public const string ToolUseOnly = "tool-use-only";
}

/// <summary>
/// 推理策略选择使用的通用 metadata key。
/// </summary>
public static class AgentReasoningStrategyMetadataKeys
{
    public const string StrategyId = "agent.reasoning.strategyId";
}

/// <summary>
/// 推理策略选择请求。
/// </summary>
public sealed record AgentReasoningStrategySelection(
    AgentProfile Agent,
    SessionDescriptor Session,
    ConversationThread Thread,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 根据运行上下文选择推理策略。
/// </summary>
public interface IAgentReasoningStrategyResolver
{
    IAgentReasoningStrategy Resolve(AgentReasoningStrategySelection selection);
}

/// <summary>
/// 推理策略执行所需的运行时上下文。
/// </summary>
public sealed record AgentReasoningStrategyContext(
    AgentProfile Agent,
    SessionDescriptor Session,
    ConversationThread Thread,
    MultimodalMessage TurnAnchorMessage,
    int StartIteration,
    WorkflowCheckpoint? IncomingCheckpoint,
    IReadOnlyList<ToolResult> ToolResults,
    ModelResponseFormat? ResponseFormat,
    IProgress<OrchestrationEvent>? Progress,
    IAgentPlanStore PlanStore,
    Func<CancellationToken, Task<AgentRunResult>> ExecuteReActAsync,
    Func<AgentReasoningLoopOptions, CancellationToken, Task<AgentRunResult>> ExecuteLoopAsync,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 通用推理循环选项。
/// </summary>
public sealed record AgentReasoningLoopOptions(
    bool RequireToolCallBeforeCompletion = false,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static AgentReasoningLoopOptions ReAct { get; } = new();

    public static AgentReasoningLoopOptions ToolUseOnly { get; } = new(
        RequireToolCallBeforeCompletion: true,
        Metadata: new Dictionary<string, string>
        {
            [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.ToolUseOnly
        });

    public static AgentReasoningLoopOptions ForPlan(AgentPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        AgentPlanStep? firstStep = plan.Steps.FirstOrDefault();
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute,
            [AgentPlanMetadataKeys.PlanId] = plan.PlanId,
            [AgentPlanMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
        };

        if (!string.IsNullOrWhiteSpace(plan.Goal))
        {
            metadata[AgentPlanMetadataKeys.Goal] = plan.Goal;
        }

        if (firstStep is not null)
        {
            metadata[AgentPlanMetadataKeys.PlanStepId] = firstStep.StepId;
            metadata[AgentPlanMetadataKeys.PlanStepStatus] = firstStep.Status.ToString();
        }

        return new AgentReasoningLoopOptions(Metadata: metadata);
    }
}

/// <summary>
/// 基于策略 ID 的推理策略注册表。
/// </summary>
public sealed class AgentReasoningStrategyRegistry : IAgentReasoningStrategyResolver
{
    private readonly IReadOnlyDictionary<string, IAgentReasoningStrategy> _strategies;
    private readonly string _defaultStrategyId;

    public AgentReasoningStrategyRegistry(
        IEnumerable<IAgentReasoningStrategy> strategies,
        string defaultStrategyId = AgentReasoningStrategyIds.ReAct)
    {
        ArgumentNullException.ThrowIfNull(strategies);

        Dictionary<string, IAgentReasoningStrategy> registry = new(StringComparer.OrdinalIgnoreCase);
        foreach (IAgentReasoningStrategy strategy in strategies)
        {
            ArgumentNullException.ThrowIfNull(strategy);
            if (string.IsNullOrWhiteSpace(strategy.StrategyId))
            {
                throw new ArgumentException("Reasoning strategy id is required.", nameof(strategies));
            }

            if (!registry.TryAdd(strategy.StrategyId, strategy))
            {
                throw new InvalidOperationException(
                    $"A reasoning strategy has already been registered for id '{strategy.StrategyId}'.");
            }
        }

        if (registry.Count == 0)
        {
            throw new ArgumentException("At least one reasoning strategy is required.", nameof(strategies));
        }

        if (string.IsNullOrWhiteSpace(defaultStrategyId))
        {
            throw new ArgumentException("Default reasoning strategy id is required.", nameof(defaultStrategyId));
        }

        if (!registry.ContainsKey(defaultStrategyId))
        {
            throw new InvalidOperationException(
                $"Default reasoning strategy '{defaultStrategyId}' was not registered.");
        }

        _strategies = registry;
        _defaultStrategyId = defaultStrategyId;
    }

    public static AgentReasoningStrategyRegistry CreateDefault(
        IAgentReasoningStrategy? defaultStrategy = null,
        IEnumerable<IAgentReasoningStrategy>? additionalStrategies = null,
        IAgentReasoningStrategy? planAndExecuteStrategy = null)
    {
        IAgentReasoningStrategy effectiveDefault = defaultStrategy ?? DefaultReActReasoningStrategy.Instance;
        List<IAgentReasoningStrategy> strategies = new();
        AddStrategyIfMissing(strategies, effectiveDefault);
        AddStrategyIfMissing(strategies, DefaultReActReasoningStrategy.Instance);
        AddStrategyIfMissing(strategies, planAndExecuteStrategy ?? PlanAndExecuteReasoningStrategy.Instance);
        AddStrategyIfMissing(strategies, ToolUseOnlyReasoningStrategy.Instance);

        if (additionalStrategies is not null)
        {
            foreach (IAgentReasoningStrategy strategy in additionalStrategies)
            {
                AddStrategyIfMissing(strategies, strategy);
            }
        }

        return new AgentReasoningStrategyRegistry(strategies, effectiveDefault.StrategyId);
    }

    public IAgentReasoningStrategy Resolve(AgentReasoningStrategySelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);

        string strategyId = ResolveStrategyId(selection) ?? _defaultStrategyId;
        if (_strategies.TryGetValue(strategyId, out IAgentReasoningStrategy? strategy))
        {
            return strategy;
        }

        throw new InvalidOperationException(
            $"Reasoning strategy '{strategyId}' was requested but is not registered.");
    }

    private static string? ResolveStrategyId(AgentReasoningStrategySelection selection)
    {
        if (TryGetStrategyId(selection.Metadata, out string? metadataStrategyId))
        {
            return metadataStrategyId;
        }

        if (TryGetStrategyId(selection.Thread.Metadata, out string? threadStrategyId))
        {
            return threadStrategyId;
        }

        if (TryGetStrategyId(selection.Agent.Metadata, out string? agentStrategyId))
        {
            return agentStrategyId;
        }

        return null;
    }

    private static bool TryGetStrategyId(
        IReadOnlyDictionary<string, string>? metadata,
        out string? strategyId)
    {
        strategyId = null;
        if (metadata is null ||
            !metadata.TryGetValue(AgentReasoningStrategyMetadataKeys.StrategyId, out string? value) ||
            string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        strategyId = value;
        return true;
    }

    private static void AddStrategyIfMissing(
        List<IAgentReasoningStrategy> strategies,
        IAgentReasoningStrategy strategy)
    {
        if (!strategies.Any(existing => string.Equals(
                existing.StrategyId,
                strategy.StrategyId,
                StringComparison.OrdinalIgnoreCase)))
        {
            strategies.Add(strategy);
        }
    }
}

/// <summary>
/// 默认 ReAct 推理策略。
/// </summary>
public sealed class DefaultReActReasoningStrategy : IAgentReasoningStrategy
{
    public static DefaultReActReasoningStrategy Instance { get; } = new();

    private DefaultReActReasoningStrategy()
    {
    }

    public string StrategyId => AgentReasoningStrategyIds.ReAct;

    public Task<AgentRunResult> ExecuteAsync(
        AgentReasoningStrategyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return context.ExecuteReActAsync(cancellationToken);
    }
}

/// <summary>
/// 工具优先推理策略。
/// </summary>
/// <remarks>
/// 该策略要求模型至少规划并执行过一个工具，才允许工作流正常完成。
/// 它仍然复用 Kernel 的通用工具、审批、检查点和审计流程，不绑定任何具体垂直领域。
/// </remarks>
public sealed class ToolUseOnlyReasoningStrategy : IAgentReasoningStrategy
{
    public static ToolUseOnlyReasoningStrategy Instance { get; } = new();

    private ToolUseOnlyReasoningStrategy()
    {
    }

    public string StrategyId => AgentReasoningStrategyIds.ToolUseOnly;

    public Task<AgentRunResult> ExecuteAsync(
        AgentReasoningStrategyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return context.ExecuteLoopAsync(AgentReasoningLoopOptions.ToolUseOnly, cancellationToken);
    }
}

/// <summary>
/// 最小 Plan-and-Execute 推理策略。
/// </summary>
/// <remarks>
/// 当前版本只建立通用计划骨架，并复用 Kernel 已有的模型、工具、审批、checkpoint 主循环。
/// 多步骤规划器、步骤级执行器和计划存储可以在这个策略 ID 下继续演进。
/// </remarks>
public sealed class PlanAndExecuteReasoningStrategy : IAgentReasoningStrategy
{
    public static PlanAndExecuteReasoningStrategy Instance { get; } = new();

    private readonly IAgentPlanExecutor _planExecutor;
    private readonly IAgentPlanGenerator _planGenerator;

    public PlanAndExecuteReasoningStrategy(
        IAgentPlanGenerator? planGenerator = null,
        IAgentPlanExecutor? planExecutor = null)
    {
        _planGenerator = planGenerator ?? DefaultSingleStepPlanGenerator.Instance;
        _planExecutor = planExecutor ?? DefaultAgentPlanExecutor.Instance;
    }

    public string StrategyId => AgentReasoningStrategyIds.PlanAndExecute;

    public async Task<AgentRunResult> ExecuteAsync(
        AgentReasoningStrategyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (await TryExecuteIncomingPlanAsync(context, cancellationToken) is { } resumedResult)
        {
            return resumedResult;
        }

        AgentPlan plan = await _planGenerator.GeneratePlanAsync(
            new AgentPlanGenerationRequest(
                context.Agent,
                context.Session,
                context.Thread,
                context.TurnAnchorMessage,
                context.IncomingCheckpoint,
                context.Metadata),
            cancellationToken);
        plan = NormalizeGeneratedPlan(plan, context);

        await context.PlanStore.SavePlanAsync(plan, cancellationToken);
        return await ExecutePlanAsync(context, plan, AgentReasoningLoopOptions.ForPlan(plan).Metadata, cancellationToken);
    }

    private async Task<AgentRunResult?> TryExecuteIncomingPlanAsync(
        AgentReasoningStrategyContext context,
        CancellationToken cancellationToken)
    {
        if (context.IncomingCheckpoint?.Metadata is null ||
            !context.IncomingCheckpoint.Metadata.TryGetValue(AgentPlanMetadataKeys.PlanId, out string? planId) ||
            string.IsNullOrWhiteSpace(planId))
        {
            return null;
        }

        AgentPlan plan = await context.PlanStore.GetPlanAsync(planId, cancellationToken)
                         ?? CreateRecoveredPlan(context, planId);
        Dictionary<string, string> metadata = new(context.IncomingCheckpoint.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute,
            [AgentPlanMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
        };

        return await ExecutePlanAsync(context, plan, metadata, cancellationToken);
    }

    private Task<AgentRunResult> ExecutePlanAsync(
        AgentReasoningStrategyContext context,
        AgentPlan plan,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        return _planExecutor.ExecutePlanAsync(
            new AgentPlanExecutionRequest(
                context.Agent,
                context.Session,
                context.Thread,
                plan,
                context.PlanStore,
                context.IncomingCheckpoint,
                metadata),
            (candidatePlan, executionMetadata, token) => context.ExecuteLoopAsync(
                new AgentReasoningLoopOptions(
                    Metadata: executionMetadata ?? AgentReasoningLoopOptions.ForPlan(candidatePlan).Metadata),
                token),
            cancellationToken);
    }

    private static AgentPlan NormalizeGeneratedPlan(
        AgentPlan plan,
        AgentReasoningStrategyContext context)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.ThreadId.Equals(context.Thread.ThreadId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Generated plan does not belong to the current thread.");
        }

        if (!plan.AgentId.Equals(context.Agent.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Generated plan does not belong to the current agent.");
        }

        Dictionary<string, string> metadata = plan.Metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(plan.Metadata, StringComparer.OrdinalIgnoreCase);
        metadata[OrchestrationEventMetadataKeys.SessionId] = context.Session.SessionId;
        metadata[AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute;

        return plan with { Metadata = metadata };
    }

    private static AgentPlan CreateRecoveredPlan(
        AgentReasoningStrategyContext context,
        string planId)
    {
        string? goal = context.IncomingCheckpoint?.Metadata is not null &&
                       context.IncomingCheckpoint.Metadata.TryGetValue(AgentPlanMetadataKeys.Goal, out string? metadataGoal)
            ? metadataGoal
            : context.TurnAnchorMessage.GetPrimaryText();

        return AgentPlan.CreateSingleStep(
            context.Thread.ThreadId,
            context.Agent.AgentId,
            goal,
            metadata: new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.SessionId] = context.Session.SessionId,
                [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
            }) with
        {
            PlanId = planId
        };
    }
}
