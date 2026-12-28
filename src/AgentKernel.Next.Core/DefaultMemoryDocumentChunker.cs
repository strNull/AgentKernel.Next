using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default text chunker for long-term memory ingestion.
/// </summary>
public sealed class DefaultMemoryDocumentChunker : IMemoryDocumentChunker
{
    public IReadOnlyList<MemoryDocument> Chunk(
        MemorySourceDocument source,
        MemoryChunkingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        MemoryChunkingOptions resolvedOptions = NormalizeOptions(options);
        string text = NormalizeText(source.Text);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<MemoryDocument>();
        }

        IReadOnlyList<string> chunks = resolvedOptions.PreserveParagraphs
            ? ChunkByParagraphs(text, resolvedOptions)
            : ChunkByLength(text, resolvedOptions);

        return chunks
            .Select((chunk, index) => new MemoryDocument(
                $"{source.SourceId}#chunk-{index:D4}",
                source.Collection,
                chunk,
                BuildMetadata(source, index, chunks.Count)))
            .ToArray();
    }

    private static MemoryChunkingOptions NormalizeOptions(MemoryChunkingOptions? options)
    {
        MemoryChunkingOptions resolved = options ?? new MemoryChunkingOptions();
        int maxChunkLength = Math.Max(resolved.MaxChunkLength, 128);
        int overlapLength = Math.Clamp(resolved.OverlapLength, 0, maxChunkLength / 2);
        return resolved with
        {
            MaxChunkLength = maxChunkLength,
            OverlapLength = overlapLength
        };
    }

    private static IReadOnlyList<string> ChunkByParagraphs(
        string text,
        MemoryChunkingOptions options)
    {
        string[] paragraphs = text
            .Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> chunks = new();
        string current = string.Empty;

        foreach (string paragraph in paragraphs)
        {
            if (paragraph.Length > options.MaxChunkLength)
            {
                AddIfNotEmpty(chunks, current);
                current = string.Empty;
                chunks.AddRange(ChunkByLength(paragraph, options));
                continue;
            }

            string candidate = string.IsNullOrWhiteSpace(current)
                ? paragraph
                : $"{current}\n\n{paragraph}";

            if (candidate.Length <= options.MaxChunkLength)
            {
                current = candidate;
                continue;
            }

            AddIfNotEmpty(chunks, current);
            current = paragraph;
        }

        AddIfNotEmpty(chunks, current);
        return chunks;
    }

    private static IReadOnlyList<string> ChunkByLength(
        string text,
        MemoryChunkingOptions options)
    {
        List<string> chunks = new();
        int step = Math.Max(options.MaxChunkLength - options.OverlapLength, 1);

        for (int start = 0; start < text.Length; start += step)
        {
            int length = Math.Min(options.MaxChunkLength, text.Length - start);
            AddIfNotEmpty(chunks, text.Substring(start, length));
            if (start + length >= text.Length)
            {
                break;
            }
        }

        return chunks;
    }

    private static IReadOnlyDictionary<string, string> BuildMetadata(
        MemorySourceDocument source,
        int chunkIndex,
        int chunkCount)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [MemoryDocumentMetadataKeys.SourceId] = source.SourceId,
            [MemoryDocumentMetadataKeys.ChunkIndex] = chunkIndex.ToString(),
            [MemoryDocumentMetadataKeys.ChunkCount] = chunkCount.ToString()
        };

        if (!string.IsNullOrWhiteSpace(source.DisplayName))
        {
            metadata[MemoryDocumentMetadataKeys.SourceDisplayName] = source.DisplayName;
        }

        if (source.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> item in source.Metadata)
            {
                metadata[item.Key] = item.Value;
            }
        }

        return metadata;
    }

    private static string NormalizeText(string text)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
    }

    private static void AddIfNotEmpty(List<string> chunks, string value)
    {
        string chunk = value.Trim();
        if (!string.IsNullOrWhiteSpace(chunk))
        {
            chunks.Add(chunk);
        }
    }
}
