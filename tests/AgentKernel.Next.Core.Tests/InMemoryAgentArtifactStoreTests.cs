using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class InMemoryAgentArtifactStoreTests
{
    [Fact]
    public async Task Store_SavesReadsAndQueriesArtifacts()
    {
        InMemoryAgentArtifactStore store = new();

        AgentArtifact artifact = await store.SaveAsync(
            new AgentArtifactWriteRequest(
                "image",
                "screenshot.png",
                "image/png",
                SessionId: "session-a",
                ThreadId: "thread-a",
                AgentId: "agent-a",
                SourceToolId: "screen.capture"),
            new MemoryStream(new byte[] { 9, 8, 7 }));

        AgentArtifact? restored = await store.GetAsync(artifact.ArtifactId);
        IReadOnlyList<AgentArtifact> queried = await store.QueryAsync(
            new AgentArtifactQuery(ThreadId: "thread-a", Kind: "image"));
        await using Stream content = await store.OpenReadAsync(artifact.ArtifactId);
        using MemoryStream buffer = new();
        await content.CopyToAsync(buffer);

        Assert.Equal(artifact.ArtifactId, restored?.ArtifactId);
        AgentArtifact queriedArtifact = Assert.Single(queried);
        Assert.Equal(artifact.ArtifactId, queriedArtifact.ArtifactId);
        Assert.Equal(new byte[] { 9, 8, 7 }, buffer.ToArray());
        Assert.Equal("artifact://" + artifact.ArtifactId, artifact.ToRef().Uri);

        ToolResult toolResult = new(
            "call-a",
            "screen.capture",
            true,
            "Captured screenshot.",
            Artifacts: new[]
            {
                new ToolExecutionArtifact(
                    artifact.ArtifactId,
                    artifact.Kind,
                    artifact.Uri,
                    artifact.DisplayName,
                    artifact.MimeType,
                    artifact.SizeBytes,
                    ArtifactRef: artifact.ToRef())
            });
        MultimodalMessage toolMessage = MultimodalMessageFactory.ToolResult(toolResult);
        ArtifactMessagePart artifactPart = Assert.IsType<ArtifactMessagePart>(toolMessage.Parts[1]);
        Assert.Equal(artifact.ArtifactId, artifactPart.Artifact.ArtifactId);
    }
}
