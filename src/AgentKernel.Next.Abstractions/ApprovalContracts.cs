namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 审批对象类型。
/// 表示这次审批到底是在批准什么。
/// </summary>
public enum ApprovalSubjectKind
{
    /// <summary>审批一个具体工具调用。</summary>
    ToolCall = 0,

    /// <summary>审批一个更抽象的工作流步骤。</summary>
    WorkflowStep = 1
}

/// <summary>
/// 审批决策类型。
/// </summary>
public enum ApprovalDecisionKind
{
    /// <summary>批准，允许继续执行。</summary>
    Approved = 0,

    /// <summary>拒绝，不执行原动作。</summary>
    Rejected = 1,

    /// <summary>取消，通常表示用户放弃该动作。</summary>
    Cancelled = 2
}

/// <summary>
/// 审批请求状态。
/// </summary>
public enum ApprovalState
{
    /// <summary>等待处理。</summary>
    Pending = 0,

    /// <summary>已批准。</summary>
    Approved = 1,

    /// <summary>已拒绝。</summary>
    Rejected = 2,

    /// <summary>已取消。</summary>
    Cancelled = 3
}

public static class ApprovalResolutionCodes
{
    public const string Approved = "approval.resolution.approved";
    public const string Rejected = "approval.resolution.rejected";
    public const string Cancelled = "approval.resolution.cancelled";

    public static string FromDecision(ApprovalDecisionKind decision)
    {
        return decision switch
        {
            ApprovalDecisionKind.Approved => Approved,
            ApprovalDecisionKind.Cancelled => Cancelled,
            _ => Rejected
        };
    }
}

/// <summary>
/// Metadata keys used by approval requests, decisions, and resolution events.
/// </summary>
public static class ApprovalMetadataKeys
{
    public const string ApprovalDecision = "approvalDecision";
    public const string ApprovalResolutionCode = "approvalResolutionCode";
    public const string ContinuationClaimId = "approvalContinuationClaimId";
    public const string ContinuationState = "approvalContinuationState";
    public const string ContinuationProtocol = "approvalContinuationProtocol";
}

public static class ApprovalContinuationProtocols
{
    public const string DecisionClaimV1 = "decision-claim-v1";
}

/// <summary>
/// 审批请求。
/// 当 Runtime 遇到高风险工具时，会创建这个对象并暂停工作流。
/// </summary>
/// <param name="ApprovalId">审批 id。</param>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">被暂停的线程。</param>
/// <param name="SubjectKind">审批对象类型。</param>
/// <param name="Title">审批标题，适合 UI 展示。</param>
/// <param name="Description">审批说明。</param>
/// <param name="CreatedAtUtc">创建时间。</param>
/// <param name="Checkpoint">暂停点快照，用于恢复执行。</param>
/// <param name="ToolDefinition">如果审批的是工具调用，这里保存工具定义。</param>
/// <param name="ToolCall">如果审批的是工具调用，这里保存具体调用参数。</param>
/// <param name="Metadata">扩展信息。</param>
/// <param name="ToolRiskSummary">供审批页面展示的工具风险说明。</param>
public sealed record ApprovalRequest(
    string ApprovalId,
    SessionDescriptor Session,
    ConversationThread Thread,
    ApprovalSubjectKind SubjectKind,
    string Title,
    string Description,
    DateTimeOffset CreatedAtUtc,
    WorkflowCheckpoint Checkpoint,
    ToolDefinition? ToolDefinition = null,
    ToolCall? ToolCall = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    ToolRiskSummary? ToolRiskSummary = null);

/// <summary>
/// Query shape for approval requests.
/// </summary>
public sealed record ApprovalQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    ApprovalState? State = null,
    ApprovalSubjectKind? SubjectKind = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// 审批结果。
