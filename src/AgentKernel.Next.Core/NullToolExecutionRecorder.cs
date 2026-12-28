using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed class NullToolExecutionRecorder : IToolExecutionRecorder
{
    public static readonly NullToolExecutionRecorder Instance = new();

    private NullToolExecutionRecorder()
    {
    }

    public Task RecordAsync(
        ToolExecutionRecord record,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
