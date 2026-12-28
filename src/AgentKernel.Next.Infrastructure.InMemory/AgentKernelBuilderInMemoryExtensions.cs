using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// Builder extensions for in-memory runtime infrastructure.
/// </summary>
public static class AgentKernelBuilderInMemoryExtensions
{
    public static AgentKernelBuilder WithInMemoryRuntimeStore(
        this AgentKernelBuilder builder,
        InMemoryAgentRuntimeStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithRuntimeStore(store ?? new InMemoryAgentRuntimeStore());
    }

    public static AgentKernelBuilder WithInMemoryVectorMemory(
        this AgentKernelBuilder builder,
        IEmbeddingGenerator? embeddingGenerator = null,
        InMemoryVectorMemoryStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithVectorMemory(
            embeddingGenerator ?? ZeroEmbeddingGenerator.Instance,
            store ?? new InMemoryVectorMemoryStore());
    }
}
