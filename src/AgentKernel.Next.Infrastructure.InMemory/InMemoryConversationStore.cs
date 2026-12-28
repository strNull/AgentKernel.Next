using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// 内存版会话消息存储。
/// </summary>
/// <remarks>
/// 这个实现只适合测试、Demo 和早期开发。
/// 进程退出后所有数据都会丢失；生产环境应该替换为数据库或持久化存储。
/// </remarks>
public sealed class InMemoryConversationStore : IConversationStore
{
    // 值得学习：ConcurrentDictionary 是线程安全字典，适合多线程读写场景。
    // 但它只能保护字典本身，字典里的 List 仍然需要单独 lock。
    private readonly ConcurrentDictionary<string, SessionDescriptor> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<MultimodalMessage>> _threadMessages = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 获取或创建会话。
    /// </summary>
    /// <param name="sessionId">会话 id。</param>
    /// <param name="agent">当前 Agent。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>会话描述。</returns>
    public Task<SessionDescriptor> GetOrCreateSessionAsync(
        string sessionId,
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        // GetOrAdd 是原子操作：如果 key 不存在就创建，存在就返回已有值。
        SessionDescriptor session = _sessions.GetOrAdd(
            sessionId,
            _ => new SessionDescriptor(sessionId, agent.AgentId, DateTimeOffset.UtcNow));

        return Task.FromResult(session);
    }

    public Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        _sessions.TryGetValue(sessionId, out SessionDescriptor? session);
        return Task.FromResult(session);
    }

    public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<SessionDescriptor>>(Array.Empty<SessionDescriptor>());
        }

        IReadOnlyList<SessionDescriptor> sessions = _sessions.Values
            .Where(session => MatchesQuery(session, query))
            .OrderByDescending(session => session.CreatedAtUtc)
            .ThenBy(session => session.SessionId, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Min(query.Take, 1000))
            .ToArray();

        return Task.FromResult(sessions);
    }

    /// <summary>
    /// 向指定 Thread 追加消息。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="message">要追加的消息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public Task AppendMessageAsync(
        string threadId,
        MultimodalMessage message,
        CancellationToken cancellationToken = default)
    {
        List<MultimodalMessage> messages = _threadMessages.GetOrAdd(threadId, _ => new List<MultimodalMessage>());

        // List<T> 不是线程安全的，因此即使外层字典是 ConcurrentDictionary，
        // 对单个消息列表追加元素时仍然要 lock。
        lock (messages)
        {
            messages.Add(message);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取某个 Thread 最近的消息。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="take">最多取多少条。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>最近消息列表。</returns>
    public Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
        string threadId,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (!_threadMessages.TryGetValue(threadId, out List<MultimodalMessage>? messages))
        {
            return Task.FromResult<IReadOnlyList<MultimodalMessage>>(Array.Empty<MultimodalMessage>());
        }

        lock (messages)
        {
            // 值得学习：TakeLast 会从序列末尾取指定数量，适合实现“最近 N 条消息”。
            return Task.FromResult<IReadOnlyList<MultimodalMessage>>(
                messages
                    .TakeLast(Math.Max(take, 1))
                    .ToArray());
        }
    }

    private static bool MatchesQuery(SessionDescriptor session, SessionQuery query)
    {
        return Matches(session.AgentId, query.AgentId) &&
               (query.FromUtc is null || session.CreatedAtUtc >= query.FromUtc.Value) &&
               (query.ToUtc is null || session.CreatedAtUtc <= query.ToUtc.Value);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }
}
