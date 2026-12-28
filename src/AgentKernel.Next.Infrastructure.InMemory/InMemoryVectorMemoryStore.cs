using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory vector memory store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryVectorMemoryStore : IVectorMemoryStore
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Entry>> _collections =
        new(StringComparer.OrdinalIgnoreCase);

    public Task UpsertAsync(
        MemoryDocument document,
        IReadOnlyList<float> embedding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(embedding);

        ConcurrentDictionary<string, Entry> collection = _collections.GetOrAdd(
            document.Collection,
            _ => new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase));
        collection[document.DocumentId] = new Entry(document, embedding.ToArray());
        return Task.CompletedTask;
    }

    public Task<MemoryDocument?> GetAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) ||
            string.IsNullOrWhiteSpace(documentId) ||
            !_collections.TryGetValue(collection, out ConcurrentDictionary<string, Entry>? entries) ||
            !entries.TryGetValue(documentId, out Entry? entry))
        {
            return Task.FromResult<MemoryDocument?>(null);
        }

        return Task.FromResult<MemoryDocument?>(entry.Document);
    }

    public Task<IReadOnlyList<MemoryDocument>> QueryAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<MemoryDocument>>(Array.Empty<MemoryDocument>());
        }

        int skip = Math.Max(query.Skip, 0);
        int take = Math.Min(query.Take, 1000);
        IEnumerable<MemoryDocument> documents = _collections
            .Where(collection => string.IsNullOrWhiteSpace(query.Collection) ||
                string.Equals(collection.Key, query.Collection, StringComparison.OrdinalIgnoreCase))
            .SelectMany(collection => collection.Value.Values.Select(entry => entry.Document))
            .Where(document => MatchesQuery(document, query))
            .OrderBy(document => document.Collection, StringComparer.OrdinalIgnoreCase)
            .ThenBy(document => document.DocumentId, StringComparer.Ordinal)
            .Skip(skip)
            .Take(take);

        return Task.FromResult<IReadOnlyList<MemoryDocument>>(documents.ToArray());
    }

    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        VectorMemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Embedding);
        if (request.TopK <= 0 ||
            string.IsNullOrWhiteSpace(request.Collection) ||
            request.Embedding.Count == 0 ||
            !_collections.TryGetValue(request.Collection, out ConcurrentDictionary<string, Entry>? entries))
        {
            return Task.FromResult<IReadOnlyList<MemorySearchResult>>(Array.Empty<MemorySearchResult>());
        }

        IReadOnlyList<MemorySearchResult> result = entries.Values
            .Where(entry => MatchesMetadata(entry.Document, request.Metadata))
            .Select(entry => new MemorySearchResult(
                entry.Document,
                CosineSimilarity(request.Embedding, entry.Embedding)))
            .Where(result => result.Score > 0)
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Document.DocumentId, StringComparer.Ordinal)
            .Take(Math.Min(request.TopK, 1000))
            .ToArray();

        return Task.FromResult(result);
    }

    public Task<bool> DeleteAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) ||
            string.IsNullOrWhiteSpace(documentId) ||
            !_collections.TryGetValue(collection, out ConcurrentDictionary<string, Entry>? entries))
        {
            return Task.FromResult(false);
        }

        bool removed = entries.TryRemove(documentId, out _);
        if (entries.IsEmpty)
        {
            _collections.TryRemove(collection, out _);
        }

        return Task.FromResult(removed);
    }

    private static bool MatchesQuery(MemoryDocument document, MemoryDocumentQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.DocumentIdPrefix) &&
            !document.DocumentId.StartsWith(query.DocumentIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return MatchesMetadata(document, query.Metadata);
    }

    private static bool MatchesMetadata(
        MemoryDocument document,
        IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return true;
        }

        if (document.Metadata is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> expected in metadata)
        {
            if (!document.Metadata.TryGetValue(expected.Key, out string? actual) ||
                !string.Equals(actual, expected.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static double CosineSimilarity(
        IReadOnlyList<float> left,
        IReadOnlyList<float> right)
    {
        int dimensions = Math.Min(left.Count, right.Count);
        if (dimensions == 0)
        {
            return 0;
        }

        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (int index = 0; index < dimensions; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        if (leftNorm <= 0 || rightNorm <= 0)
        {
            return 0;
        }

        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private sealed record Entry(
        MemoryDocument Document,
        IReadOnlyList<float> Embedding);
}
