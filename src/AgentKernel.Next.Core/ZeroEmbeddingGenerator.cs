using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Placeholder embedding generator that returns the same zero vector for every input.
/// </summary>
/// <remarks>
/// This implementation is intended for tests, demos, and local wiring checks where the host
/// needs the memory ingestion pipeline to run without calling an external embedding service.
/// It does not provide semantic retrieval quality.
/// </remarks>
public sealed class ZeroEmbeddingGenerator : IEmbeddingGenerator
{
    public const int DefaultDimensions = 8;

    public static ZeroEmbeddingGenerator Instance { get; } = new();

    private readonly float[] _embedding;

    public ZeroEmbeddingGenerator(int dimensions = DefaultDimensions)
    {
        if (dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Embedding dimensions must be greater than zero.");
        }

        _embedding = new float[dimensions];
    }

    public Task<IReadOnlyList<float>> GenerateAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<float>>(_embedding);
    }
}
