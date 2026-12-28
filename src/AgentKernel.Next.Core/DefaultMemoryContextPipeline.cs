using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认记忆上下文流水线。
/// </summary>
/// <remarks>
/// 它负责在每次调用模型前，把“短期对话历史”和“可选的长期向量记忆”整理成模型上下文。
/// 当前已经支持短期窗口；如果注入了 Embedding 和 VectorStore，也会执行一次简单 RAG 检索。
/// </remarks>
public sealed class DefaultMemoryContextPipeline : IMemoryContextPipeline
{
    private readonly IConversationStore _conversationStore;
    private readonly IEmbeddingGenerator? _embeddingGenerator;
    private readonly IVectorMemoryStore? _vectorMemoryStore;
    private readonly IMemoryAccessPolicy _memoryAccessPolicy;
    private readonly IMemoryAccessRecorder _memoryAccessRecorder;
    private readonly AuthorityDerivedToolCallProtocolCompletionComposer? _protocolCompletionComposer;
    private readonly ILogger<DefaultMemoryContextPipeline> _logger;

    /// <summary>
    /// 创建默认记忆流水线。
    /// </summary>
    /// <param name="conversationStore">会话消息存储，用来读取最近对话。</param>
    /// <param name="embeddingGenerator">可选向量生成器；为空则不做 RAG。</param>
    /// <param name="vectorMemoryStore">可选向量记忆库；为空则不做 RAG。</param>
    /// <param name="memoryAccessPolicy">决定哪些记忆允许进入上下文。</param>
    /// <param name="memoryAccessRecorder">记录记忆访问事件。</param>
    /// <param name="logger">记录组件运行诊断的可选日志接口。</param>
    public DefaultMemoryContextPipeline(
        IConversationStore conversationStore,
        IEmbeddingGenerator? embeddingGenerator = null,
        IVectorMemoryStore? vectorMemoryStore = null,
        IMemoryAccessPolicy? memoryAccessPolicy = null,
        IMemoryAccessRecorder? memoryAccessRecorder = null,
        ILogger<DefaultMemoryContextPipeline>? logger = null)
        : this(
            conversationStore,
            embeddingGenerator,
            vectorMemoryStore,
            memoryAccessPolicy,
            memoryAccessRecorder,
            protocolCompletionComposer: null,
            logger)
    {
    }

    internal DefaultMemoryContextPipeline(
        IConversationStore conversationStore,
        IEmbeddingGenerator? embeddingGenerator,
        IVectorMemoryStore? vectorMemoryStore,
        IMemoryAccessPolicy? memoryAccessPolicy,
        IMemoryAccessRecorder? memoryAccessRecorder,
        AuthorityDerivedToolCallProtocolCompletionComposer? protocolCompletionComposer,
        ILogger<DefaultMemoryContextPipeline>? logger)
    {
        _conversationStore = conversationStore;
        _embeddingGenerator = embeddingGenerator;
        _vectorMemoryStore = vectorMemoryStore;
        _memoryAccessPolicy = memoryAccessPolicy ?? new DefaultMemoryAccessPolicy();
        _memoryAccessRecorder = memoryAccessRecorder ?? NullMemoryAccessRecorder.Instance;
        _protocolCompletionComposer = protocolCompletionComposer;
        _logger = logger ?? NullLogger<DefaultMemoryContextPipeline>.Instance;
    }

