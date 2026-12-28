using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认计划执行器。
/// </summary>
/// <remarks>
/// 当前版本不自己发起工具调用，而是把计划交回 Kernel 现有模型-工具循环。
/// 这样 Plan-and-Execute 先获得标准插槽，后续再接步骤级执行器时不需要改主循环。
/// </remarks>
public sealed class DefaultAgentPlanExecutor : IAgentPlanExecutor
{
    public static DefaultAgentPlanExecutor Instance { get; } = new();

    private DefaultAgentPlanExecutor()
    {
    }

    public async Task<AgentRunResult> ExecutePlanAsync(
        AgentPlanExecutionRequest request,
        AgentPlanExecutionDelegate executeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(executeAsync);
        cancellationToken.ThrowIfCancellationRequested();

        AgentPlan runningPlan = WithFirstStepStatus(request.Plan, AgentPlanStepStatus.Running);
        if (!ReferenceEquals(runningPlan, request.Plan))
        {
            await request.PlanStore.SavePlanAsync(runningPlan, cancellationToken);
        }

        AgentRunResult result = await executeAsync(runningPlan, request.Metadata, cancellationToken);
        AgentPlanStepStatus? terminalStepStatus = ResolveTerminalStepStatus(result);
        if (terminalStepStatus is not null)
        {
            AgentPlan updatedPlan = WithFirstStepStatus(runningPlan, terminalStepStatus.Value);
            await request.PlanStore.SavePlanAsync(updatedPlan, cancellationToken);
        }

        return result;
    }

    private static AgentPlan WithFirstStepStatus(
        AgentPlan plan,
        AgentPlanStepStatus status)
    {
        if (plan.Steps.Count == 0 || plan.Steps[0].Status == status)
        {
            return plan;
        }

        AgentPlanStep[] steps = plan.Steps.ToArray();
        steps[0] = steps[0] with { Status = status };
        return plan with { Steps = steps };
    }

    private static AgentPlanStepStatus? ResolveTerminalStepStatus(AgentRunResult result)
    {
        if (result.IsCompleted)
        {
            return AgentPlanStepStatus.Completed;
        }

        return result.Thread.Status is ConversationThreadStatus.Failed or ConversationThreadStatus.Cancelled
            ? AgentPlanStepStatus.Failed
            : null;
    }
}
