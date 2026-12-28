namespace AgentKernel.Next.Core;

/// <summary>
/// Carries an infrastructure-owned cooperative-stop token through the default
/// runtime without changing its public execution contracts.
/// </summary>
internal sealed class AgentRunInfrastructureCancellationScope : IDisposable
{
    private static readonly AsyncLocal<State?> CurrentState = new();

    private readonly State? _priorState;
    private bool _disposed;

    private AgentRunInfrastructureCancellationScope(CancellationToken cancellationToken)
    {
        _priorState = CurrentState.Value;
        CurrentState.Value = new State(cancellationToken);
    }

    public static AgentRunInfrastructureCancellationScope Enter(CancellationToken cancellationToken)
    {
        return new AgentRunInfrastructureCancellationScope(cancellationToken);
    }

    public static bool ShouldPropagate(OperationCanceledException exception)
    {
        State? state = CurrentState.Value;
        return state is not null && state.CancellationToken.IsCancellationRequested;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CurrentState.Value = _priorState;
        _disposed = true;
    }

    private sealed record State(CancellationToken CancellationToken);
}
