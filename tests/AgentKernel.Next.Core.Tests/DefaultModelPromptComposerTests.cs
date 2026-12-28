using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class DefaultModelPromptComposerTests
{
    [Fact]
    public async Task ComposeSystemMessageAsync_DescribesIndependentMultiToolCalls()
    {
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-prompt-multi-tool",
            "Prompt Multi Tool",
            "Test agent.");
        SessionDescriptor session = new(
            "session-prompt-multi-tool",
            agent.AgentId,
            DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-prompt-multi-tool",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        MultimodalMessage? systemMessage =
            await DefaultModelPromptComposer.Instance.ComposeSystemMessageAsync(
                new ModelPromptCompositionRequest(
                    agent,
                    session,
                    thread,
                    Array.Empty<SkillDefinition>()));

        string prompt = Assert.IsType<MultimodalMessage>(systemMessage).GetPrimaryText();
        Assert.DoesNotContain("exactly one", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("one or more", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("independent tool calls", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("later response", prompt, StringComparison.OrdinalIgnoreCase);
    }
}
