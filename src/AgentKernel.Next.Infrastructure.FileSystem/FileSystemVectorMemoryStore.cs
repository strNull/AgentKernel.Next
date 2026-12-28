using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

/// <summary>
/// File-system backed vector memory store for desktop and lightweight durable hosts.
/// </summary>
public sealed class FileSystemVectorMemoryStore : IVectorMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _rootDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<FileSystemVectorMemoryStore> _logger;

    public FileSystemVectorMemoryStore(
        string rootDirectory,
        ILogger<FileSystemVectorMemoryStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Vector memory directory cannot be empty.", nameof(rootDirectory));
        }

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _logger = logger ?? NullLogger<FileSystemVectorMemoryStore>.Instance;
        Directory.CreateDirectory(_rootDirectory);
    }

    public async Task UpsertAsync(
        MemoryDocument document,
        IReadOnlyList<float> embedding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(embedding);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(CollectionDirectory(document.Collection));
            await WriteJsonAsync(
                DocumentPath(document.Collection, document.DocumentId),
                new Entry(document, embedding.ToArray()),
                cancellationToken);
            _logger.LogDebug(
                "Vector memory document upserted. Collection={Collection}, DocumentId={DocumentId}",
                document.Collection,
                document.DocumentId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MemoryDocument?> GetAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) || string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Entry? entry = await ReadEntryAsync(DocumentPath(collection, documentId), cancellationToken);
            return entry?.Document;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryDocument>> QueryAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<MemoryDocument>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<MemoryDocument> documents = new();
            await foreach (Entry entry in ReadEntriesAsync(query.Collection, cancellationToken))
            {
                if (MatchesQuery(entry.Document, query))
                {
                    documents.Add(entry.Document);
                }
            }

            return documents
                .OrderBy(document => document.Collection, StringComparer.OrdinalIgnoreCase)
                .ThenBy(document => document.DocumentId, StringComparer.Ordinal)
                .Skip(Math.Max(query.Skip, 0))
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        VectorMemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Embedding);
        if (request.TopK <= 0 ||
            string.IsNullOrWhiteSpace(request.Collection) ||
            request.Embedding.Count == 0)
        {
            return Array.Empty<MemorySearchResult>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<MemorySearchResult> results = new();
            await foreach (Entry entry in ReadEntriesAsync(request.Collection, cancellationToken))
            {
                if (!MatchesMetadata(entry.Document, request.Metadata))
                {
                    continue;
                }

                double score = CosineSimilarity(request.Embedding, entry.Embedding);
                if (score > 0)
                {
                    results.Add(new MemorySearchResult(entry.Document, score));
                }
            }

            return results
                .OrderByDescending(result => result.Score)
                .ThenBy(result => result.Document.DocumentId, StringComparer.Ordinal)
                .Take(Math.Min(request.TopK, 1000))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) || string.IsNullOrWhiteSpace(documentId))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            string path = DocumentPath(collection, documentId);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async IAsyncEnumerable<Entry> ReadEntriesAsync(
        string? collection,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IEnumerable<string> collectionDirectories = string.IsNullOrWhiteSpace(collection)
            ? Directory.EnumerateDirectories(_rootDirectory)
            : Directory.Exists(CollectionDirectory(collection))
                ? new[] { CollectionDirectory(collection) }
                : Array.Empty<string>();

        foreach (string collectionDirectory in collectionDirectories)
        {
            foreach (string path in Directory.EnumerateFiles(collectionDirectory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Entry? entry = await ReadEntryAsync(path, cancellationToken);
                if (entry is not null)
                {
                    yield return entry;
                }
            }
        }
    }

    private async Task<Entry?> ReadEntryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<Entry>(stream, JsonOptions, cancellationToken);
    }

    private static async Task WriteJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
    }

    private string CollectionDirectory(string collection) =>
        Path.Combine(_rootDirectory, EncodePathSegment(collection));

    private string DocumentPath(string collection, string documentId) =>
        Path.Combine(CollectionDirectory(collection), $"{EncodePathSegment(documentId)}.json");

    private static string EncodePathSegment(string value)
    {
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        return encoded.Replace('+', '-').Replace('/', '_').TrimEnd('=');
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

        return leftNorm <= 0 || rightNorm <= 0
            ? 0
            : dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private sealed record Entry(
        MemoryDocument Document,
        IReadOnlyList<float> Embedding);
}