    /// <summary>
    /// 构建一次模型调用需要的上下文。
    /// </summary>
    /// <param name="request">上下文构建请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>上下文信封，包含短期窗口、检索记忆和最终模型消息。</returns>
    public async Task<MemoryContextEnvelope> BuildAsync(
        MemoryContextRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Building memory context. AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}, WindowSize={WindowSize}, RetrievalTopK={RetrievalTopK}",
            request.Agent.AgentId,
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.ConversationWindowSize,
            request.RetrievalTopK);

        // Store returns raw transcript facts. The Kernel selects a bounded, provider-safe
        // projection only after it can see complete Assistant -> Tool boundaries.
        IReadOnlyList<MultimodalMessage> rawHistory = await _conversationStore.GetMessagesAsync(
            request.Thread.ThreadId,
            int.MaxValue,
            cancellationToken);
        IReadOnlyList<MultimodalMessage> providerHistory = _protocolCompletionComposer is null
            ? rawHistory
            : (await _protocolCompletionComposer.ComposeAsync(
                request,
                rawHistory,
                cancellationToken)).Messages;
        ProtocolHistorySelection historySelection = ProviderMessageProtocol.SelectConversationHistory(
            providerHistory,
            request.ConversationWindowSize) with
        {
            RawMessageCount = rawHistory.Count
        };
        IReadOnlyList<MultimodalMessage> history = historySelection.Messages;

        _logger.LogDebug(
            "Short-term conversation history selected. ThreadId={ThreadId}, RawMessageCount={RawMessageCount}, ProtocolUnitCount={ProtocolUnitCount}, SelectedProtocolUnitCount={SelectedProtocolUnitCount}, SelectedMessageCount={SelectedMessageCount}, TargetMessageCount={TargetMessageCount}",
            request.Thread.ThreadId,
            historySelection.RawMessageCount,
            historySelection.ProtocolUnitCount,
            historySelection.SelectedProtocolUnitCount,
            history.Count,
            historySelection.TargetMessageCount);

        if (historySelection.ExceedsTargetMessageCount)
        {
            _logger.LogWarning(
                "Newest conversation protocol unit exceeds the soft message-count target and was preserved whole. ThreadId={ThreadId}, SelectedMessageCount={SelectedMessageCount}, TargetMessageCount={TargetMessageCount}",
                request.Thread.ThreadId,
                history.Count,
                historySelection.TargetMessageCount);
        }

        List<RetrievedMemoryItem> retrievedMemories = new();
        string primaryText = request.IncomingMessage.GetPrimaryText().Trim();

        // 第二步：如果同时配置了 Embedding 和 VectorStore，就执行一次向量检索。
        // 这里的 is not null 是 C# 模式匹配写法，比 != null 更适合和 nullable flow analysis 配合。
        if (_embeddingGenerator is not null &&
            _vectorMemoryStore is not null &&
            !string.IsNullOrWhiteSpace(primaryText))
        {
            // 优先使用本次请求指定的 Collection；没有则从 Agent.Metadata 里读取默认记忆集合。
            string? collection = request.Collection
                ?? request.Agent.Metadata?.GetValueOrDefault("memory_collection");

            if (!string.IsNullOrWhiteSpace(collection))
            {
                MemoryAccessPolicyRequest policyRequest = new(
                    MemoryAccessKind.Retrieve,
                    collection,
                    CapabilityPermission.Read,
                    request.Agent,
                    request.Session.SessionId,
                    request.Thread.ThreadId);
                MemoryAccessPolicyDecision policyDecision = _memoryAccessPolicy.Evaluate(policyRequest);
                if (!policyDecision.IsAllowed)
                {
                    await RecordAccessAsync(
                        policyRequest,
                        policyDecision,
                        resultCount: 0,
                        cancellationToken);
                    _logger.LogWarning(
                        "Vector retrieval denied. AgentId={AgentId}, Collection={Collection}, Reason={Reason}",
                        request.Agent.AgentId,
                        collection,
                        policyDecision.Reason);
                }
                else
                {
                _logger.LogDebug(
                    "Retrieving vector memories. AgentId={AgentId}, Collection={Collection}",
                    request.Agent.AgentId,
                    collection);

                IReadOnlyList<float> embedding = await _embeddingGenerator.GenerateAsync(
                    primaryText,
                    cancellationToken);

                IReadOnlyList<MemorySearchResult> searchResults = await _vectorMemoryStore.SearchAsync(
                    new VectorMemorySearchRequest(
                        collection,
                        embedding,
                        request.RetrievalTopK,
                        request.RetrievalMetadata),
                    cancellationToken);

                // 值得学习：Select 把底层搜索结果转换成运行时统一的 RetrievedMemoryItem。
                retrievedMemories.AddRange(searchResults.Select(result =>
                    new RetrievedMemoryItem(
                        result.Document.DocumentId,
                        result.Document.Text,
                        result.Score,
                        result.Document.Metadata)));

                _logger.LogInformation(
                    "Vector memories retrieved. AgentId={AgentId}, Collection={Collection}, ResultCount={ResultCount}",
                    request.Agent.AgentId,
                    collection,
                    retrievedMemories.Count);
                await RecordAccessAsync(
                    policyRequest,
                    policyDecision,
                    retrievedMemories.Count,
                    cancellationToken);
                }
            }
            else
            {
                _logger.LogDebug(
                    "Vector retrieval skipped because no collection was configured. AgentId={AgentId}",
                    request.Agent.AgentId);
            }
        }
        else
        {
            _logger.LogTrace(
                "Vector retrieval skipped. HasEmbeddingGenerator={HasEmbeddingGenerator}, HasVectorStore={HasVectorStore}, HasPrimaryText={HasPrimaryText}",
                _embeddingGenerator is not null,
                _vectorMemoryStore is not null,
                !string.IsNullOrWhiteSpace(primaryText));
        }

        List<MultimodalMessage> modelMessages = new();

        // 第三步：如果有检索结果，把它们作为 System 消息注入。
        // 这样模型知道这些是“系统给的参考资料”，而不是用户刚刚说的话。
        if (retrievedMemories.Count > 0)
        {
            string retrievalText = string.Join(
                Environment.NewLine,
                retrievedMemories.Select((item, index) =>
                    $"[{index + 1}] score={item.Score:F3} {item.Text}"));

            modelMessages.Add(MultimodalMessageFactory.Text(
                MessageRole.System,
                $"Retrieved knowledge for this turn:{Environment.NewLine}{retrievalText}",
                "memory"));
        }

        // 第四步：追加短期对话窗口，形成最终给模型的消息列表。
        modelMessages.AddRange(history);

        _logger.LogDebug(
            "Memory context completed. AgentId={AgentId}, ThreadId={ThreadId}, ModelMessageCount={ModelMessageCount}, RetrievedMemoryCount={RetrievedMemoryCount}",
            request.Agent.AgentId,
            request.Thread.ThreadId,
            modelMessages.Count,
            retrievedMemories.Count);

        return new MemoryContextEnvelope(history, retrievedMemories, modelMessages);
    }

    private Task RecordAccessAsync(
        MemoryAccessPolicyRequest request,
        MemoryAccessPolicyDecision decision,
        int resultCount,
        CancellationToken cancellationToken)
    {
        return _memoryAccessRecorder.RecordAsync(
            new MemoryAccessRecord(
                Guid.NewGuid().ToString("N"),
                request.AccessKind,
                request.Collection,
                decision.IsAllowed,
                DateTimeOffset.UtcNow,
                request.Agent?.AgentId,
                request.SessionId,
                request.ThreadId,
                DefaultMemoryAccessPolicy.ResolveCapabilityId(request),
                request.RequiredPermission,
                DocumentCount: 0,
                ResultCount: resultCount,
                Reason: decision.Reason,
                Metadata: CreateAccessMetadata(request, decision)),
            cancellationToken);
    }

    private static IReadOnlyDictionary<string, string>? CreateAccessMetadata(
        MemoryAccessPolicyRequest request,
        MemoryAccessPolicyDecision decision)
    {
        return PolicyMetadataBuilder.Merge(request.Metadata, decision.Metadata, decision.Code);
    }
}
