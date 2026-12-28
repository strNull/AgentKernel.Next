namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Generic attachment kind supplied by a host before it is normalized into kernel message parts.
/// </summary>
public enum AgentHostAttachmentKind
{
    Text = 0,
    Image = 1,
    Audio = 2,
    Video = 3,
    File = 4,
    Uri = 5,
    Artifact = 6,
    StructuredData = 7,
    Binary = 8
}

/// <summary>
/// Host-provided attachment that can be converted into a multimodal message part.
/// </summary>
public sealed record AgentHostAttachment(
    AgentHostAttachmentKind Kind,
    string? Name = null,
    string? MimeType = null,
    string? Uri = null,
    byte[]? Data = null,
    string? Text = null,
    ArtifactRef? Artifact = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Normalized host turn input before it enters the agent workflow.
/// </summary>
public sealed record AgentHostTurnInput(
    string SessionId,
    string? Text = null,
    string? ThreadId = null,
    string? Name = null,
    IReadOnlyList<AgentHostAttachment>? Attachments = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Host 原生输入的运行前预检请求；由 Kernel 负责归一化为标准运行请求。
/// </summary>
public sealed record AgentHostRunPreflightRequest(
    AgentProfile Agent,
    AgentHostTurnInput Input,
    bool RequireStreaming = false,
    bool IncludeDeniedTools = true,
    bool IncludeRiskSummaries = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Host request used to resume an approval checkpoint.
/// </summary>
public sealed record AgentHostApprovalResumeInput(
    string SessionId,
    string ThreadId,
    string ApprovalId,
    ApprovalDecisionKind Decision,
    string? Comment = null,
    string? Text = null,
    string? Name = null,
    IReadOnlyList<AgentHostAttachment>? Attachments = null);

/// <summary>
/// Host 原生输入的审批恢复预检请求；由 Kernel 负责归一化为标准审批恢复请求。
/// </summary>
public sealed record AgentHostApprovalResumePreflightRequest(
    AgentProfile Agent,
    AgentHostApprovalResumeInput Input,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Converts host-native input into kernel workflow requests.
/// </summary>
public interface IAgentHostAdapter
{
    MultimodalMessage ToUserMessage(AgentHostTurnInput input);

    AgentRunRequest ToRunRequest(AgentHostTurnInput input);

    ApprovalResumeRequest ToApprovalResumeRequest(AgentHostApprovalResumeInput input);
}

/// <summary>
/// Kernel 运行入口。
/// </summary>
public interface IAgentKernelRuns : IAgentOrchestrator
{
    /// <summary>
    /// 使用 Host 原生输入运行一次 Agent。
    /// </summary>
    Task<AgentRunResult> RunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再运行一次 Agent；预检失败时不启动工作流、调用模型或执行工具。
    /// </summary>
    Task<AgentRunStartResult> TryRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再运行一次 Agent。
    /// </summary>
    Task<AgentRunStartResult> TryRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用标准运行请求启动流式 Agent 运行。
    /// </summary>
    Task<AgentRunResult> RunStreamingAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再启动流式 Agent 运行；预检失败时不向 stream sink 发布事件。
    /// </summary>
    Task<AgentRunStartResult> TryRunStreamingAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入启动流式 Agent 运行。
    /// </summary>
    Task<AgentRunResult> RunStreamingAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再启动流式 Agent 运行；预检失败时不向 stream sink 发布事件。
    /// </summary>
    Task<AgentRunStartResult> TryRunStreamingAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生审批输入恢复工作流。
    /// </summary>
    Task<AgentRunResult> ResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再恢复审批工作流；预检失败时不写入审批结果或恢复执行。
    /// </summary>
    Task<ApprovalResumeResult> TryResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再恢复审批工作流。
    /// </summary>
    Task<ApprovalResumeResult> TryResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用标准审批恢复请求启动流式恢复。
    /// </summary>
    Task<AgentRunResult> ResumeApprovalStreamingAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再启动流式审批恢复；预检失败时不向 stream sink 发布事件。
    /// </summary>
    Task<ApprovalResumeResult> TryResumeApprovalStreamingAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生审批输入启动流式恢复。
    /// </summary>
    Task<AgentRunResult> ResumeApprovalStreamingAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再启动流式审批恢复；预检失败时不向 stream sink 发布事件。
    /// </summary>
    Task<ApprovalResumeResult> TryResumeApprovalStreamingAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink streamSink,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 状态、消息、诊断和审计查询入口。
/// </summary>
public interface IAgentKernelQueries
{
    /// <summary>
    /// 获取某条任务线的聚合诊断快照。
    /// </summary>
    Task<AgentRunSnapshot> GetSnapshotAsync(
        AgentRunSnapshotRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某条任务线的可回放时间线。
    /// </summary>
    Task<AgentRunTimeline> GetTimelineAsync(
        AgentRunTimelineRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询轻量运行摘要。
    /// </summary>
    Task<IReadOnlyList<AgentRunSummary>> QueryRunSummariesAsync(
        AgentRunSummaryQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询会话列表。
    /// </summary>
    Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定会话。
    /// </summary>
    Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取任务线状态。
    /// </summary>
    Task<ConversationThread?> GetThreadAsync(
        string threadId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询任务线列表。
    /// </summary>
    Task<IReadOnlyList<ConversationThread>> QueryThreadsAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取任务线消息。
    /// </summary>
    Task<IReadOnlyList<MultimodalMessage>> GetThreadMessagesAsync(
        string threadId,
        int take = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定工作流快照。
    /// </summary>
    Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取任务线最新工作流快照。
    /// </summary>
    Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 校验 Agent 配置和当前 Kernel 目录是否一致。
    /// </summary>
    Task<AgentProfileValidationResult> ValidateAgentProfileAsync(
        AgentProfileValidationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取 Agent 综合配置报告，聚合校验、能力、工具和 Skill 视图。
    /// </summary>
    Task<AgentConfigurationReport> GetAgentConfigurationReportAsync(
        AgentConfigurationReportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取当前已启用并加载的能力包定义列表。
    /// </summary>
    Task<IReadOnlyList<CapabilityPackDefinition>> GetCapabilityPacksAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定已启用能力包定义。
    /// </summary>
    Task<CapabilityPackDefinition?> GetCapabilityPackAsync(
        string packId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取能力包健康状态；包括已禁用能力包的健康状态。
    /// </summary>
    Task<CapabilityPackHealth?> GetCapabilityPackHealthAsync(
        string packId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取能力包报告列表，聚合定义、健康状态和诊断信息。
    /// </summary>
    Task<IReadOnlyList<CapabilityPackReport>> GetCapabilityPackReportsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定能力包报告。
    /// </summary>
    Task<CapabilityPackReport?> GetCapabilityPackReportAsync(
        string packId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取当前 Kernel 已注册的能力定义列表。
    /// </summary>
    Task<IReadOnlyList<CapabilityDefinition>> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Agent 面对当前能力目录时的授权报告。
    /// </summary>
    Task<AgentCapabilityAccessReport> GetCapabilityAccessReportAsync(
        AgentCapabilityAccessReportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定能力定义。
    /// </summary>
    Task<CapabilityDefinition?> GetCapabilityDefinitionAsync(
        string capabilityId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定工具定义。
    /// </summary>
    Task<ToolDefinition?> GetToolDefinitionAsync(
        string toolId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Agent 当前可见的工具定义列表。
    /// </summary>
    Task<IReadOnlyList<ToolDefinition>> GetAvailableToolsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Agent 面对当前工具目录时的访问、审批和风险报告。
    /// </summary>
    Task<AgentToolAccessReport> GetToolAccessReportAsync(
        AgentToolAccessReportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预检一次工具调用，不执行工具，只返回目录、策略、参数校验和风险摘要结果。
    /// </summary>
    Task<ToolUsePreflightResult> PreflightToolUseAsync(
        ToolUsePreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预检一次模型请求，判断当前模型客户端是否支持请求中的图片、工具、结构化输出和流式要求。
    /// </summary>
    Task<ModelRequestPreflightResult> PreflightModelRequestAsync(
        ModelRequestPreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预检一次 Agent 运行，不写入会话、不调用模型、不执行工具。
    /// </summary>
    Task<AgentRunPreflightResult> PreflightRunAsync(
        AgentRunPreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入预检一次 Agent 运行，由 Kernel 负责消息归一化。
    /// </summary>
    Task<AgentRunPreflightResult> PreflightRunAsync(
        AgentHostRunPreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Agent 当前可用的 Skill 定义列表。
    /// </summary>
    Task<IReadOnlyList<SkillDefinition>> GetAvailableSkillsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Agent 面对当前 Skill 注册表时的启用报告。
    /// </summary>
    Task<AgentSkillAccessReport> GetSkillAccessReportAsync(
        AgentSkillAccessReportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定 Skill 定义。
    /// </summary>
    Task<SkillDefinition?> GetSkillDefinitionAsync(
        string skillId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询工具执行审计记录。
    /// </summary>
    Task<IReadOnlyList<ToolExecutionRecord>> QueryToolExecutionsAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定工具执行审计记录。
    /// </summary>
    Task<ToolExecutionRecord?> GetToolExecutionAsync(
        string recordId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 解释某个工具的风险摘要，供审批弹窗、审计面板或 Host 安全提示使用。
    /// </summary>
    Task<ToolRiskSummary?> ExplainToolRiskAsync(
        ToolRiskExplainRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询模型调用审计记录。
    /// </summary>
    Task<IReadOnlyList<ModelInvocationRecord>> QueryModelInvocationsAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定模型调用审计记录。
    /// </summary>
    Task<ModelInvocationRecord?> GetModelInvocationAsync(
        string recordId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询编排事件。
    /// </summary>
    Task<IReadOnlyList<OrchestrationEvent>> QueryOrchestrationEventsAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定编排事件。
    /// </summary>
    Task<OrchestrationEvent?> GetOrchestrationEventAsync(
        string eventId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询记忆访问审计记录。
    /// </summary>
    Task<IReadOnlyList<MemoryAccessRecord>> QueryMemoryAccessAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定记忆访问审计记录。
    /// </summary>
    Task<MemoryAccessRecord?> GetMemoryAccessAsync(
        string recordId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 标准错误查询入口。
/// </summary>
public interface IAgentKernelErrors
{
    /// <summary>
    /// 查询从事件和审计记录中还原出的标准错误列表。
    /// </summary>
    Task<IReadOnlyList<AgentKernelErrorOccurrence>> QueryErrorsAsync(
        AgentKernelErrorQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 记忆入口。
/// </summary>
public interface IAgentKernelMemory
{
    /// <summary>
    /// 写入记忆文档。
    /// </summary>
    Task<MemoryIngestionResult> IngestMemoryAsync(
        MemoryIngestionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按集合和文档 id 读取一条长期记忆文档。
    /// </summary>
    Task<MemoryDocument?> GetMemoryDocumentAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按通用过滤条件查询长期记忆文档。
    /// </summary>
    Task<IReadOnlyList<MemoryDocument>> QueryMemoryDocumentsAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按集合和文档 id 删除一条长期记忆文档。
    /// </summary>
    Task<bool> DeleteMemoryDocumentAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除一条长期记忆文档，并携带权限主体与审计上下文。
    /// </summary>
    Task<bool> DeleteMemoryDocumentAsync(
        MemoryDocumentDeleteRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 产物入口。
/// </summary>
public interface IAgentKernelArtifacts
{
    /// <summary>
    /// 保存 Agent 产物。
    /// </summary>
    Task<AgentArtifact> SaveArtifactAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取 Agent 产物元数据。
    /// </summary>
    Task<AgentArtifact?> GetArtifactAsync(
        string artifactId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 打开 Agent 产物内容读取流。
    /// </summary>
    Task<Stream> OpenArtifactReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询 Agent 产物。
    /// </summary>
    Task<IReadOnlyList<AgentArtifact>> QueryArtifactsAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 审批入口。
/// </summary>
public interface IAgentKernelApprovals
{
    /// <summary>
    /// 预检一次审批恢复，不写入审批结果、不恢复工作流、不执行工具。
    /// </summary>
    Task<ApprovalResumePreflightResult> PreflightResumeApprovalAsync(
        ApprovalResumePreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入预检一次审批恢复。
    /// </summary>
    Task<ApprovalResumePreflightResult> PreflightResumeApprovalAsync(
        AgentHostApprovalResumePreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取审批请求。
    /// </summary>
    Task<ApprovalRequest?> GetApprovalAsync(
        string approvalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询审批请求。
    /// </summary>
    Task<IReadOnlyList<ApprovalRequest>> QueryApprovalsAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取审批处理结果。
    /// </summary>
    Task<ApprovalResolution?> GetApprovalResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取审批 continuation 的权威 claim/applied 状态。
    /// </summary>
    Task<ApprovalContinuation?> GetApprovalContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 后台任务入口。
/// </summary>
public interface IAgentKernelJobs
{
    /// <summary>
    /// 预检一次后台运行任务提交，不创建任务、不写入任务存储。
    /// </summary>
    Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入预检一次后台运行任务提交。
    /// </summary>
    Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 预检一次后台审批恢复任务提交，不创建任务、不写入任务存储。
    /// </summary>
    Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入预检一次后台审批恢复任务提交。
    /// </summary>
    Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 提交一次可持久化的 Agent 运行任务。
    /// </summary>
    Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再提交一次可持久化的 Agent 运行任务；预检失败时不创建后台任务。
    /// </summary>
    Task<AgentRunJobSubmissionResult> TrySubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入提交一次可持久化的 Agent 运行任务。
    /// </summary>
    Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再提交一次可持久化的 Agent 运行任务。
    /// </summary>
    Task<AgentRunJobSubmissionResult> TrySubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 提交一次可持久化的审批恢复任务。
    /// </summary>
    Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再提交一次可持久化的审批恢复任务；预检失败时不创建后台任务。
    /// </summary>
    Task<AgentRunJobSubmissionResult> TrySubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入提交一次可持久化的审批恢复任务。
    /// </summary>
    Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用 Host 原生输入先预检再提交一次可持久化的审批恢复任务。
    /// </summary>
    Task<AgentRunJobSubmissionResult> TrySubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取后台任务描述。
    /// </summary>
    Task<AgentRunJobDescriptor?> GetJobAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 查询后台任务列表。
    /// </summary>
    Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取后台任务完成后的运行结果。
    /// </summary>
    Task<AgentRunResult?> GetJobResultAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 在取消或挂起后台任务前检查目标任务是否可以被控制。
    /// </summary>
    Task<AgentRunJobControlPreflightResult> PreflightJobControlAsync(
        AgentRunJobControlPreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 请求取消后台任务。
    /// </summary>
    Task<AgentRunJobDescriptor> RequestJobCancelAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再请求取消后台任务；预检失败时不写入控制信号或改变任务状态。
    /// </summary>
    Task<AgentRunJobControlRequestResult> TryRequestJobCancelAsync(
        string jobId,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 请求挂起后台任务。
    /// </summary>
    Task<AgentRunJobDescriptor> RequestJobSuspendAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再请求挂起后台任务；预检失败时不写入控制信号或改变任务状态。
    /// </summary>
    Task<AgentRunJobControlRequestResult> TryRequestJobSuspendAsync(
        string jobId,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 刷新后台任务心跳。
    /// </summary>
    Task<AgentRunJobDescriptor> HeartbeatJobAsync(
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按恢复策略处理可恢复的后台任务。
    /// </summary>
    Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverJobsAsync(
        AgentRunJobRecoveryPolicy policy,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 分发已排队的后台任务。
    /// </summary>
    Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedJobsAsync(
        AgentRunJobDispatchRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行一次后台任务调度循环。
    /// </summary>
    Task<AgentRunJobSchedulerTickResult> RunJobSchedulerOnceAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 持续运行后台任务调度循环，直到被取消。
    /// </summary>
    Task RunJobSchedulerAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kernel 运行控制入口。
/// </summary>
public interface IAgentKernelControl
{
    /// <summary>
    /// 在写入取消或挂起信号前检查目标任务线是否可以被控制。
    /// </summary>
    Task<RunControlPreflightResult> PreflightRunControlAsync(
        RunControlPreflightRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 发送外部运行控制信号。
    /// </summary>
    Task SignalRunControlAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 请求取消某条任务线。
    /// </summary>
    Task<AgentRunControlSignal> RequestRunCancelAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再请求取消某条任务线；预检失败时不写入控制信号。
    /// </summary>
    Task<RunControlRequestResult> TryRequestRunCancelAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 请求挂起某条任务线。
    /// </summary>
    Task<AgentRunControlSignal> RequestRunSuspendAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 先预检再请求挂起某条任务线；预检失败时不写入控制信号。
    /// </summary>
    Task<RunControlRequestResult> TryRequestRunSuspendAsync(
        string threadId,
        string? sessionId = null,
        string? agentId = null,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某条任务线最新运行控制信号。
    /// </summary>
    Task<AgentRunControlSignal?> GetLatestRunControlSignalAsync(
        string threadId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 清除某条任务线的运行控制信号。
    /// </summary>
    Task ClearRunControlSignalAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Host 面向 Kernel 的统一入口。
/// 它由更小的能力接口组合而成；Host 可以依赖这个总门面，也可以只依赖运行、查询、审批等局部门面。
/// </summary>
public interface IAgentKernelHost :
    IAgentKernelRuns,
    IAgentKernelQueries,
    IAgentKernelErrors,
    IAgentKernelMemory,
    IAgentKernelArtifacts,
    IAgentKernelApprovals,
    IAgentKernelJobs,
    IAgentKernelControl,
    IAgentKernelDiagnostics
{
}