/// 用户、策略引擎或未来的“军师 Agent”都可以产生审批结果。
/// </summary>
/// <param name="ApprovalId">对应的审批 id。</param>
/// <param name="Decision">审批决策。</param>
/// <param name="ResolvedAtUtc">处理时间。</param>
/// <param name="Comment">可选备注。</param>
/// <param name="UserMessage">可选用户消息，恢复执行前可以追加到上下文。</param>
/// <param name="Code">供调用方分类处理的稳定代码。</param>
/// <param name="Metadata">扩展元数据。</param>
public sealed record ApprovalResolution(
    string ApprovalId,
    ApprovalDecisionKind Decision,
    DateTimeOffset ResolvedAtUtc,
    string? Comment = null,
    MultimodalMessage? UserMessage = null,
    string? Code = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Result of committing an approval decision with first-writer-wins semantics.
/// </summary>
public enum ApprovalDecisionCommitOutcome
{
    Recorded = 0,
    Idempotent = 1,
    Conflict = 2,
    ApprovalNotFound = 3,
    ApprovalChanged = 4
}

/// <summary>
/// Durable state of the runtime continuation authorized by an approved decision.
/// </summary>
public enum ApprovalContinuationState
{
    /// <summary>The continuation is exclusively claimed, but completion is not proven.</summary>
    Claimed = 0,

    /// <summary>The claimed Kernel continuation returned and its completion was persisted.</summary>
    Applied = 1
}

/// <summary>
/// Result of trying to claim the continuation associated with an approval decision.
/// </summary>
public enum ApprovalContinuationClaimOutcome
{
    Claimed = 0,
    AlreadyClaimed = 1,
    AlreadyApplied = 2,
    ApprovalNotFound = 3,
    DecisionMissing = 4,
    DecisionNotApproved = 5,
    DecisionProtocolUnknown = 6,
    IdentityMismatch = 7
}

public enum ApprovalContinuationCompletionOutcome
{
    Applied = 0,
    Idempotent = 1,
    NotFound = 2,
    StaleClaim = 3
}

/// <summary>
/// Proposed identity for one approval continuation consumer.
/// </summary>
/// <remarks>
/// <paramref name="ClaimId"/> is a fencing identity for completing this claim. It is not a Tool
/// idempotency key and does not make external side effects exactly-once.
/// </remarks>
public sealed record ApprovalContinuationClaimRequest(
    string ApprovalId,
    string ClaimId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string CheckpointId,
    string? SourceRunId,
    string? ToolCallId,
    DateTimeOffset ClaimedAtUtc);

/// <summary>
/// Persisted continuation ownership for an approved request.
/// </summary>
public sealed record ApprovalContinuation(
    string ApprovalId,
    string ClaimId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string CheckpointId,
    string? SourceRunId,
    string? ToolCallId,
    DateTimeOffset ClaimedAtUtc,
    ApprovalContinuationState State,
    DateTimeOffset? AppliedAtUtc = null)
{
    public ApprovalContinuationClaimIdentity Identity => new(ApprovalId, ClaimId);
}

/// <summary>
/// Exact identity required to complete a continuation claim.
/// </summary>
public sealed record ApprovalContinuationClaimIdentity(
    string ApprovalId,
    string ClaimId);

/// <summary>
/// Result of a first-writer-wins approval decision mutation.
/// </summary>
public sealed record ApprovalDecisionCommitResult(
    ApprovalDecisionCommitOutcome Outcome,
    ApprovalResolution? AuthoritativeResolution = null);

/// <summary>
/// Result of conditionally creating the one continuation claim authorized by an Approved decision.
/// </summary>
public sealed record ApprovalContinuationClaimResult(
    ApprovalContinuationClaimOutcome Outcome,
    ApprovalContinuation? Continuation = null);

/// <summary>
/// 审批恢复预检问题的稳定代码。
/// </summary>
public static class ApprovalResumePreflightIssueCodes
{
    public const string ApprovalIdRequired = "approval.resume.approvalIdRequired";
    public const string ApprovalNotFound = "approval.resume.approvalNotFound";
    public const string AlreadyResolved = "approval.resume.alreadyResolved";
    public const string DecisionConflict = "approval.resume.decisionConflict";
    public const string ContinuationAlreadyClaimed = "approval.resume.continuationAlreadyClaimed";
    public const string ContinuationAlreadyApplied = "approval.resume.continuationAlreadyApplied";
    public const string SessionMismatch = "approval.resume.sessionMismatch";
    public const string ThreadMismatch = "approval.resume.threadMismatch";
    public const string AgentMismatch = "approval.resume.agentMismatch";
    public const string ThreadNotFound = "approval.resume.threadNotFound";
}

/// <summary>
/// 审批恢复预检请求；不写入审批结果、不恢复工作流、不执行工具。
/// </summary>
public sealed record ApprovalResumePreflightRequest(
    AgentProfile Agent,
    ApprovalResumeRequest Request,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 审批恢复预检中的单条问题。
/// </summary>
public sealed record ApprovalResumePreflightIssue(
    string Code,
    string Message,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 审批恢复预检结果，用于 Host 在真正恢复审批前展示可执行性和失败原因。
/// </summary>
public sealed record ApprovalResumePreflightResult(
    AgentProfile Agent,
    ApprovalResumeRequest Request,
    ApprovalRequest? Approval,
    ApprovalResolution? ExistingResolution,
    ConversationThread? Thread,
    IReadOnlyList<ApprovalResumePreflightIssue> Issues,
    IReadOnlyDictionary<string, string>? Metadata = null,
    ApprovalContinuation? ExistingContinuation = null)
{
    public bool CanResume => Issues.Count == 0;
}

/// <summary>
/// 安全审批恢复结果；预检未通过时不会写入审批结果或恢复工作流。
/// </summary>
public sealed record ApprovalResumeResult(
    ApprovalResumePreflightResult Preflight,
    AgentRunResult? Result = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool IsResumed => Preflight.CanResume && Result is not null;
}

/// <summary>
/// 审批存储接口。
/// 当前可以内存保存，未来需要持久化保存以支持审计和程序重启后恢复。
/// </summary>
public interface IApprovalStore
{
    /// <summary>
    /// Saves an approval request. Once an executable Tool payload has been persisted, built-in stores
    /// treat the complete request as immutable so a later writer cannot change what the human approves.
    /// Incomplete legacy placeholders may be rewritten only while unresolved for migration purposes.
    /// </summary>
    /// <param name="request">审批请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    Task SaveAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据 id 获取审批请求。
    /// </summary>
    /// <param name="approvalId">审批 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回审批请求，否则返回 null。</returns>
    Task<ApprovalRequest?> GetAsync(
        string approvalId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically records the first approval decision. Replaying the same decision is idempotent;
    /// a different later decision is returned as a conflict and never overwrites authority.
    /// </summary>
    /// <param name="expectedApproval">Exact request snapshot the caller reviewed.</param>
    /// <param name="resolution">Proposed approval decision.</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
        ApprovalRequest expectedApproval,
        ApprovalResolution resolution,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically grants at most one continuation claim, conditional on an authoritative Approved
    /// decision and an exact match with the stored Approval request identity.
    /// </summary>
    Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
        ApprovalContinuationClaimRequest claim,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取审批结果。
    /// </summary>
    /// <param name="approvalId">审批 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回审批结果，否则返回 null。</returns>
    Task<ApprovalResolution?> GetResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets durable continuation ownership independently from the human decision.
    /// </summary>
    Task<ApprovalContinuation?> GetContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a continuation as applied only when the exact current claim identity still matches.
    /// </summary>
    Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
        ApprovalContinuationClaimIdentity claim,
        DateTimeOffset appliedAtUtc,
        CancellationToken cancellationToken = default);
}
