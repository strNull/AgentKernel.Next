using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Infrastructure.Sqlite;

/// <summary>
/// Builder extensions for SQLite runtime infrastructure.
/// </summary>
public static class AgentKernelBuilderSqliteExtensions
{
    public static AgentKernelBuilder WithSqliteRuntimeStore(
        this AgentKernelBuilder builder,
        string databasePath,
        ILogger<SqliteAgentStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        SqliteAgentStore store = new(databasePath, logger);
        return builder.WithRuntimeStore(store);
    }

    public static AgentKernelBuilder WithSqliteVectorMemory(
        this AgentKernelBuilder builder,
        IEmbeddingGenerator embeddingGenerator,
        string databasePath,
        ILogger<SqliteVectorMemoryStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        SqliteVectorMemoryStore store = new(databasePath, logger);
        return builder.WithVectorMemory(embeddingGenerator, store);
    }
}
