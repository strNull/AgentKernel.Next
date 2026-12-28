using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default diagnostics reader that aggregates lightweight workflow list state.
/// </summary>
public sealed class DefaultAgentRunSummaryReader : IAgentRunSummaryReader
{
    private readonly IThreadStateStore _threadStateStore;
    private readonly IAgentRunControlStore? _runControlStore;

    public DefaultAgentRunSummaryReader(
        IThreadStateStore threadStateStore,
        IAgentRunControlStore? runControlStore = null)
    {
        _threadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        _runControlStore = runControlStore;
    }

    public async Task<IReadOnlyList<AgentRunSummary>> QueryAsync(
        AgentRunSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<AgentRunSummary>();
        }

        IReadOnlyList<ConversationThread> threads = await _threadStateStore.QueryAsync(
            new ConversationThreadQuery(
                query.SessionId,
                query.AgentId,
                query.Status,
                query.FromUtc,
                query.ToUtc,
                query.Take),
            cancellationToken);

        List<AgentRunSummary> summaries = new(threads.Count);
        foreach (ConversationThread thread in threads)
        {
            WorkflowCheckpoint? checkpoint = query.IncludeLatestCheckpoint
                ? await _threadStateStore.GetLatestCheckpointAsync(thread.ThreadId, cancellationToken)
                : null;
            AgentRunControlSignal? signal = query.IncludeControlSignal && _runControlStore is not null
                ? await _runControlStore.GetLatestAsync(thread.ThreadId, cancellationToken)
                : null;

            summaries.Add(new AgentRunSummary(thread, checkpoint, signal));
        }

        return summaries;
    }
}
