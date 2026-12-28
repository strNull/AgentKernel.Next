using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// 内存版 Thread 和 Checkpoint 状态存储。
/// </summary>
/// <remarks>
/// 这个实现用于开发和测试，帮助我们先验证 Kernel 控制流。
/// 生产环境需要替换为可持久化实现，否则程序重启后无法恢复审批和任务。
/// </remarks>
public sealed class InMemoryThreadStateStore : IThreadStateStore
{
    private readonly ConcurrentDictionary<string, ConversationThread> _threads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WorkflowCheckpoint> _checkpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _latestCheckpointIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 获取或创建 Thread。
    /// </summary>
    /// <param name="session">所属会话。</param>
    /// <param name="threadId">可选线程 id。</param>
    /// <param name="metadata">创建线程时附加的元数据。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Thread。</returns>
    public Task<ConversationThread> GetOrCreateAsync(
        SessionDescriptor session,
        string? threadId = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        string resolvedThreadId = string.IsNullOrWhiteSpace(threadId)
            ? Guid.NewGuid().ToString("N")
            : threadId;

        ConversationThread thread = _threads.GetOrAdd(
            resolvedThreadId,
            _ => new ConversationThread(
                resolvedThreadId,
                session.SessionId,
                session.AgentId,
                ConversationThreadStatus.Active,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                Metadata: metadata));

        return Task.FromResult(thread);
    }

    /// <summary>
    /// 获取 Thread。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回 Thread，否则返回 null。</returns>
    public Task<ConversationThread?> GetAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        _threads.TryGetValue(threadId, out ConversationThread? thread);
        return Task.FromResult(thread);
    }

    public Task<IReadOnlyList<ConversationThread>> QueryAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<ConversationThread>>(Array.Empty<ConversationThread>());
        }

        IReadOnlyList<ConversationThread> threads = _threads.Values
            .Where(thread => MatchesQuery(thread, query))
            .OrderByDescending(thread => thread.UpdatedAtUtc)
            .ThenBy(thread => thread.ThreadId, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Min(query.Take, 1000))
            .ToArray();

        return Task.FromResult(threads);
    }

    /// <summary>
    /// 更新 Thread 状态。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="status">新状态。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的 Thread。</returns>
    public Task<ConversationThread> UpdateStatusAsync(
        string threadId,
        ConversationThreadStatus status,
        CancellationToken cancellationToken = default)
    {
        if (!_threads.TryGetValue(threadId, out ConversationThread? thread))
        {
            throw new InvalidOperationException($"Thread '{threadId}' was not found.");
        }

        // 值得学习：record 的 with 表达式会复制原对象，并只修改指定属性。
        // 这比直接修改对象更适合保存不可变状态快照。
        ConversationThread updated = thread with
        {
            Status = status,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        _threads[threadId] = updated;
        return Task.FromResult(updated);
    }

    /// <summary>
    /// 保存 Checkpoint，并记录该 Thread 最新 Checkpoint。
    /// </summary>
    /// <param name="checkpoint">要保存的快照。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public Task SaveCheckpointAsync(
        WorkflowCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        _checkpoints[checkpoint.CheckpointId] = checkpoint;
        _latestCheckpointIds[checkpoint.ThreadId] = checkpoint.CheckpointId;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取指定 Checkpoint。
    /// </summary>
    /// <param name="checkpointId">快照 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到则返回 Checkpoint，否则返回 null。</returns>
    public Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        _checkpoints.TryGetValue(checkpointId, out WorkflowCheckpoint? checkpoint);
        return Task.FromResult(checkpoint);
    }

    /// <summary>
    /// 获取某个 Thread 最新的 Checkpoint。
    /// </summary>
    /// <param name="threadId">线程 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>最新 Checkpoint；如果没有则返回 null。</returns>
    public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        if (_latestCheckpointIds.TryGetValue(threadId, out string? checkpointId) &&
            _checkpoints.TryGetValue(checkpointId, out WorkflowCheckpoint? checkpoint))
        {
            return Task.FromResult<WorkflowCheckpoint?>(checkpoint);
        }

        return Task.FromResult<WorkflowCheckpoint?>(null);
    }

    private static bool MatchesQuery(ConversationThread thread, ConversationThreadQuery query)
    {
        return Matches(thread.SessionId, query.SessionId) &&
               Matches(thread.AgentId, query.AgentId) &&
               (query.Status is null || thread.Status == query.Status.Value) &&
               (query.FromUtc is null || thread.UpdatedAtUtc >= query.FromUtc.Value) &&
               (query.ToUtc is null || thread.UpdatedAtUtc <= query.ToUtc.Value);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }
}
