namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 长期记忆文档。
/// </summary>
/// <param name="DocumentId">文档或切片 id。</param>
/// <param name="Collection">记忆集合名称。</param>
/// <param name="Text">用于检索和注入模型上下文的文本。</param>
/// <param name="Metadata">来源、标签、切片序号等扩展信息。</param>
public sealed record MemoryDocument(
    string DocumentId,
    string Collection,
    string Text,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 向量检索结果。
/// </summary>
/// <param name="Document">命中的记忆文档。</param>
/// <param name="Score">相似度分数，通常越高越相关。</param>
public sealed record MemorySearchResult(
    MemoryDocument Document,
    double Score);

/// <summary>
/// Vector memory semantic search request.
/// </summary>
/// <param name="Collection">Target memory collection/scope.</param>
/// <param name="Embedding">Query embedding vector.</param>
/// <param name="TopK">Maximum number of matching memory documents to return.</param>
/// <param name="Metadata">Optional exact-match metadata filter. Multiple entries are combined with AND.</param>
public sealed record VectorMemorySearchRequest(
    string Collection,
    IReadOnlyList<float> Embedding,
    int TopK = 4,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 待摄取到长期记忆的源文本。
/// </summary>
/// <param name="SourceId">由 Host 提供的稳定来源 id。</param>
/// <param name="Collection">目标记忆集合。</param>
/// <param name="Text">原始文本。</param>
/// <param name="DisplayName">可选显示名称，用于诊断或 UI。</param>
/// <param name="Metadata">Host 定义的来源元数据。</param>
public sealed record MemorySourceDocument(
    string SourceId,
    string Collection,
    string Text,
    string? DisplayName = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Metadata keys used by memory documents created by the kernel memory pipeline.
/// </summary>
public static class MemoryDocumentMetadataKeys
{
    public const string DocumentId = "documentId";
    public const string SourceId = "source_id";
    public const string ChunkIndex = "chunk_index";
    public const string ChunkCount = "chunk_count";
    public const string SourceDisplayName = "source_display_name";
    public const string RetrievedCount = "retrievedCount";
}

/// <summary>
/// 文本切片选项。
/// </summary>
public sealed record MemoryChunkingOptions(
    int MaxChunkLength = 1200,
    int OverlapLength = 160,
    bool PreserveParagraphs = true);

/// <summary>
/// 记忆摄取请求。
/// </summary>
public sealed record MemoryIngestionRequest(
    IReadOnlyList<MemorySourceDocument> Sources,
    MemoryChunkingOptions? ChunkingOptions = null,
    AgentProfile? Agent = null,
    string? SessionId = null,
    string? ThreadId = null);

/// <summary>
/// 记忆摄取结果。
/// </summary>
public sealed record MemoryIngestionResult(
    int SourceCount,
    int ChunkCount,
    IReadOnlyList<MemoryDocument> Documents,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 已检索并准备注入模型上下文的记忆项。
/// </summary>
/// <param name="DocumentId">来源文档或切片 id。</param>
/// <param name="Text">注入给模型看的文本。</param>
/// <param name="Score">检索相似度。</param>
/// <param name="Metadata">扩展信息。</param>
public sealed record RetrievedMemoryItem(
    string DocumentId,
    string Text,
    double Score,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 构建模型上下文的请求。
/// </summary>
/// <param name="Session">当前会话。</param>
/// <param name="Thread">当前任务线程。</param>
/// <param name="Agent">当前 Agent。</param>
/// <param name="IncomingMessage">当前轮的用户消息。</param>
/// <param name="ConversationWindowSize">短期对话窗口大小。</param>
/// <param name="RetrievalTopK">最多检索多少条长期记忆。</param>
/// <param name="Collection">可选记忆集合；为空时可由 Agent 元数据提供。</param>
/// <param name="Checkpoint">最近的工作流检查点。</param>
/// <param name="RetrievalMetadata">Optional exact-match metadata filter for vector retrieval.</param>
public sealed record MemoryContextRequest(
    SessionDescriptor Session,
    ConversationThread Thread,
    AgentProfile Agent,
    MultimodalMessage IncomingMessage,
    int ConversationWindowSize,
    int RetrievalTopK = 4,
    string? Collection = null,
    WorkflowCheckpoint? Checkpoint = null,
    IReadOnlyDictionary<string, string>? RetrievalMetadata = null);

/// <summary>
/// Memory Pipeline 的输出结果。
/// </summary>
/// <param name="ConversationWindow">短期对话窗口。</param>
/// <param name="RetrievedMemories">检索到的长期记忆。</param>
/// <param name="ModelMessages">最终发送给模型的消息列表。</param>
public sealed record MemoryContextEnvelope(
    IReadOnlyList<MultimodalMessage> ConversationWindow,
    IReadOnlyList<RetrievedMemoryItem> RetrievedMemories,
    IReadOnlyList<MultimodalMessage> ModelMessages);

/// <summary>
/// 长期记忆访问动作类型。
/// </summary>
public enum MemoryAccessKind
{
    Retrieve = 0,
    Ingest = 1,
    Delete = 2
}

/// <summary>
/// 长期记忆访问策略请求。
/// </summary>
public sealed record MemoryAccessPolicyRequest(
    MemoryAccessKind AccessKind,
    string Collection,
    CapabilityPermission RequiredPermission,
    AgentProfile? Agent = null,
    string? SessionId = null,
    string? ThreadId = null,
    string? CapabilityId = null,
    IReadOnlyList<CapabilityScope>? RequiredScopes = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public static class MemoryAccessPolicyDecisionCodes
{
    public const string Allowed = "memory.policy.allowed";
    public const string CollectionMissing = "memory.policy.collectionMissing";
    public const string CapabilityGrantMissing = "memory.policy.capabilityGrantMissing";
    public const string CapabilityScopeDenied = "memory.policy.capabilityScopeDenied";
}

/// <summary>
/// 长期记忆访问策略决策。
/// </summary>
public sealed record MemoryAccessPolicyDecision(
    bool IsAllowed,
    string? Reason = null,
    string? Code = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static MemoryAccessPolicyDecision Allow(
        string? reason = null,
        string? code = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new MemoryAccessPolicyDecision(true, reason, code ?? MemoryAccessPolicyDecisionCodes.Allowed, metadata);
    }

    public static MemoryAccessPolicyDecision Deny(
        string reason,
        string? code = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new MemoryAccessPolicyDecision(false, reason, code, metadata);
    }
}

/// <summary>
/// 长期记忆访问审计记录。
/// </summary>
public sealed record MemoryAccessRecord(
    string RecordId,
    MemoryAccessKind AccessKind,
    string Collection,
    bool IsAllowed,
    DateTimeOffset CreatedAtUtc,
    string? AgentId = null,
    string? SessionId = null,
    string? ThreadId = null,
    string? CapabilityId = null,
    CapabilityPermission RequiredPermission = CapabilityPermission.Read,
    int DocumentCount = 0,
    int ResultCount = 0,
    string? Reason = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 长期记忆访问审计查询。
/// </summary>
public sealed record MemoryAccessAuditQuery(
    string? Collection = null,
    string? AgentId = null,
    string? SessionId = null,
    string? ThreadId = null,
    MemoryAccessKind? AccessKind = null,
    bool? IsAllowed = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// 长期记忆文档查询条件，用于 Host 管理、同步和清理记忆文档。
/// </summary>
public sealed record MemoryDocumentQuery(
    string? Collection = null,
    string? DocumentIdPrefix = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    int Skip = 0,
    int Take = 100);

/// <summary>
/// 长期记忆文档删除请求，用于让删除动作经过权限策略和审计记录。
/// </summary>
public sealed record MemoryDocumentDeleteRequest(
    string Collection,
    string DocumentId,
    AgentProfile? Agent = null,
    string? SessionId = null,
    string? ThreadId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 会话消息存储接口。
/// </summary>
public interface IConversationStore
{
    /// <summary>
    /// 获取或创建会话。
    /// </summary>
    Task<SessionDescriptor> GetOrCreateSessionAsync(
        string sessionId,
        AgentProfile agent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定会话；不存在时返回 null。
    /// </summary>
    Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Query sessions by common host-facing filters.
    /// </summary>
    Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 向指定 Thread 追加消息。
    /// </summary>
    Task AppendMessageAsync(
        string threadId,
        MultimodalMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取某个 Thread 最近的消息。
    /// </summary>
    Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
        string threadId,
        int take,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 文本向量生成器。
/// </summary>
public interface IEmbeddingGenerator
{
    /// <summary>
    /// 为文本生成向量。
    /// </summary>
    Task<IReadOnlyList<float>> GenerateAsync(
        string text,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 向量记忆存储接口。
/// </summary>
public interface IVectorMemoryStore
{
    /// <summary>
    /// 写入或更新一条记忆文档及其向量。
    /// </summary>
    Task UpsertAsync(
        MemoryDocument document,
        IReadOnlyList<float> embedding,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按集合和文档 id 读取一条长期记忆文档。
    /// </summary>
    Task<MemoryDocument?> GetAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按通用过滤条件查询长期记忆文档。
    /// </summary>
    Task<IReadOnlyList<MemoryDocument>> QueryAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据查询向量搜索相似记忆。
    /// </summary>
    Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        VectorMemorySearchRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按集合和文档 id 删除一条长期记忆文档。
    /// </summary>
    Task<bool> DeleteAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 判断 Agent 是否可以访问某个长期记忆集合。
/// </summary>
public interface IMemoryAccessPolicy
{
    MemoryAccessPolicyDecision Evaluate(MemoryAccessPolicyRequest request);
}

/// <summary>
/// 记录长期记忆访问审计事件。
/// </summary>
public interface IMemoryAccessRecorder
{
    Task RecordAsync(
        MemoryAccessRecord record,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 存储和查询长期记忆访问审计事件。
/// </summary>
public interface IMemoryAccessAuditStore : IMemoryAccessRecorder
{
    Task<MemoryAccessRecord?> GetAsync(
        string recordId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MemoryAccessRecord>> QueryAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 把源文档切分成稳定、可检索的记忆文档。
/// </summary>
public interface IMemoryDocumentChunker
{
    IReadOnlyList<MemoryDocument> Chunk(
        MemorySourceDocument source,
        MemoryChunkingOptions? options = null);
}

/// <summary>
/// 把源文档摄取到长期向量记忆。
/// </summary>
public interface IMemoryIngestionPipeline
{
    Task<MemoryIngestionResult> IngestAsync(
        MemoryIngestionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 记忆上下文流水线。
/// </summary>
public interface IMemoryContextPipeline
{
    /// <summary>
    /// 构建模型上下文。
    /// </summary>
    Task<MemoryContextEnvelope> BuildAsync(
        MemoryContextRequest request,
        CancellationToken cancellationToken = default);
}
