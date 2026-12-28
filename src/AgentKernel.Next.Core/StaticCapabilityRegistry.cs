using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Static capability registry for hosts that register capabilities at startup.
/// </summary>
public sealed class StaticCapabilityRegistry : ICapabilityRegistry
{
    private readonly IReadOnlyDictionary<string, CapabilityDefinition> _definitions;

    public StaticCapabilityRegistry(IEnumerable<CapabilityDefinition> definitions)
    {
        _definitions = definitions.ToDictionary(
            definition => definition.CapabilityId,
            definition => definition,
            StringComparer.OrdinalIgnoreCase);
    }

    public static StaticCapabilityRegistry FromCapabilityPacks(
        IEnumerable<CapabilityPackDefinition> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        return new StaticCapabilityRegistry(
            packs
                .Where(pack => pack.IsEnabled)
                .SelectMany(pack => pack.Capabilities));
    }

    public IReadOnlyList<CapabilityDefinition> GetCapabilities()
    {
        return _definitions.Values.ToArray();
    }

    public bool TryGetDefinition(string capabilityId, out CapabilityDefinition? definition)
    {
        return _definitions.TryGetValue(capabilityId, out definition);
    }
}
