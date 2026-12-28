using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default ingestion pipeline that chunks source text, embeds each chunk, and upserts it into vector memory.
/// </summary>
public sealed class DefaultMemoryIngestionPipeline : IMemoryIngestionPipeline
{
    private readonly IEmbeddingGenerator _embeddingGenerator;
    private readonly IVectorMemoryStore _vectorMemoryStore;
    private readonly IMemoryDocumentChunker _chunker;
    private readonly IMemoryAccessPolicy _memoryAccessPolicy;
    private readonly IMemoryAccessRecorder _memoryAccessRecorder;
    private readonly ILogger<DefaultMemoryIngestionPipeline> _logger;

    public DefaultMemoryIngestionPipeline(
        IEmbeddingGenerator embeddingGenerator,
        IVectorMemoryStore vectorMemoryStore,
        IMemoryDocumentChunker? chunker = null,
        IMemoryAccessPolicy? memoryAccessPolicy = null,
        IMemoryAccessRecorder? memoryAccessRecorder = null,
        ILogger<DefaultMemoryIngestionPipeline>? logger = null)
    {
        _embeddingGenerator = embeddingGenerator ?? throw new ArgumentNullException(nameof(embeddingGenerator));
        _vectorMemoryStore = vectorMemoryStore ?? throw new ArgumentNullException(nameof(vectorMemoryStore));
        _chunker = chunker ?? new DefaultMemoryDocumentChunker();
        _memoryAccessPolicy = memoryAccessPolicy ?? new DefaultMemoryAccessPolicy();
        _memoryAccessRecorder = memoryAccessRecorder ?? NullMemoryAccessRecorder.Instance;
        _logger = logger ?? NullLogger<DefaultMemoryIngestionPipeline>.Instance;
    }

    public async Task<MemoryIngestionResult> IngestAsync(
        MemoryIngestionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Sources);

        List<MemoryDocument> documents = new();
        List<string> warnings = new();

        foreach (MemorySourceDocument source in request.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(source.SourceId))
            {
                warnings.Add("Skipped a memory source because SourceId is empty.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(source.Collection))
            {
                warnings.Add($"Skipped memory source '{source.SourceId}' because Collection is empty.");
                continue;
            }

            MemoryAccessPolicyRequest policyRequest = new(
                MemoryAccessKind.Ingest,
                source.Collection,
                CapabilityPermission.Modify,
                request.Agent,
                request.SessionId,
                request.ThreadId);
            MemoryAccessPolicyDecision policyDecision = _memoryAccessPolicy.Evaluate(policyRequest);
            if (!policyDecision.IsAllowed)
            {
                string warning = $"Skipped memory source '{source.SourceId}' because access to collection '{source.Collection}' was denied.";
                warnings.Add(warning);
                await RecordAccessAsync(
                    policyRequest,
                    policyDecision,
                    documentCount: 0,
                    resultCount: 0,
                    cancellationToken);
                continue;
            }

            IReadOnlyList<MemoryDocument> chunks = _chunker.Chunk(source, request.ChunkingOptions);
            if (chunks.Count == 0)
            {
                warnings.Add($"Skipped memory source '{source.SourceId}' because Text is empty.");
                continue;
            }

            foreach (MemoryDocument chunk in chunks)
            {
                IReadOnlyList<float> embedding = await _embeddingGenerator.GenerateAsync(
                    chunk.Text,
                    cancellationToken);
                if (embedding.Count == 0)
                {
                    warnings.Add($"Skipped memory chunk '{chunk.DocumentId}' because embedding is empty.");
                    continue;
                }

                await _vectorMemoryStore.UpsertAsync(chunk, embedding, cancellationToken);
                documents.Add(chunk);
            }

            await RecordAccessAsync(
                policyRequest,
                policyDecision,
                chunks.Count,
                chunks.Count,
                cancellationToken);
        }

        _logger.LogInformation(
            "Memory ingestion completed. SourceCount={SourceCount}, ChunkCount={ChunkCount}, WarningCount={WarningCount}",
            request.Sources.Count,
            documents.Count,
            warnings.Count);

        return new MemoryIngestionResult(
            request.Sources.Count,
            documents.Count,
            documents,
            warnings);
    }

    private Task RecordAccessAsync(
        MemoryAccessPolicyRequest request,
        MemoryAccessPolicyDecision decision,
        int documentCount,
        int resultCount,
        CancellationToken cancellationToken)
    {
        return _memoryAccessRecorder.RecordAsync(
            new MemoryAccessRecord(
                Guid.NewGuid().ToString("N"),
                request.AccessKind,
                request.Collection,
                decision.IsAllowed,
                DateTimeOffset.UtcNow,
                request.Agent?.AgentId,
                request.SessionId,
                request.ThreadId,
                DefaultMemoryAccessPolicy.ResolveCapabilityId(request),
                request.RequiredPermission,
                documentCount,
                resultCount,
                decision.Reason,
                CreateAccessMetadata(request, decision)),
            cancellationToken);
    }

    private static IReadOnlyDictionary<string, string>? CreateAccessMetadata(
        MemoryAccessPolicyRequest request,
        MemoryAccessPolicyDecision decision)
    {
        return PolicyMetadataBuilder.Merge(request.Metadata, decision.Metadata, decision.Code);
    }
}
