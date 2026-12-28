using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Bridges existing orchestration progress callbacks into the kernel streaming contract.
/// </summary>
public sealed class AgentStreamProgressBridge : IProgress<OrchestrationEvent>
{
    private readonly IAgentStreamSink _sink;
    private readonly object _gate = new();
    private readonly List<Task> _publishTasks = new();
    private readonly CancellationToken _cancellationToken;

    public AgentStreamProgressBridge(
        IAgentStreamSink sink,
        CancellationToken cancellationToken = default)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _cancellationToken = cancellationToken;
    }

    public void Report(OrchestrationEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Task task = _sink.PublishAsync(ToStreamEvent(value), _cancellationToken);
        lock (_gate)
        {
            _publishTasks.Add(task);
        }
    }

    public async Task FlushAsync()
    {
        Task[] tasks;
        lock (_gate)
        {
            tasks = _publishTasks.ToArray();
            _publishTasks.Clear();
        }

        if (tasks.Length > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    public Task PublishAsync(
        AgentStreamEvent @event,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        // Provider completion payloads can contain private continuation data. This
        // boundary is public UI/CLI output, not a transport for internal responses.
        if (@event.Kind == AgentStreamEventKind.ModelResponseCompleted || @event.CompletionResponse is not null)
            return Task.CompletedTask;
        return _sink.PublishAsync(@event, cancellationToken);
    }

    private static AgentStreamEvent ToStreamEvent(OrchestrationEvent @event)
    {
        string? threadId = @event.Metadata is not null &&
                           @event.Metadata.TryGetValue(OrchestrationEventMetadataKeys.ThreadId, out string? value)
            ? value
            : null;

        return new AgentStreamEvent(
            Guid.NewGuid().ToString("N"),
            AgentStreamEventKind.OrchestrationEvent,
            @event.CreatedAtUtc,
            @event.SessionId,
            threadId,
            Text: @event.Message,
            OrchestrationEvent: @event,
            Metadata: @event.Metadata);
    }
}
