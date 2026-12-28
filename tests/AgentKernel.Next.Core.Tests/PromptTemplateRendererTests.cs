using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class PromptTemplateRendererTests
{
    [Fact]
    public async Task DefaultTemplateRenderer_ReplacesKernelContextVariables()
    {
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-template",
            "Template Agent",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                ["tenant"] = "tenant-a"
            });
        SessionDescriptor session = new(
            "session-template",
            agent.AgentId,
            DateTimeOffset.Parse("2026-05-06T00:00:00Z"));
        ConversationThread thread = new(
            "thread-template",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.Parse("2026-05-06T00:00:00Z"),
            DateTimeOffset.Parse("2026-05-06T00:01:00Z"));
        SkillDefinition skill = new(
            "skill-template",
            "Template Skill",
            "Render variables.",
            "Agent={agent.name}; Session={session.id}; Thread={thread.id}; Tenant={agent.metadata.tenant}; Missing={missing}");

        string rendered = await DefaultTemplateRenderer.Instance.RenderAsync(
            new PromptTemplateRenderRequest(
                skill.PromptTemplate,
                new PromptTemplateContext(
                    agent,
                    session,
                    thread,
                    skill,
                    Variables: new Dictionary<string, string>
                    {
                        ["custom"] = "value"
                    },
                    CurrentTimeUtc: DateTimeOffset.Parse("2026-05-06T10:00:00Z"))));

        Assert.Equal(
            "Agent=Template Agent; Session=session-template; Thread=thread-template; Tenant=tenant-a; Missing={missing}",
            rendered);
    }

    [Fact]
    public async Task RunAsync_RendersSkillPromptTemplatesBeforeModelRequest()
    {
        CapturingModelClient modelClient = new();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-template",
            "Template Agent",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                ["userName"] = "Ada"
            });

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoOpToolExecutor())
            .WithSkillRegistry(new StaticSkillRegistry(new[]
            {
                new SkillDefinition(
                    "skill-template",
                    "Template Skill",
                    "Render variables.",
                    "Hello {agent.metadata.userName}, agent={agent.name}, session={session.id}, thread={thread.id}.")
            }))
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-template",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                Metadata: new Dictionary<string, string>
                {
                    ["requestKey"] = "request-value"
                }));

        Assert.True(result.IsCompleted);
        SkillDefinition renderedSkill = Assert.Single(modelClient.LastRequest?.Skills ?? Array.Empty<SkillDefinition>());
        MultimodalMessage systemMessage = Assert.Single(
            modelClient.LastRequest?.Messages ?? Array.Empty<MultimodalMessage>(),
            message => message.Role == MessageRole.System && message.Name == "kernel");
        Assert.Contains("Hello Ada", renderedSkill.PromptTemplate);
        Assert.Contains("agent=Template Agent", renderedSkill.PromptTemplate);
        Assert.Contains("session=session-template", renderedSkill.PromptTemplate);
        Assert.DoesNotContain("{agent.metadata.userName}", renderedSkill.PromptTemplate);
        Assert.Contains("Available skills:", systemMessage.GetPrimaryText());
        Assert.Contains("Hello Ada", systemMessage.GetPrimaryText());
    }

    [Fact]
    public async Task WithModelPromptComposer_OverridesDefaultSystemPromptComposition()
    {
        CapturingModelClient modelClient = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoOpToolExecutor())
            .WithModelPromptComposer(new StaticPromptComposer("custom system prompt"))
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-custom-prompt", "Custom Prompt", "Original prompt."),
            new AgentRunRequest(
                "session-custom-prompt",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        Assert.True(result.IsCompleted);
        Assert.Equal("custom system prompt", modelClient.LastRequest?.Messages[0].GetPrimaryText());
        Assert.Equal("kernel", modelClient.LastRequest?.Messages[0].Name);
    }

    private sealed class CapturingModelClient : IModelClient
    {
        public ModelCompletionRequest? LastRequest { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class StaticSkillRegistry : ISkillRegistry
    {
        private readonly IReadOnlyList<SkillDefinition> _skills;

        public StaticSkillRegistry(IReadOnlyList<SkillDefinition> skills)
        {
            _skills = skills;
        }

        public Task<IReadOnlyList<SkillDefinition>> GetSkillsAsync(
            AgentProfile agent,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_skills);
        }
    }

    private sealed class NoOpToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                string.Empty));
        }
    }

    private sealed class StaticPromptComposer : IModelPromptComposer
    {
        private readonly string _prompt;

        public StaticPromptComposer(string prompt)
        {
            _prompt = prompt;
        }

        public Task<MultimodalMessage?> ComposeSystemMessageAsync(
            ModelPromptCompositionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<MultimodalMessage?>(
                MultimodalMessageFactory.Text(MessageRole.System, _prompt, "kernel"));
        }
    }
}
