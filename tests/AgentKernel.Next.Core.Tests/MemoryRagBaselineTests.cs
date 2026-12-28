using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class MemoryRagBaselineTests
{
    private const string CollectionAlpha = "scope-alpha";
    private const string CollectionBeta = "scope-beta";

    [Fact]
    public async Task IngestSearchAndContextPipeline_FormMinimalRagLoop()
    {
        CountingSemanticEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryConversationStore conversationStore = new();
        DefaultMemoryIngestionPipeline ingestionPipeline = new(
            embeddingGenerator,
            vectorStore);
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-rag-baseline",
            "RAG Baseline",
            "Test agent.",
            new[] { new AgentCapabilityGrant($"memory:{CollectionAlpha}", CapabilityPermission.Modify) });
        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-rag-baseline", agent);
        ConversationThread thread = new(
            "thread-rag-baseline",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        MemoryIngestionResult ingestion = await ingestionPipeline.IngestAsync(new MemoryIngestionRequest(
            new[]
            {
                new MemorySourceDocument(
                    "source-alpha",
                    CollectionAlpha,
                    "alpha signal belongs in the first scoped memory.",
                    Metadata: ScopeMetadata("tenant-a", "type-note")),
                new MemorySourceDocument(
                    "source-beta",
                    CollectionAlpha,
                    "beta signal belongs in the second scoped memory.",
                    Metadata: ScopeMetadata("tenant-a", "type-note"))
            },
            Agent: agent,
            SessionId: session.SessionId,
            ThreadId: thread.ThreadId));

        IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("alpha query");
        IReadOnlyList<MemorySearchResult> searchResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(CollectionAlpha, queryEmbedding, TopK: 1));
        DefaultMemoryContextPipeline contextPipeline = new(
            conversationStore,
            embeddingGenerator,
            vectorStore);
        MemoryContextEnvelope envelope = await contextPipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            MultimodalMessageFactory.Text(MessageRole.User, "alpha query"),
            ConversationWindowSize: 8,
            RetrievalTopK: 1,
            Collection: CollectionAlpha));

        Assert.Equal(2, ingestion.ChunkCount);
        Assert.True(embeddingGenerator.CallCount >= 3);
        MemorySearchResult result = Assert.Single(searchResults);
        Assert.Equal("source-alpha#chunk-0000", result.Document.DocumentId);
        RetrievedMemoryItem retrieved = Assert.Single(envelope.RetrievedMemories);
        Assert.Equal("source-alpha#chunk-0000", retrieved.DocumentId);
        Assert.Contains(envelope.ModelMessages, message =>
            message.Role == MessageRole.System &&
            message.Name == "memory" &&
            message.GetPrimaryText().Contains("alpha signal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task VectorSearch_UsesCollectionAsScopeBoundary()
    {
        CountingSemanticEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        await vectorStore.UpsertAsync(
            new MemoryDocument(
                "alpha-shared",
                CollectionAlpha,
                "alpha scoped document",
                ScopeMetadata("tenant-a", "type-note")),
            await embeddingGenerator.GenerateAsync("alpha"));
        await vectorStore.UpsertAsync(
            new MemoryDocument(
                "alpha-other-scope",
                CollectionBeta,
                "alpha document in another scope",
                ScopeMetadata("tenant-b", "type-note")),
            await embeddingGenerator.GenerateAsync("alpha"));

        IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("alpha");
        IReadOnlyList<MemorySearchResult> alphaResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(CollectionAlpha, queryEmbedding, TopK: 10));
        IReadOnlyList<MemorySearchResult> betaResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(CollectionBeta, queryEmbedding, TopK: 10));

        Assert.Equal("alpha-shared", Assert.Single(alphaResults).Document.DocumentId);
        Assert.Equal("alpha-other-scope", Assert.Single(betaResults).Document.DocumentId);
    }

    [Fact]
    public async Task VectorSearch_RespectsTopK()
    {
        CountingSemanticEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        await vectorStore.UpsertAsync(
            new MemoryDocument("alpha-001", CollectionAlpha, "alpha first"),
            await embeddingGenerator.GenerateAsync("alpha first"));
        await vectorStore.UpsertAsync(
            new MemoryDocument("alpha-002", CollectionAlpha, "alpha second"),
            await embeddingGenerator.GenerateAsync("alpha second"));

        IReadOnlyList<MemorySearchResult> results = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(
                CollectionAlpha,
                await embeddingGenerator.GenerateAsync("alpha"),
                TopK: 1));

        MemorySearchResult result = Assert.Single(results);
        Assert.StartsWith("alpha-", result.Document.DocumentId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyOrNoMatchSearch_ReturnsEmptyAndContextSkipsMemoryMessage()
    {
        CountingSemanticEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryConversationStore conversationStore = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-empty-rag", "Empty RAG", "Test agent.");
        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-empty-rag", agent);
        ConversationThread thread = new(
            "thread-empty-rag",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await vectorStore.UpsertAsync(
            new MemoryDocument("beta-only", CollectionAlpha, "beta only"),
            await embeddingGenerator.GenerateAsync("beta"));

        IReadOnlyList<MemorySearchResult> emptyCollectionResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(
                "missing-scope",
                await embeddingGenerator.GenerateAsync("alpha"),
                TopK: 4));
        IReadOnlyList<MemorySearchResult> noMatchResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest(
                CollectionAlpha,
                await embeddingGenerator.GenerateAsync("gamma"),
                TopK: 4));
        DefaultMemoryContextPipeline contextPipeline = new(
            conversationStore,
            embeddingGenerator,
            vectorStore);
        MemoryContextEnvelope envelope = await contextPipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            MultimodalMessageFactory.Text(MessageRole.User, "gamma"),
            ConversationWindowSize: 4,
            Collection: CollectionAlpha));

        Assert.Empty(emptyCollectionResults);
        Assert.Empty(noMatchResults);
        Assert.Empty(envelope.RetrievedMemories);
        Assert.DoesNotContain(envelope.ModelMessages, message => message.Name == "memory");
    }

    [Theory]
    [MemberData(nameof(CreateVectorStores))]
    public async Task QueryAsync_MetadataFilterRestrictsDocuments(
        string name,
        IVectorMemoryStore vectorStore,
        Func<Task> cleanup)
    {
        try
        {
            CountingSemanticEmbeddingGenerator embeddingGenerator = new();
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-a",
                    CollectionAlpha,
                    "alpha tenant a",
                    ScopeMetadata("tenant-a", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-b",
                    CollectionAlpha,
                    "alpha tenant b",
                    ScopeMetadata("tenant-b", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));

            IReadOnlyList<MemoryDocument> tenantA = await vectorStore.QueryAsync(new MemoryDocumentQuery(
                Collection: CollectionAlpha,
                Metadata: ScopeMetadata("tenant-a", "type-note")));
            IReadOnlyList<MemoryDocument> missing = await vectorStore.QueryAsync(new MemoryDocumentQuery(
                Collection: CollectionAlpha,
                Metadata: ScopeMetadata("tenant-c", "type-note")));

            MemoryDocument document = Assert.Single(tenantA);
            Assert.Equal($"{name}-alpha-a", document.DocumentId);
            Assert.Equal("tenant-a", document.Metadata?["scope"]);
            Assert.Empty(missing);
        }
        finally
        {
            await cleanup();
        }
    }

    [Theory]
    [MemberData(nameof(CreateVectorStores))]
    public async Task VectorSearch_MetadataFilterRestrictsSharedCollection(
        string name,
        IVectorMemoryStore vectorStore,
        Func<Task> cleanup)
    {
        try
        {
            CountingSemanticEmbeddingGenerator embeddingGenerator = new();
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-a",
                    CollectionAlpha,
                    "alpha scoped a",
                    ScopeMetadata("scope-a", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-b",
                    CollectionAlpha,
                    "alpha scoped b",
                    ScopeMetadata("scope-b", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-beta-a",
                    CollectionAlpha,
                    "beta scoped a",
                    ScopeMetadata("scope-a", "type-note")),
                await embeddingGenerator.GenerateAsync("beta"));

            IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("alpha");
            IReadOnlyList<MemorySearchResult> filtered = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    queryEmbedding,
                    TopK: 10,
                    Metadata: new Dictionary<string, string> { ["scope"] = "scope-a" }));
            IReadOnlyList<MemorySearchResult> unfiltered = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    queryEmbedding,
                    TopK: 10));

            MemorySearchResult result = Assert.Single(filtered);
            Assert.Equal($"{name}-alpha-a", result.Document.DocumentId);
            Assert.Equal(new[] { $"{name}-alpha-a", $"{name}-alpha-b" }, unfiltered.Select(item => item.Document.DocumentId));
        }
        finally
        {
            await cleanup();
        }
    }

    [Theory]
    [MemberData(nameof(CreateVectorStores))]
    public async Task VectorSearch_MetadataFilterUsesAndSemantics(
        string name,
        IVectorMemoryStore vectorStore,
        Func<Task> cleanup)
    {
        try
        {
            CountingSemanticEmbeddingGenerator embeddingGenerator = new();
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-note",
                    CollectionAlpha,
                    "alpha note",
                    ScopeMetadata("scope-a", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-summary",
                    CollectionAlpha,
                    "alpha summary",
                    ScopeMetadata("scope-a", "type-summary")),
                await embeddingGenerator.GenerateAsync("alpha"));
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha-missing-type",
                    CollectionAlpha,
                    "alpha missing type",
                    new Dictionary<string, string> { ["scope"] = "scope-a" }),
                await embeddingGenerator.GenerateAsync("alpha"));

            IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("alpha");
            IReadOnlyList<MemorySearchResult> matching = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    queryEmbedding,
                    TopK: 10,
                    Metadata: ScopeMetadata("SCOPE-A", "TYPE-NOTE")));
            IReadOnlyList<MemorySearchResult> nonMatching = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    queryEmbedding,
                    TopK: 10,
                    Metadata: ScopeMetadata("scope-a", "type-missing")));

            MemorySearchResult result = Assert.Single(matching);
            Assert.Equal($"{name}-alpha-note", result.Document.DocumentId);
            Assert.Empty(nonMatching);
        }
        finally
        {
            await cleanup();
        }
    }

    [Theory]
    [MemberData(nameof(CreateVectorStores))]
    public async Task VectorSearch_TopKLessThanOrEqualZeroReturnsEmpty(
        string name,
        IVectorMemoryStore vectorStore,
        Func<Task> cleanup)
    {
        try
        {
            CountingSemanticEmbeddingGenerator embeddingGenerator = new();
            await vectorStore.UpsertAsync(
                new MemoryDocument(
                    $"{name}-alpha",
                    CollectionAlpha,
                    "alpha",
                    ScopeMetadata("scope-a", "type-note")),
                await embeddingGenerator.GenerateAsync("alpha"));

            IReadOnlyList<MemorySearchResult> zero = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    await embeddingGenerator.GenerateAsync("alpha"),
                    TopK: 0));
            IReadOnlyList<MemorySearchResult> negative = await vectorStore.SearchAsync(
                new VectorMemorySearchRequest(
                    CollectionAlpha,
                    await embeddingGenerator.GenerateAsync("alpha"),
                    TopK: -1));

            Assert.Empty(zero);
            Assert.Empty(negative);
        }
        finally
        {
            await cleanup();
        }
    }

    [Fact]
    public async Task MemoryContextPipeline_FiltersRetrievedMemoriesByRetrievalMetadata()
    {
        CountingSemanticEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryConversationStore conversationStore = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-rag-filter", "RAG Filter", "Test agent.");
        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-rag-filter", agent);
        ConversationThread thread = new(
            "thread-rag-filter",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await vectorStore.UpsertAsync(
            new MemoryDocument(
                "alpha-scope-a",
                CollectionAlpha,
                "alpha should not be injected",
                ScopeMetadata("scope-a", "type-note")),
            await embeddingGenerator.GenerateAsync("alpha"));
        await vectorStore.UpsertAsync(
            new MemoryDocument(
                "alpha-scope-b",
                CollectionAlpha,
                "alpha should be injected",
                ScopeMetadata("scope-b", "type-note")),
            await embeddingGenerator.GenerateAsync("alpha"));
        DefaultMemoryContextPipeline contextPipeline = new(
            conversationStore,
            embeddingGenerator,
            vectorStore);

        MemoryContextEnvelope envelope = await contextPipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            MultimodalMessageFactory.Text(MessageRole.User, "alpha"),
            ConversationWindowSize: 4,
            RetrievalTopK: 10,
            Collection: CollectionAlpha,
            RetrievalMetadata: new Dictionary<string, string> { ["scope"] = "scope-b" }));

        RetrievedMemoryItem retrieved = Assert.Single(envelope.RetrievedMemories);
        Assert.Equal("alpha-scope-b", retrieved.DocumentId);
        MultimodalMessage memoryMessage = Assert.Single(envelope.ModelMessages, message => message.Name == "memory");
        Assert.Contains("alpha should be injected", memoryMessage.GetPrimaryText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alpha should not be injected", memoryMessage.GetPrimaryText(), StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<object[]> CreateVectorStores()
    {
        yield return new object[]
        {
            "memory",
            new InMemoryVectorMemoryStore(),
            () => Task.CompletedTask
        };

        string fileSystemRoot = Path.Combine(
            Path.GetTempPath(),
            "agentkernel-next-rag-tests",
            Guid.NewGuid().ToString("N"));
        yield return new object[]
        {
            "filesystem",
            new FileSystemVectorMemoryStore(fileSystemRoot),
            () =>
            {
                if (Directory.Exists(fileSystemRoot))
                {
                    Directory.Delete(fileSystemRoot, recursive: true);
                }

                return Task.CompletedTask;
            }
        };

        string sqlitePath = Path.Combine(
            Path.GetTempPath(),
            "agentkernel-next-rag-tests",
            $"{Guid.NewGuid():N}.sqlite");
        yield return new object[]
        {
            "sqlite",
            new SqliteVectorMemoryStore(sqlitePath),
            () =>
            {
                if (File.Exists(sqlitePath))
                {
                    File.Delete(sqlitePath);
                }

                return Task.CompletedTask;
            }
        };
    }

    private static IReadOnlyDictionary<string, string> ScopeMetadata(
        string scope,
        string type)
    {
        return new Dictionary<string, string>
        {
            ["scope"] = scope,
            ["type"] = type
        };
    }

    private sealed class CountingSemanticEmbeddingGenerator : IEmbeddingGenerator
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<float>> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            string normalized = text.ToLowerInvariant();
            float[] embedding =
            {
                normalized.Contains("alpha", StringComparison.Ordinal) ? 1 : 0,
                normalized.Contains("beta", StringComparison.Ordinal) ? 1 : 0,
                normalized.Contains("gamma", StringComparison.Ordinal) ? 1 : 0
            };

            return Task.FromResult<IReadOnlyList<float>>(embedding);
        }
    }
}
