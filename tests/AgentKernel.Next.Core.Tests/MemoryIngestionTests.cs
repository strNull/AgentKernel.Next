using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class MemoryIngestionTests
{
    [Fact]
    public async Task IngestAsync_ChunksEmbedsAndStoresDocuments()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        DefaultMemoryIngestionPipeline ingestionPipeline = new(
            embeddingGenerator,
            vectorStore,
            new DefaultMemoryDocumentChunker(),
            memoryAccessRecorder: auditStore);

        MemoryIngestionResult result = await ingestionPipeline.IngestAsync(new MemoryIngestionRequest(
            new[]
            {
                new MemorySourceDocument(
                    "doc-printer",
                    "support",
                    "Printer setup requires installing the driver before connecting the device.",
                    "printer.md"),
                new MemorySourceDocument(
                    "doc-photo",
                    "support",
                    "Dog photos are usually organized by capture date and camera metadata.",
                    "photos.md")
            }));

        IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("how to install printer driver");
        IReadOnlyList<MemorySearchResult> searchResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest("support", queryEmbedding, 1));

        Assert.Equal(2, result.SourceCount);
        Assert.Equal(2, result.ChunkCount);
        Assert.Empty(result.Warnings);
        MemorySearchResult searchResult = Assert.Single(searchResults);
        Assert.Equal("doc-printer#chunk-0000", searchResult.Document.DocumentId);
        Assert.Equal("printer.md", searchResult.Document.Metadata?[MemoryDocumentMetadataKeys.SourceDisplayName]);
        MemoryDocument? restoredDocument = await vectorStore.GetAsync("support", "doc-printer#chunk-0000");
        Assert.Equal("doc-printer#chunk-0000", restoredDocument?.DocumentId);
        MemoryDocument metadataMatchedDocument = Assert.Single(await vectorStore.QueryAsync(new MemoryDocumentQuery(
            Collection: "support",
            Metadata: new Dictionary<string, string>
            {
                [MemoryDocumentMetadataKeys.SourceDisplayName] = "printer.md"
            })));
        Assert.Equal("doc-printer#chunk-0000", metadataMatchedDocument.DocumentId);
        MemoryDocument prefixedDocument = Assert.Single(await vectorStore.QueryAsync(new MemoryDocumentQuery(
            Collection: "support",
            DocumentIdPrefix: "doc-photo",
            Take: 1)));
        Assert.Equal("doc-photo#chunk-0000", prefixedDocument.DocumentId);
        Assert.True(await vectorStore.DeleteAsync("support", "doc-photo#chunk-0000"));
        Assert.Null(await vectorStore.GetAsync("support", "doc-photo#chunk-0000"));
        IReadOnlyList<float> deletedQueryEmbedding = await embeddingGenerator.GenerateAsync("dog photo");
        Assert.Empty(await vectorStore.SearchAsync(new VectorMemorySearchRequest("support", deletedQueryEmbedding, 1)));
        Assert.Equal(2, (await auditStore.QueryAsync(new MemoryAccessAuditQuery(
            Collection: "support",
            AccessKind: MemoryAccessKind.Ingest,
            IsAllowed: true))).Count);
    }

    [Fact]
    public async Task AgentKernelBuilder_CreatesDefaultMemoryIngestionPipelineWhenVectorMemoryIsConfigured()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithVectorMemory(embeddingGenerator, vectorStore)
            .WithMemoryAccessAuditStore(auditStore)
            .WithModelClient(new FakeModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        MemoryIngestionResult result = await kernel.IngestMemoryAsync(new MemoryIngestionRequest(
            new[]
            {
                new MemorySourceDocument(
                    "doc-driver",
                    "desktop",
                    "Printer driver installation should be completed before testing the printer.")
            }));

        IReadOnlyList<float> queryEmbedding = await embeddingGenerator.GenerateAsync("printer driver");
        IReadOnlyList<MemorySearchResult> searchResults = await vectorStore.SearchAsync(
            new VectorMemorySearchRequest("desktop", queryEmbedding, 1));

        Assert.NotNull(kernel.MemoryIngestionPipeline);
        Assert.NotNull(kernel.MemoryAccessAuditStore);
        Assert.Single(result.Documents);
        Assert.Equal("doc-driver#chunk-0000", Assert.Single(searchResults).Document.DocumentId);
        MemoryDocument? restoredDocument = await kernel.GetMemoryDocumentAsync("desktop", "doc-driver#chunk-0000");
        Assert.Equal("doc-driver#chunk-0000", restoredDocument?.DocumentId);
        MemoryDocument queriedDocument = Assert.Single(await kernel.QueryMemoryDocumentsAsync(new MemoryDocumentQuery(
            Collection: "desktop",
            DocumentIdPrefix: "doc-driver")));
        Assert.Equal("doc-driver#chunk-0000", queriedDocument.DocumentId);
        Assert.True(await kernel.DeleteMemoryDocumentAsync("desktop", "doc-driver#chunk-0000"));
        Assert.Null(await kernel.GetMemoryDocumentAsync("desktop", "doc-driver#chunk-0000"));
        MemoryAccessRecord deleteAccess = Assert.Single(await kernel.QueryMemoryAccessAsync(new MemoryAccessAuditQuery(
            Collection: "desktop",
            AccessKind: MemoryAccessKind.Delete,
            IsAllowed: true)));
        Assert.Equal("doc-driver#chunk-0000", deleteAccess.Metadata?[MemoryDocumentMetadataKeys.DocumentId]);
        MemoryAccessRecord memoryAccess = Assert.Single(await kernel.QueryMemoryAccessAsync(new MemoryAccessAuditQuery(
            Collection: "desktop",
            AccessKind: MemoryAccessKind.Ingest,
            IsAllowed: true)));
        MemoryAccessRecord? restoredMemoryAccess = await kernel.GetMemoryAccessAsync(memoryAccess.RecordId);

        Assert.Equal(memoryAccess.RecordId, restoredMemoryAccess?.RecordId);
    }

    [Fact]
    public async Task WithInMemoryVectorMemory_UsesZeroEmbeddingGeneratorForLocalPipelineSmokeTests()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithInMemoryVectorMemory()
            .WithModelClient(new FakeModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        MemoryIngestionResult result = await kernel.IngestMemoryAsync(new MemoryIngestionRequest(
            new[]
            {
                new MemorySourceDocument(
                    "doc-zero",
                    "local",
                    "This document only verifies that memory ingestion is wired end to end.")
            }));
        IReadOnlyList<MemoryDocument> documents = await kernel.QueryMemoryDocumentsAsync(
            new MemoryDocumentQuery(Collection: "local"));

        Assert.NotNull(kernel.MemoryIngestionPipeline);
        Assert.NotNull(kernel.VectorMemoryStore);
        MemoryDocument document = Assert.Single(result.Documents);
        Assert.Equal("doc-zero#chunk-0000", document.DocumentId);
        Assert.Equal(document.DocumentId, Assert.Single(documents).DocumentId);
    }

    [Fact]
    public async Task ZeroEmbeddingGenerator_ReturnsConfiguredZeroVector()
    {
        ZeroEmbeddingGenerator generator = new(3);

        IReadOnlyList<float> embedding = await generator.GenerateAsync("anything");

        Assert.Equal(new[] { 0f, 0f, 0f }, embedding);
    }

    [Fact]
    public async Task DeleteMemoryDocumentAsync_DeniesWhenAgentGrantIsInsufficient()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithVectorMemory(embeddingGenerator, vectorStore)
            .WithMemoryAccessAuditStore(auditStore)
            .WithModelClient(new FakeModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        await vectorStore.UpsertAsync(
            new MemoryDocument("doc-secure#chunk-0000", "secure", "delete protected"),
            await embeddingGenerator.GenerateAsync("delete protected"));
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-readonly-delete",
            "Read Only Delete",
            "Test agent.",
            new[] { new AgentCapabilityGrant("memory:secure", CapabilityPermission.Read) });

        bool deleted = await kernel.DeleteMemoryDocumentAsync(new MemoryDocumentDeleteRequest(
            "secure",
            "doc-secure#chunk-0000",
            agent,
            SessionId: "session-delete",
            ThreadId: "thread-delete"));

        Assert.False(deleted);
        Assert.NotNull(await kernel.GetMemoryDocumentAsync("secure", "doc-secure#chunk-0000"));
        MemoryAccessRecord deniedRecord = Assert.Single(await kernel.QueryMemoryAccessAsync(new MemoryAccessAuditQuery(
            Collection: "secure",
            AgentId: agent.AgentId,
            AccessKind: MemoryAccessKind.Delete,
            IsAllowed: false)));
        Assert.Equal(CapabilityPermission.Modify, deniedRecord.RequiredPermission);
        Assert.Equal("memory:secure", deniedRecord.CapabilityId);
        Assert.Equal("doc-secure#chunk-0000", deniedRecord.Metadata?[MemoryDocumentMetadataKeys.DocumentId]);
        Assert.Equal(MemoryAccessPolicyDecisionCodes.CapabilityGrantMissing, deniedRecord.Metadata?[PolicyDecisionMetadataKeys.PolicyCode]);
    }

    [Fact]
    public async Task IngestAsync_DeniesCollectionWhenAgentGrantIsInsufficient()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        DefaultMemoryIngestionPipeline ingestionPipeline = new(
            embeddingGenerator,
            vectorStore,
            memoryAccessRecorder: auditStore);
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-readonly-memory",
            "Read Only",
            "Test agent.",
            new[] { new AgentCapabilityGrant("memory:support", CapabilityPermission.Read) });

        MemoryIngestionResult result = await ingestionPipeline.IngestAsync(new MemoryIngestionRequest(
            new[]
            {
                new MemorySourceDocument(
                    "doc-denied",
                    "support",
                    "Printer driver details.")
            },
            Agent: agent,
            SessionId: "session-memory",
            ThreadId: "thread-memory"));

        IReadOnlyList<MemoryAccessRecord> deniedRecords = await auditStore.QueryAsync(new MemoryAccessAuditQuery(
            Collection: "support",
            AgentId: agent.AgentId,
            AccessKind: MemoryAccessKind.Ingest,
            IsAllowed: false));

        Assert.Equal(0, result.ChunkCount);
        Assert.Single(result.Warnings);
        MemoryAccessRecord deniedRecord = Assert.Single(deniedRecords);
        Assert.Equal(CapabilityPermission.Modify, deniedRecord.RequiredPermission);
        Assert.Equal("memory:support", deniedRecord.CapabilityId);
    }

    [Fact]
    public async Task MemoryContextPipeline_DeniesRetrievalWhenAgentGrantIsMissing()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryConversationStore conversationStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-memory-reader",
            "Memory Reader",
            "Test agent.",
            new[] { new AgentCapabilityGrant("memory:public", CapabilityPermission.Read) });
        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-memory", agent);
        ConversationThread thread = new(
            "thread-memory",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        await vectorStore.UpsertAsync(
            new MemoryDocument("private-doc", "private", "secret printer driver note"),
            await embeddingGenerator.GenerateAsync("printer driver"));

        DefaultMemoryContextPipeline pipeline = new(
            conversationStore,
            embeddingGenerator,
            vectorStore,
            memoryAccessRecorder: auditStore);
        MemoryContextEnvelope envelope = await pipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            MultimodalMessageFactory.Text(MessageRole.User, "printer driver"),
            ConversationWindowSize: 8,
            Collection: "private"));

        IReadOnlyList<MemoryAccessRecord> deniedRecords = await auditStore.QueryAsync(new MemoryAccessAuditQuery(
            Collection: "private",
            AgentId: agent.AgentId,
            AccessKind: MemoryAccessKind.Retrieve,
            IsAllowed: false));

        Assert.Empty(envelope.RetrievedMemories);
        Assert.DoesNotContain(envelope.ModelMessages, message => message.Name == "memory");
        Assert.Single(deniedRecords);
    }

    [Fact]
    public async Task MemoryContextPipeline_RecordsScopeDenialMetadata()
    {
        KeywordEmbeddingGenerator embeddingGenerator = new();
        InMemoryVectorMemoryStore vectorStore = new();
        InMemoryConversationStore conversationStore = new();
        InMemoryMemoryAccessAuditStore auditStore = new();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-memory-scoped-reader",
            "Memory Scoped Reader",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant(
                    "memory:private",
                    CapabilityPermission.Read,
                    Scopes: new[]
                    {
                        new CapabilityScope("memory.collection", "public")
                    })
            });
        SessionDescriptor session = await conversationStore.GetOrCreateSessionAsync("session-memory-scope", agent);
        ConversationThread thread = new(
            "thread-memory-scope",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        DefaultMemoryContextPipeline pipeline = new(
            conversationStore,
            embeddingGenerator,
            vectorStore,
            memoryAccessRecorder: auditStore);
        MemoryContextEnvelope envelope = await pipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            MultimodalMessageFactory.Text(MessageRole.User, "printer driver"),
            ConversationWindowSize: 8,
            Collection: "private"));

        MemoryAccessRecord deniedRecord = Assert.Single(await auditStore.QueryAsync(new MemoryAccessAuditQuery(
            Collection: "private",
            AgentId: agent.AgentId,
            AccessKind: MemoryAccessKind.Retrieve,
            IsAllowed: false)));

        Assert.Empty(envelope.RetrievedMemories);
        Assert.Equal(MemoryAccessPolicyDecisionCodes.CapabilityScopeDenied, deniedRecord.Metadata?[PolicyDecisionMetadataKeys.PolicyCode]);
        Assert.Equal("memory.collection", deniedRecord.Metadata?[PolicyDecisionMetadataKeys.ScopeType]);
        Assert.Equal("private", deniedRecord.Metadata?[PolicyDecisionMetadataKeys.ScopeValue]);
    }

    private sealed class KeywordEmbeddingGenerator : IEmbeddingGenerator
    {
        public Task<IReadOnlyList<float>> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            string normalized = text.ToLowerInvariant();
            float[] embedding =
            {
                ContainsAny(normalized, "printer", "driver", "install") ? 1 : 0,
                ContainsAny(normalized, "dog", "photo", "camera") ? 1 : 0
            };

            return Task.FromResult<IReadOnlyList<float>>(embedding);
        }

        private static bool ContainsAny(string text, params string[] keywords)
        {
            return keywords.Any(text.Contains);
        }
    }

    private sealed class FakeModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "ok"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class FakeToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
        }
    }
}
