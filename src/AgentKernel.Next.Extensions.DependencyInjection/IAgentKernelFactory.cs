using AgentKernel.Next.Core;
using Kernel = AgentKernel.Next.Core.AgentKernel;

namespace AgentKernel.Next.Extensions.DependencyInjection;

/// <summary>
/// Creates the DI-composed AgentKernel instance.
/// </summary>
public interface IAgentKernelFactory
{
    /// <summary>
    /// Creates or returns the cached AgentKernel instance.
    /// </summary>
    Task<Kernel> CreateAsync(CancellationToken cancellationToken = default);
}
