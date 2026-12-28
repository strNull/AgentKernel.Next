using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Tools.PowerShell;

namespace AgentKernel.Next.Core.Tests;

public sealed class CapabilityPackTests
{
    [Fact]
    public void PowerShellCapabilityPack_CanBuildCapabilityRegistryAndToolCatalog()
    {
        CapabilityPackDefinition pack = PowerShellCapabilityPack.CreateDefault();
        CapabilityPackValidationResult validation = new CapabilityPackValidator().Validate(pack);

        StaticCapabilityRegistry capabilityRegistry = StaticCapabilityRegistry.FromCapabilityPacks(new[] { pack });
        StaticToolCatalog toolCatalog = StaticToolCatalog.FromCapabilityPacks(new[] { pack });

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Warnings);
        Assert.Equal(PowerShellCapabilityPack.PackId, pack.PackId);
        Assert.Equal("0.1.0", pack.Version);
        Assert.Equal(3, capabilityRegistry.GetCapabilities().Count);
        Assert.True(capabilityRegistry.TryGetDefinition(PowerShellCapabilityIds.FileSystem, out CapabilityDefinition? fileSystemCapability));
        Assert.Equal("File System", fileSystemCapability?.DisplayName);

        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-pack-test",
            "Pack Test",
            "Test agent.");
        IReadOnlyList<ToolDefinition> tools = toolCatalog.GetAvailableTools(agent);

        Assert.Equal(6, tools.Count);
        Assert.True(toolCatalog.TryGetDefinition(PowerShellToolIds.ReadTextFile, out ToolDefinition? readTool));
        Assert.Equal(PowerShellCapabilityIds.FileSystem, readTool?.CapabilityId);
        Assert.Equal(CapabilityPermission.Read, readTool?.RequiredPermission);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_FiltersDisabledPacks()
    {
        CapabilityPackDefinition enabledPack = CreatePack("enabled.pack");
        CapabilityPackDefinition disabledPack = CreatePack("disabled.pack", isEnabled: false);
        StaticCapabilityPackLoader loader = new(new[] { enabledPack, disabledPack });

        CapabilityPackLoadResult result = await loader.LoadAsync();
        StaticCapabilityRegistry capabilityRegistry = StaticCapabilityRegistry.FromCapabilityPacks(result.Packs);
        StaticToolCatalog toolCatalog = StaticToolCatalog.FromCapabilityPacks(result.Packs);

        Assert.Single(result.Packs);
        CapabilityPackDefinition disabled = Assert.Single(result.DisabledPacks ?? Array.Empty<CapabilityPackDefinition>());
        Assert.Equal("disabled.pack", disabled.PackId);
        CapabilityPackDiagnostic disabledDiagnostic = Assert.Single(result.Diagnostics ?? Array.Empty<CapabilityPackDiagnostic>());
        Assert.Equal("pack.disabled", disabledDiagnostic.Code);
        Assert.Equal("disabled.pack", disabledDiagnostic.PackId);
        Assert.Equal(CapabilityPackDiagnosticSeverity.Info, disabledDiagnostic.Severity);
        Assert.Equal("enabled.pack", result.Packs[0].PackId);
        Assert.Single(capabilityRegistry.GetCapabilities());
        Assert.True(toolCatalog.TryGetDefinition("enabled.pack.tool", out _));
        Assert.False(toolCatalog.TryGetDefinition("disabled.pack.tool", out _));
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_ValidatesRequiredDependencies()
    {
        CapabilityPackDefinition dependentPack = CreatePack(
            "dependent.pack",
            dependencies: new[]
            {
                new CapabilityPackDependency("missing.pack")
            });
        StaticCapabilityPackLoader loader = new(new[] { dependentPack });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("requires 'missing.pack'", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_ValidatesMinimumDependencyVersion()
    {
        CapabilityPackDefinition basePack = CreatePack("base.pack", version: "1.0.0");
        CapabilityPackDefinition dependentPack = CreatePack(
            "dependent.pack",
            dependencies: new[]
            {
                new CapabilityPackDependency("base.pack", MinimumVersion: "2.0.0")
            });
        StaticCapabilityPackLoader loader = new(new[] { basePack, dependentPack });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("version '2.0.0' or newer", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_ReportsMissingOptionalDependencies()
    {
        CapabilityPackDefinition pack = CreatePack(
            "optional.dependent.pack",
            dependencies: new[]
            {
                new CapabilityPackDependency("optional.missing.pack", Optional: true)
            });
        StaticCapabilityPackLoader loader = new(new[] { pack });

        CapabilityPackLoadResult result = await loader.LoadAsync();

        Assert.Single(result.Packs);
        Assert.Single(result.Warnings);
        Assert.Contains("optional.missing.pack", result.Warnings[0]);
        CapabilityPackDiagnostic diagnostic = Assert.Single(result.Diagnostics ?? Array.Empty<CapabilityPackDiagnostic>());
        Assert.Equal("pack.dependency.optionalMissing", diagnostic.Code);
        Assert.Equal("optional.dependent.pack", diagnostic.PackId);
        Assert.Equal(CapabilityPackDiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsDuplicatePackIds()
    {
        StaticCapabilityPackLoader loader = new(new[]
        {
            CreatePack("duplicate.pack"),
            CreatePack("DUPLICATE.PACK")
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("Duplicate capability pack id", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsDuplicateCapabilityIdsAcrossPacks()
    {
        StaticCapabilityPackLoader loader = new(new[]
        {
            CreatePack("first.pack", capabilityId: "shared.capability"),
            CreatePack("second.pack", capabilityId: "SHARED.CAPABILITY")
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("Duplicate capability id", exception.Message);
        Assert.Contains("shared.capability", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("first.pack", exception.Message);
        Assert.Contains("second.pack", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsDuplicateToolIdsAcrossPacks()
    {
        StaticCapabilityPackLoader loader = new(new[]
        {
            CreatePack("first.pack", toolId: "shared.tool"),
            CreatePack("second.pack", toolId: "SHARED.TOOL")
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("Duplicate tool id", exception.Message);
        Assert.Contains("shared.tool", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("first.pack", exception.Message);
        Assert.Contains("second.pack", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsToolWithUnknownCapability()
    {
        CapabilityPackDefinition pack = CreatePack(
            "invalid.capability.pack",
            toolCapabilityId: "missing.capability");
        StaticCapabilityPackLoader loader = new(new[] { pack });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("tool.capability.unknown", exception.Message);
        Assert.Contains("missing.capability", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsInvalidToolSchema()
    {
        CapabilityPackDefinition pack = CreatePack(
            "invalid.schema.pack",
            parametersJsonSchema: "{ invalid json");
        StaticCapabilityPackLoader loader = new(new[] { pack });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("tool.schema.invalidJson", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_RejectsInvalidToolSchemaStructure()
    {
        CapabilityPackDefinition pack = CreatePack(
            "invalid.schema.structure.pack",
            parametersJsonSchema:
            """
            {
              "type": "object",
              "required": "command",
              "properties": {
                "command": {
                  "type": "string",
                  "minLength": 12,
                  "maxLength": 4
                },
                "items": {
                  "type": "array",
                  "items": "not-an-object"
                }
              }
            }
            """);
        StaticCapabilityPackLoader loader = new(new[] { pack });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync());

        Assert.Contains("tool.schema.required.invalid", exception.Message);
        Assert.Contains("tool.schema.lengthRange.invalid", exception.Message);
        Assert.Contains("tool.schema.items.invalid", exception.Message);
    }

    [Fact]
    public async Task StaticCapabilityPackLoader_ReportsDestructiveToolWarnings()
    {
        CapabilityPackDefinition pack = CreatePack(
            "destructive.warning.pack",
            isDestructive: true,
            requiresConfirmation: false,
            toolRiskLevel: ToolRiskLevel.Low);
        StaticCapabilityPackLoader loader = new(new[] { pack });

        CapabilityPackLoadResult result = await loader.LoadAsync();

        Assert.Single(result.Packs);
        Assert.Contains(result.Warnings, warning => warning.Contains("is destructive", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Warnings, warning => warning.Contains("does not require confirmation", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            result.Diagnostics ?? Array.Empty<CapabilityPackDiagnostic>(),
            diagnostic => diagnostic.Code == "tool.destructive.lowRisk" &&
                          diagnostic.PackId == "destructive.warning.pack");
        Assert.Contains(
            result.Diagnostics ?? Array.Empty<CapabilityPackDiagnostic>(),
            diagnostic => diagnostic.Code == "tool.destructive.noConfirmation" &&
                          diagnostic.PackId == "destructive.warning.pack");
    }

    private static CapabilityPackDefinition CreatePack(
        string packId,
        string version = "1.0.0",
        IReadOnlyList<CapabilityPackDependency>? dependencies = null,
        bool isEnabled = true,
        string? toolCapabilityId = null,
        string? parametersJsonSchema = null,
        bool isDestructive = false,
        bool requiresConfirmation = false,
        ToolRiskLevel toolRiskLevel = ToolRiskLevel.Low,
        string? capabilityId = null,
        string? toolId = null)
    {
        string resolvedCapabilityId = capabilityId ?? $"{packId}.capability";
        return new CapabilityPackDefinition(
            packId,
            packId,
            "Test pack.",
            new[]
            {
                new CapabilityDefinition(
                    resolvedCapabilityId,
                    $"{packId} capability",
                    "Test capability.",
                    ToolRiskLevel.Low)
            },
            new[]
            {
                new ToolDefinition(
                    toolId ?? $"{packId}.tool",
                    $"{packId} tool",
                    "Test tool.",
                    toolRiskLevel,
                    RequiresConfirmation: requiresConfirmation,
                    ParametersJsonSchema: parametersJsonSchema,
                    CapabilityId: toolCapabilityId ?? resolvedCapabilityId,
                    RequiredPermission: CapabilityPermission.Read,
                    IsDestructive: isDestructive)
            },
            Version: version,
            Dependencies: dependencies,
            IsEnabled: isEnabled);
    }
}
