using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Loads a fixed set of capability packs registered by the host at startup.
/// </summary>
public sealed class StaticCapabilityPackLoader : ICapabilityPackLoader
{
    private readonly CapabilityPackValidator _validator;
    private readonly IReadOnlyList<CapabilityPackDefinition> _packs;

    public StaticCapabilityPackLoader(
        IEnumerable<CapabilityPackDefinition> packs,
        CapabilityPackValidator? validator = null)
    {
        ArgumentNullException.ThrowIfNull(packs);
        _packs = packs.ToArray();
        _validator = validator ?? new CapabilityPackValidator();
    }

    public Task<CapabilityPackLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Dictionary<string, CapabilityPackDefinition> allPacks = BuildUniquePackMap(_packs);
        CapabilityPackDefinition[] enabledPacks = _packs
            .Where(pack => pack.IsEnabled)
            .ToArray();
        CapabilityPackDefinition[] disabledPacks = _packs
            .Where(pack => !pack.IsEnabled)
            .ToArray();
        Dictionary<string, CapabilityPackDefinition> enabledPackMap = BuildUniquePackMap(enabledPacks);
        ValidateGlobalCapabilityIds(enabledPacks);
        ValidateGlobalToolIds(enabledPacks);
        HashSet<string> knownCapabilityIds = enabledPacks
            .SelectMany(pack => pack.Capabilities)
            .Select(capability => capability.CapabilityId)
            .Where(capabilityId => !string.IsNullOrWhiteSpace(capabilityId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<CapabilityPackDiagnostic> diagnostics = disabledPacks
            .Select(pack => new CapabilityPackDiagnostic(
                "pack.disabled",
                $"Capability pack '{pack.PackId}' is disabled and was not loaded.",
                CapabilityPackDiagnosticSeverity.Info,
                PackId: pack.PackId))
            .ToList();
        foreach (CapabilityPackDefinition pack in enabledPacks)
        {
            CapabilityPackValidationResult validation = _validator.Validate(pack, knownCapabilityIds);
            if (!validation.IsValid)
            {
                string errors = string.Join(
                    "; ",
                    validation.Errors.Select(error => $"{error.Code}: {error.Message}"));
                throw new InvalidOperationException(
                    $"Capability pack '{pack.PackId}' is invalid: {errors}");
            }

            diagnostics.AddRange(validation.Warnings.Select(warning => new CapabilityPackDiagnostic(
                warning.Code,
                warning.Message,
                CapabilityPackDiagnosticSeverity.Warning,
                PackId: pack.PackId)));

            foreach (CapabilityPackDependency dependency in pack.Dependencies ?? Array.Empty<CapabilityPackDependency>())
            {
                if (!enabledPackMap.TryGetValue(dependency.PackId, out CapabilityPackDefinition? dependencyPack))
                {
                    if (dependency.Optional)
                    {
                        diagnostics.Add(new CapabilityPackDiagnostic(
                            "pack.dependency.optionalMissing",
                            $"Optional capability pack dependency '{dependency.PackId}' for '{pack.PackId}' was not loaded.",
                            CapabilityPackDiagnosticSeverity.Warning,
                            PackId: pack.PackId,
                            Metadata: new Dictionary<string, string>
                            {
                                [CapabilityPackMetadataKeys.DependencyPackId] = dependency.PackId
                            }));
                        continue;
                    }

                    string disabledSuffix = allPacks.ContainsKey(dependency.PackId) ? " because it is disabled" : string.Empty;
                    throw new InvalidOperationException(
                        $"Capability pack '{pack.PackId}' requires '{dependency.PackId}'{disabledSuffix}.");
                }

                if (!IsMinimumVersionSatisfied(dependencyPack.Version, dependency.MinimumVersion))
                {
                    throw new InvalidOperationException(
                        $"Capability pack '{pack.PackId}' requires '{dependency.PackId}' version '{dependency.MinimumVersion}' or newer, but '{dependencyPack.Version}' was loaded.");
                }
            }
        }

        string[] warnings = diagnostics
            .Where(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Warning)
            .Select(diagnostic => diagnostic.Message)
            .ToArray();

        return Task.FromResult(new CapabilityPackLoadResult(enabledPacks, warnings, diagnostics, disabledPacks));
    }

    private static Dictionary<string, CapabilityPackDefinition> BuildUniquePackMap(
        IEnumerable<CapabilityPackDefinition> packs)
    {
        Dictionary<string, CapabilityPackDefinition> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (CapabilityPackDefinition pack in packs)
        {
            if (!map.TryAdd(pack.PackId, pack))
            {
                throw new InvalidOperationException(
                    $"Duplicate capability pack id '{pack.PackId}'.");
            }
        }

        return map;
    }

    private static void ValidateGlobalCapabilityIds(IEnumerable<CapabilityPackDefinition> packs)
    {
        Dictionary<string, string> ownerByCapabilityId = new(StringComparer.OrdinalIgnoreCase);
        foreach (CapabilityPackDefinition pack in packs)
        {
            foreach (CapabilityDefinition capability in pack.Capabilities)
            {
                if (string.IsNullOrWhiteSpace(capability.CapabilityId))
                {
                    continue;
                }

                if (ownerByCapabilityId.TryGetValue(capability.CapabilityId, out string? ownerPackId))
                {
                    throw new InvalidOperationException(
                        $"Duplicate capability id '{capability.CapabilityId}' declared by capability packs '{ownerPackId}' and '{pack.PackId}'.");
                }

                ownerByCapabilityId[capability.CapabilityId] = pack.PackId;
            }
        }
    }

    private static void ValidateGlobalToolIds(IEnumerable<CapabilityPackDefinition> packs)
    {
        Dictionary<string, string> ownerByToolId = new(StringComparer.OrdinalIgnoreCase);
        foreach (CapabilityPackDefinition pack in packs)
        {
            foreach (ToolDefinition tool in pack.Tools)
            {
                if (string.IsNullOrWhiteSpace(tool.ToolId))
                {
                    continue;
                }

                if (ownerByToolId.TryGetValue(tool.ToolId, out string? ownerPackId))
                {
                    throw new InvalidOperationException(
                        $"Duplicate tool id '{tool.ToolId}' declared by capability packs '{ownerPackId}' and '{pack.PackId}'.");
                }

                ownerByToolId[tool.ToolId] = pack.PackId;
            }
        }
    }

    private static bool IsMinimumVersionSatisfied(string actualVersion, string? minimumVersion)
    {
        if (string.IsNullOrWhiteSpace(minimumVersion))
        {
            return true;
        }

        if (Version.TryParse(actualVersion, out Version? actual)
            && Version.TryParse(minimumVersion, out Version? minimum))
        {
            return actual >= minimum;
        }

        return string.Equals(actualVersion, minimumVersion, StringComparison.OrdinalIgnoreCase);
    }
}
