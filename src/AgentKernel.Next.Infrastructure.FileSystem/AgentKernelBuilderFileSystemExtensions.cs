using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Infrastructure.FileSystem;

/// <summary>
/// Builder extensions for file-system runtime infrastructure.
/// </summary>
public static class AgentKernelBuilderFileSystemExtensions
{
    public static AgentKernelBuilder WithFileSystemRuntimeStore(
        this AgentKernelBuilder builder,
        string rootDirectory,
        ILogger<FileSystemAgentStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        FileSystemAgentStore store = new(rootDirectory, logger);
        return builder.WithRuntimeStore(store);
    }

    public static AgentKernelBuilder WithFileSystemVectorMemory(
        this AgentKernelBuilder builder,
        IEmbeddingGenerator embeddingGenerator,
        string rootDirectory,
        ILogger<FileSystemVectorMemoryStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        FileSystemVectorMemoryStore store = new(rootDirectory, logger);
        return builder.WithVectorMemory(embeddingGenerator, store);
    }
}
