namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Stable reference to an artifact known by the kernel or an external store.
/// </summary>
public sealed record ArtifactRef(
    string ArtifactId,
    string Uri,
    string? Kind = null,
    string? DisplayName = null,
    string? MimeType = null,
    long? SizeBytes = null);

/// <summary>
/// Metadata for a binary or file-like resource produced or consumed by an agent workflow.
/// </summary>
public sealed record AgentArtifact(
    string ArtifactId,
    string Kind,
    string Uri,
    string? DisplayName,
    string? MimeType,
    long? SizeBytes,
    DateTimeOffset CreatedAtUtc,
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? SourceToolId = null,
    string? SourceCallId = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public ArtifactRef ToRef()
    {
        return new ArtifactRef(ArtifactId, Uri, Kind, DisplayName, MimeType, SizeBytes);
    }
}

/// <summary>
/// Metadata keys used when artifact records are projected into kernel events or timelines.
/// </summary>
public static class AgentArtifactMetadataKeys
{
    public const string ArtifactKind = "artifactKind";
    public const string Uri = "uri";
    public const string SizeBytes = "sizeBytes";
    public const string SourceToolId = "sourceToolId";
    public const string SourceCallId = "sourceCallId";
}

/// <summary>
/// Request used to save artifact content into an artifact store.
/// </summary>
public sealed record AgentArtifactWriteRequest(
    string Kind,
    string? DisplayName = null,
    string? MimeType = null,
    string? ArtifactId = null,
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? SourceToolId = null,
    string? SourceCallId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Query shape for artifact metadata.
/// </summary>
public sealed record AgentArtifactQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    string? Kind = null,
    string? SourceToolId = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// Stores and reads workflow artifacts such as images, logs, generated files, and captured outputs.
/// </summary>
public interface IAgentArtifactStore
{
    Task<AgentArtifact> SaveAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default);

    Task<AgentArtifact?> GetAsync(
        string artifactId,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentArtifact>> QueryAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default);
}
