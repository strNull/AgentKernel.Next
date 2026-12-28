using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory artifact store for tests, demos, and lightweight hosts.
/// </summary>
public sealed class InMemoryAgentArtifactStore : IAgentArtifactStore
{
    private readonly ConcurrentDictionary<string, AgentArtifact> _artifacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]> _content = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AgentArtifact> SaveAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);

        string artifactId = string.IsNullOrWhiteSpace(request.ArtifactId)
            ? Guid.NewGuid().ToString("N")
            : request.ArtifactId;

        await using MemoryStream buffer = new();
        await content.CopyToAsync(buffer, cancellationToken);
        byte[] bytes = buffer.ToArray();

        AgentArtifact artifact = new(
            artifactId,
            request.Kind,
            $"artifact://{artifactId}",
            request.DisplayName,
            request.MimeType,
            bytes.LongLength,
            DateTimeOffset.UtcNow,
            request.SessionId,
            request.ThreadId,
            request.AgentId,
            request.SourceToolId,
            request.SourceCallId,
            request.Metadata);

        _artifacts[artifact.ArtifactId] = artifact;
        _content[artifact.ArtifactId] = bytes;
        return artifact;
    }

    public Task<AgentArtifact?> GetAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        _artifacts.TryGetValue(artifactId, out AgentArtifact? artifact);
        return Task.FromResult(artifact);
    }

    public Task<Stream> OpenReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        if (!_content.TryGetValue(artifactId, out byte[]? bytes))
        {
            throw new FileNotFoundException($"Artifact '{artifactId}' was not found.", artifactId);
        }

        return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    public Task<IReadOnlyList<AgentArtifact>> QueryAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<AgentArtifact>>(Array.Empty<AgentArtifact>());
        }

        int take = Math.Min(query.Take, 1000);
        IReadOnlyList<AgentArtifact> result = _artifacts.Values
            .Where(artifact => MatchesQuery(artifact, query))
            .OrderByDescending(artifact => artifact.CreatedAtUtc)
            .ThenBy(artifact => artifact.ArtifactId, StringComparer.Ordinal)
            .Take(take)
            .ToArray();

        return Task.FromResult(result);
    }

    private static bool MatchesQuery(AgentArtifact artifact, AgentArtifactQuery query)
    {
        return Matches(artifact.SessionId, query.SessionId) &&
               Matches(artifact.ThreadId, query.ThreadId) &&
               Matches(artifact.AgentId, query.AgentId) &&
               Matches(artifact.Kind, query.Kind) &&
               Matches(artifact.SourceToolId, query.SourceToolId) &&
               (query.FromUtc is null || artifact.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || artifact.CreatedAtUtc <= query.ToUtc);
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
