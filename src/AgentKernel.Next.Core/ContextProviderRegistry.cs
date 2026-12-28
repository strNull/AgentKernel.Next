using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Immutable startup registry for tool-backed context providers.
/// Discovery is deterministic and never invokes provider conversion or tool execution methods.
/// </summary>
public sealed class ContextProviderRegistry : IContextProviderRegistry
{
    private readonly IReadOnlyDictionary<string, IContextProvider> _providers;
    private readonly IReadOnlyList<IContextProvider> _orderedProviders;

    public ContextProviderRegistry(IEnumerable<IContextProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        Dictionary<string, IContextProvider> registry = new(StringComparer.OrdinalIgnoreCase);
        foreach (IContextProvider provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ValidateProvider(provider);

            if (!registry.TryAdd(provider.ProviderId, provider))
            {
                throw new InvalidOperationException(
                    $"A context provider has already been registered for id '{provider.ProviderId}'.");
            }
        }

        _providers = registry;
        _orderedProviders = registry.Values
            .OrderBy(provider => provider.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<IContextProvider> GetProviders()
    {
        return _orderedProviders;
    }

    public IReadOnlyList<IContextProvider> GetProviders(ContextRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.DesiredEvidenceKinds is not { Count: > 0 })
        {
            return _orderedProviders;
        }

        return _orderedProviders
            .Where(provider => provider.SupportedEvidenceKinds.Any(supportedKind =>
                request.DesiredEvidenceKinds.Contains(supportedKind, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }

    public bool TryGetProvider(string providerId, out IContextProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            provider = null;
            return false;
        }

        return _providers.TryGetValue(providerId, out provider);
    }

    private static void ValidateProvider(IContextProvider provider)
    {
        if (string.IsNullOrWhiteSpace(provider.ProviderId))
        {
            throw new ArgumentException("Context provider id is required.", nameof(provider));
        }

        if (provider.SupportedEvidenceKinds is not { Count: > 0 })
        {
            throw new ArgumentException(
                $"Context provider '{provider.ProviderId}' must support at least one evidence kind.",
                nameof(provider));
        }

        if (provider.SupportedEvidenceKinds.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                $"Context provider '{provider.ProviderId}' contains an empty evidence kind.",
                nameof(provider));
        }

        if (provider.SupportedEvidenceKinds
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() != provider.SupportedEvidenceKinds.Count)
        {
            throw new ArgumentException(
                $"Context provider '{provider.ProviderId}' contains duplicate evidence kinds.",
                nameof(provider));
        }
    }
}
