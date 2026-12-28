using System.Runtime.CompilerServices;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Fences each provider attempt, including retry attempts and lazy stream enumeration.</summary>
internal sealed class ExecutionGatedModelClient(IModelClient inner,
    Func<AgentProfile, CancellationToken, Task>? verifyBudget = null) : IStreamingModelClient, IModelClientCapabilityProvider
{
    private readonly AgentExecutionWorkContext _context = AgentExecutionWorkContext.Current
        ?? throw new InvalidOperationException("A managed model client requires execution ownership.");
    public ModelClientCapabilities Capabilities => (inner as IModelClientCapabilityProvider)?.Capabilities
        ?? new ModelClientCapabilities(inner.GetType().Name, inner.GetType().Name);

    public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
    {
        if (verifyBudget is not null) await verifyBudget(request.Agent, cancellationToken);
        return await _context.DispatchCoreAsync(ExecutionWorkKind.Model,
            () => inner.CompleteAsync(request, cancellationToken), cancellationToken);
    }

    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (verifyBudget is not null) await verifyBudget(request.Agent, cancellationToken);
        IStreamingModelClient streaming = (IStreamingModelClient)inner;
        AgentExecutionWorkContext context = _context;

        IAsyncEnumerator<AgentStreamEvent>? enumerator = null;
        Task<bool>? firstMove = null;
        string workId = await context.BeginDispatchAsync(ExecutionWorkKind.Model, () =>
        {
            enumerator = streaming.CompleteStreamingAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken);
            firstMove = enumerator.MoveNextAsync().AsTask();
        }, cancellationToken);
        bool settled = false;
        try
        {
            bool hasNext = await firstMove!;
            while (hasNext)
            {
                yield return enumerator!.Current;
                hasNext = await enumerator.MoveNextAsync();
            }
            settled = true;
        }
        finally
        {
            try
            {
                if (enumerator is not null) await enumerator.DisposeAsync();
            }
            catch
            {
                settled = false;
                throw;
            }
            finally
            {
                await context.EndDispatchAsync(workId, settled);
            }
        }
    }
}
