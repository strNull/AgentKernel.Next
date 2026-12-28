using AgentKernel.Next.Core;

namespace AgentKernel.Next.Extensions.DependencyInjection;

internal sealed class AgentKernelBuilderConfiguration
{
    public AgentKernelBuilderConfiguration(
        Action<IServiceProvider, AgentKernelBuilder>? configureBuilder)
    {
        ConfigureBuilder = configureBuilder;
    }

    public Action<IServiceProvider, AgentKernelBuilder>? ConfigureBuilder { get; }
}
