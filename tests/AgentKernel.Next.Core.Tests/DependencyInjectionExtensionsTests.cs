using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Extensions.DependencyInjection;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Providers.OpenAICompatibleEmbedding;
using Microsoft.Extensions.DependencyInjection;

namespace AgentKernel.Next.Core.Tests;

public sealed class DependencyInjectionExtensionsTests
{
    [Fact]
    public async Task AddAgentKernel_ResolvesFactoryAndBuildsKernel()
    {
        ServiceCollection services = new();
        services.AddSingleton<IModelClient>(new FakeModelClient());
        services.AddInMemoryAgentRuntimeStore();
        services.AddAgentKernel();

        using ServiceProvider provider = services.BuildServiceProvider();

        IAgentKernelFactory factory = provider.GetRequiredService<IAgentKernelFactory>();
        AgentKernel kernel = await factory.CreateAsync();

        Assert.NotNull(kernel);
        Assert.IsType<InMemoryAgentRuntimeStore>(kernel.ConversationStore);
    }

    [Fact]
    public async Task AgentKernelFactory_CreateAsyncReturnsCachedKernelInstance()
    {
        ServiceCollection services = new();
        services.AddSingleton<IModelClient>(new FakeModelClient());
        services.AddInMemoryAgentRuntimeStore();
        services.AddAgentKernel();

        using ServiceProvider provider = services.BuildServiceProvider();
        IAgentKernelFactory factory = provider.GetRequiredService<IAgentKernelFactory>();

        AgentKernel first = await factory.CreateAsync();
        AgentKernel second = await factory.CreateAsync();

        Assert.Same(first, second);
    }

    [Fact]
    public async Task AddAgentKernel_AllowsHostToConfigureBuilder()
    {
        ServiceCollection services = new();
        services.AddSingleton<IModelClient>(new FakeModelClient());
        services.AddInMemoryAgentRuntimeStore();
        services.AddAgentKernel((_, builder) =>
            builder.AddCapabilityPack(
                new CapabilityPackDefinition(
                    "test.pack",
                    "Test Pack",
                    "Test pack.",
                    new[]
                    {
                        new CapabilityDefinition(
                            "test.capability",
                            "Test capability",
                            "Test capability.",
                            ToolRiskLevel.Low),
                    },
                    new[]
                    {
                        new ToolDefinition(
                            "test.tool",
                            "Test tool",
                            "Test tool.",
                            ToolRiskLevel.Low),
                    }),
                new FakeToolExecutor()));

        using ServiceProvider provider = services.BuildServiceProvider();
        AgentKernel kernel = await provider.GetRequiredService<IAgentKernelFactory>().CreateAsync();

        Assert.Contains(kernel.CapabilityPacks, pack => pack.PackId == "test.pack");
        Assert.True(kernel.ToolCatalog.TryGetDefinition("test.tool", out ToolDefinition? tool));
        Assert.NotNull(tool);
    }

    [Fact]
    public async Task AddInMemoryVectorMemoryStore_ComposesVectorMemory()
    {
        ServiceCollection services = new();
        services.AddSingleton<IModelClient>(new FakeModelClient());
        services.AddSingleton<IEmbeddingGenerator>(new FakeEmbeddingGenerator());
        services.AddInMemoryAgentRuntimeStore();
        services.AddInMemoryVectorMemoryStore();
        services.AddAgentKernel();

        using ServiceProvider provider = services.BuildServiceProvider();
        AgentKernel kernel = await provider.GetRequiredService<IAgentKernelFactory>().CreateAsync();

        Assert.IsType<InMemoryVectorMemoryStore>(kernel.VectorMemoryStore);
        Assert.NotNull(kernel.MemoryIngestionPipeline);
    }

    [Fact]
    public void AddOpenAiCompatibleModelClient_RegistersResolvableModelClient()
    {
        ServiceCollection services = new();
        services.AddOpenAiCompatibleModelClient(new OpenAiCompatibleModelOptions(
            new Uri("https://api.example.test/v1/chat/completions"),
            "test-model",
            "test-key"));

        using ServiceProvider provider = services.BuildServiceProvider();

        IModelClient modelClient = provider.GetRequiredService<IModelClient>();
        Assert.IsType<OpenAiCompatibleModelClient>(modelClient);
        Assert.Same(modelClient, provider.GetRequiredService<OpenAiCompatibleModelClient>());
    }

    [Fact]
    public void AddOpenAiCompatibleEmbedding_RegistersResolvableEmbeddingGenerator()
    {
        ServiceCollection services = new();
        services.AddOpenAiCompatibleEmbedding(new OpenAiCompatibleEmbeddingOptions(
            new Uri("https://api.example.test/v1/embeddings"),
            "test-key",
            "test-embedding-model"));

        using ServiceProvider provider = services.BuildServiceProvider();

        IEmbeddingGenerator embeddingGenerator = provider.GetRequiredService<IEmbeddingGenerator>();
        Assert.IsType<OpenAiCompatibleEmbeddingGenerator>(embeddingGenerator);
        Assert.Same(embeddingGenerator, provider.GetRequiredService<OpenAiCompatibleEmbeddingGenerator>());
    }

    private sealed class FakeModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "ok"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class FakeEmbeddingGenerator : IEmbeddingGenerator
    {
        public Task<IReadOnlyList<float>> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<float>>(new[] { 1f, 0f, 0f });
        }
    }

    private sealed class FakeToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                Success: true,
                Output: "ok"));
        }
    }
}
