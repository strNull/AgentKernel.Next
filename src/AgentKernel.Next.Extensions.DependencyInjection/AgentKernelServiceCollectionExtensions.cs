using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Providers.OpenAICompatibleEmbedding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Extensions.DependencyInjection;

/// <summary>
/// IServiceCollection extensions for AgentKernel.Next.
/// </summary>
public static class AgentKernelServiceCollectionExtensions
{
    public static IServiceCollection AddAgentKernel(
        this IServiceCollection services,
        Action<IServiceProvider, AgentKernelBuilder>? configureBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<AgentKernelBuilderConfiguration>();
        services.AddSingleton(new AgentKernelBuilderConfiguration(configureBuilder));
        services.TryAddSingleton<IAgentKernelFactory, DefaultAgentKernelFactory>();
        return services;
    }

    public static IServiceCollection AddInMemoryAgentRuntimeStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<InMemoryAgentRuntimeStore>();
        services.TryAddSingleton<IAgentRuntimeStore>(provider =>
            provider.GetRequiredService<InMemoryAgentRuntimeStore>());
        return services;
    }

    public static IServiceCollection AddInMemoryVectorMemoryStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<InMemoryVectorMemoryStore>();
        services.TryAddSingleton<IVectorMemoryStore>(provider =>
            provider.GetRequiredService<InMemoryVectorMemoryStore>());
        return services;
    }

    public static IServiceCollection AddOpenAiCompatibleModelClient(
        this IServiceCollection services,
        OpenAiCompatibleModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton<OpenAiCompatibleModelClient>(provider =>
            new OpenAiCompatibleModelClient(
                provider.GetRequiredService<OpenAiCompatibleModelOptions>(),
                logger: provider.GetService<ILogger<OpenAiCompatibleModelClient>>()));
        services.TryAddSingleton<IModelClient>(provider =>
            provider.GetRequiredService<OpenAiCompatibleModelClient>());
        return services;
    }

    public static IServiceCollection AddOpenAiCompatibleEmbedding(
        this IServiceCollection services,
        OpenAiCompatibleEmbeddingOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton<OpenAiCompatibleEmbeddingGenerator>(provider =>
            new OpenAiCompatibleEmbeddingGenerator(
                provider.GetRequiredService<OpenAiCompatibleEmbeddingOptions>(),
                logger: provider.GetService<ILogger<OpenAiCompatibleEmbeddingGenerator>>()));
        services.TryAddSingleton<IEmbeddingGenerator>(provider =>
            provider.GetRequiredService<OpenAiCompatibleEmbeddingGenerator>());
        return services;
    }
}
