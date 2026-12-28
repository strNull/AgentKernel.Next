using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core.Tests;

public sealed class VectorMemoryStorePersistenceTests
{
    [Fact]
    public async Task FileSystemVectorMemoryStore_PersistsAndQueriesDocuments()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        string root = CreateTempDirectory();
        try
        {
            FileSystemVectorMemoryStore firstStore = new(
                root,
                loggerFactory.CreateLogger<FileSystemVectorMemoryStore>());
            await ExerciseStoreAsync(firstStore);

            FileSystemVectorMemoryStore secondStore = new(
                root,
                loggerFactory.CreateLogger<FileSystemVectorMemoryStore>());
            await AssertPersistedAsync(secondStore);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteVectorMemoryStore_PersistsAndQueriesDocuments()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        string root = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(root, "vector-memory.db");
            SqliteVectorMemoryStore firstStore = new(
                databasePath,
                loggerFactory.CreateLogger<SqliteVectorMemoryStore>());
            await ExerciseStoreAsync(firstStore);

            SqliteVectorMemoryStore secondStore = new(
                databasePath,
                loggerFactory.CreateLogger<SqliteVectorMemoryStore>());
            await AssertPersistedAsync(secondStore);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ExerciseStoreAsync(IVectorMemoryStore store)
    {
        await store.UpsertAsync(
            new MemoryDocument(
                "doc-printer#chunk-0000",
                "support",
                "Printer setup requires the driver.",
                new Dictionary<string, string>
                {
                    [MemoryDocumentMetadataKeys.SourceDisplayName] = "printer.md"
                }),
            new[] { 1f, 0f });
        await store.UpsertAsync(
            new MemoryDocument(
                "doc-photo#chunk-0000",
                "support",
                "Dog photos can be organized by capture date.",
                new Dictionary<string, string>
                {
                    [MemoryDocumentMetadataKeys.SourceDisplayName] = "photos.md"
                }),
            new[] { 0f, 1f });

        MemoryDocument? restored = await store.GetAsync("support", "doc-printer#chunk-0000");
        Assert.Equal("doc-printer#chunk-0000", restored?.DocumentId);

        MemoryDocument metadataMatch = Assert.Single(await store.QueryAsync(new MemoryDocumentQuery(
            Collection: "support",
            Metadata: new Dictionary<string, string>
            {
                [MemoryDocumentMetadataKeys.SourceDisplayName] = "photos.md"
            })));
        Assert.Equal("doc-photo#chunk-0000", metadataMatch.DocumentId);

        MemorySearchResult searchResult = Assert.Single(await store.SearchAsync(new VectorMemorySearchRequest("support", new[] { 1f, 0f }, 1)));
        Assert.Equal("doc-printer#chunk-0000", searchResult.Document.DocumentId);
    }

    private static async Task AssertPersistedAsync(IVectorMemoryStore store)
    {
        MemoryDocument prefixMatch = Assert.Single(await store.QueryAsync(new MemoryDocumentQuery(
            Collection: "support",
            DocumentIdPrefix: "doc-printer")));
        Assert.Equal("doc-printer#chunk-0000", prefixMatch.DocumentId);

        Assert.True(await store.DeleteAsync("support", "doc-photo#chunk-0000"));
        Assert.Null(await store.GetAsync("support", "doc-photo#chunk-0000"));
        Assert.Empty(await store.SearchAsync(new VectorMemorySearchRequest("support", new[] { 0f, 1f }, 1)));
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agent-kernel-vector-memory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
