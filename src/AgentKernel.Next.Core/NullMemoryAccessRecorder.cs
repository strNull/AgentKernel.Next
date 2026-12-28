using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed class NullMemoryAccessRecorder : IMemoryAccessRecorder
{
    public static readonly NullMemoryAccessRecorder Instance = new();

    private NullMemoryAccessRecorder()
    {
    }

    public Task RecordAsync(
        MemoryAccessRecord record,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
