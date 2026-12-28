using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认 Agent 编排器。
/// </summary>
/// <remarks>
/// 当前这个类故意做得很薄，只是把调用转发给 <see cref="IAgentWorkflowRuntime"/>。
/// 这样 Host 依赖的是稳定的 Orchestrator 入口，而真正复杂的工作流逻辑可以放在 Runtime 中演进。
/// </remarks>
public sealed class DefaultAgentOrchestrator :
    IAgentOrchestrator,
    IExternalInputResumableAgentRuntime,
    IManagedExternalInputWorkflowRuntime
{
    private readonly IAgentWorkflowRuntime _runtime;
    private readonly IExternalInputResumableAgentRuntime? _externalInputRuntime;
    private readonly ILogger<DefaultAgentOrchestrator> _logger;

    /// <summary>
    /// 创建默认编排器。
    /// </summary>
    /// <param name="runtime">真正执行工作流的运行时。</param>
    /// <param name="logger">记录组件运行诊断的可选日志接口。</param>
    public DefaultAgentOrchestrator(
        IAgentWorkflowRuntime runtime,
        ILogger<DefaultAgentOrchestrator>? logger = null)
    {
        _runtime = runtime;
        _externalInputRuntime = runtime as IExternalInputResumableAgentRuntime;
        _logger = logger ?? NullLogger<DefaultAgentOrchestrator>.Instance;
    }

    /// <summary>
    /// 运行一次用户请求，直到完成、失败或等待审批。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="request">用户请求。</param>
    /// <param name="progress">可选进度事件回调，Host 可用它更新 UI。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>运行结果。</returns>
    public async Task<AgentRunResult> RunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Orchestrator received run request. AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}",
            agent.AgentId,
            request.SessionId,
            request.ThreadId);

        return await _runtime.RunAsync(agent, request, progress, cancellationToken);
    }

    /// <summary>
    /// 从审批点恢复工作流。
    /// </summary>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="request">审批恢复请求。</param>
    /// <param name="progress">可选进度事件回调。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>恢复后的运行结果。</returns>
    public async Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Orchestrator received approval resume request. AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}, ApprovalId={ApprovalId}, Decision={Decision}",
            agent.AgentId,
            request.SessionId,
            request.ThreadId,
            request.ApprovalId,
            request.Decision);

        return await _runtime.ResumeApprovalAsync(agent, request, progress, cancellationToken);
    }

    public Task<ExternalInputResumePreflightResult> PreflightResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        CancellationToken cancellationToken = default)
    {
        return RequireExternalInputRuntime().PreflightResumeExternalInputAsync(
            agent,
            request,
            cancellationToken);
    }

    public Task<AgentRunResult> ResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Orchestrator received external input resume request. AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}, RequestId={RequestId}",
            agent.AgentId,
            request.SessionId,
            request.ThreadId,
            request.RequestId);

        return RequireExternalInputRuntime().ResumeExternalInputAsync(
            agent,
            request,
            progress,
            cancellationToken);
    }

    private IExternalInputResumableAgentRuntime RequireExternalInputRuntime()
    {
        return _externalInputRuntime ??
            throw new NotSupportedException(
                "The configured workflow runtime does not support external input resume.");
    }

    public Task<AgentRunResult> ResumeManagedExternalInputAsync(AgentProfile agent,
        ManagedExternalInputResumeRequest request, IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default) =>
        (_runtime as IManagedExternalInputWorkflowRuntime ?? throw new NotSupportedException(
            "The configured runtime does not support managed external input."))
        .ResumeManagedExternalInputAsync(agent, request, progress, cancellationToken);
}
