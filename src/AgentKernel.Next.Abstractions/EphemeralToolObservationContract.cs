namespace AgentKernel.Next.Abstractions;

/// <summary>
/// A model-visible observation produced by a tool for the immediately following
/// model invocation. The runtime owns the observation after the tool returns it
/// and must dispose it after that invocation reaches a terminal outcome.
/// </summary>
public sealed class EphemeralToolObservation : IDisposable
{
    private IReadOnlyList<MessagePart> _parts;
    private int _disposed;

    public EphemeralToolObservation(string observationId, IReadOnlyList<MessagePart> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observationId);
        ArgumentNullException.ThrowIfNull(parts);

        if (parts.Count == 0 || parts.Count > EphemeralToolObservationLimits.MaxPartsPerObservation)
        {
            throw new ArgumentOutOfRangeException(nameof(parts));
        }

        MessagePart[] ownedParts = parts.ToArray();
        if (ownedParts.Any(part => part is not ImageMessagePart and not BinaryMessagePart))
        {
            throw new ArgumentException(
                "Ephemeral observations accept only runtime-owned in-memory binary message parts.",
                nameof(parts));
        }
        long binaryBytes = CountBinaryBytes(ownedParts);
        if (binaryBytes > EphemeralToolObservationLimits.MaxBinaryBytesPerObservation)
        {
            throw new ArgumentOutOfRangeException(nameof(parts));
        }

        ObservationId = observationId;
        _parts = ownedParts;
        BinaryByteCount = binaryBytes;
    }

    public string ObservationId { get; }
    public IReadOnlyList<MessagePart> Parts => _parts;
    public long BinaryByteCount { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IReadOnlyList<MessagePart> parts = Interlocked.Exchange(ref _parts, Array.Empty<MessagePart>());
        HashSet<byte[]> clearedBuffers = new(ReferenceEqualityComparer.Instance);
        foreach (MessagePart part in parts)
        {
            byte[]? data = part switch
            {
                ImageMessagePart image => image.Data,
                BinaryMessagePart binary => binary.Data,
                _ => null
            };

            if (data is not null && clearedBuffers.Add(data))
            {
                Array.Clear(data);
            }
        }
    }

    private static long CountBinaryBytes(IEnumerable<MessagePart> parts)
    {
        long total = 0;
        foreach (MessagePart part in parts)
        {
            total = checked(total + part switch
            {
                ImageMessagePart image => image.Data.LongLength,
                BinaryMessagePart binary => binary.Data.LongLength,
                _ => 0
            });
        }

        return total;
    }
}

public static class EphemeralToolObservationLimits
{
    public const int MaxObservationsPerModelInvocation = 4;
    public const int MaxPartsPerObservation = 8;
    public const long MaxBinaryBytesPerObservation = 16L * 1024L * 1024L;
    public const long MaxBinaryBytesPerModelInvocation = 32L * 1024L * 1024L;
}
