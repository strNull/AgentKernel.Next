using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed class NullModelInvocationRecorder : IModelInvocationRecorder
{
    public static readonly NullModelInvocationRecorder Instance = new();

    private NullModelInvocationRecorder()
    {
    }

    public Task RecordAsync(
        ModelInvocationRecord record,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
