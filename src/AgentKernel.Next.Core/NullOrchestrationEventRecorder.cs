using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed class NullOrchestrationEventRecorder : IOrchestrationEventRecorder
{
    public static readonly NullOrchestrationEventRecorder Instance = new();

    private NullOrchestrationEventRecorder()
    {
    }

    public Task RecordAsync(
        OrchestrationEvent @event,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
