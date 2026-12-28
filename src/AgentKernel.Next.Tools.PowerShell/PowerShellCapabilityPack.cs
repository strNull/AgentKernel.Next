using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Tools.PowerShell;

public static class PowerShellCapabilityPack
{
    public const string PackId = "agentkernel.desktop.shell";

    public static CapabilityPackDefinition CreateDefault()
    {
        return new CapabilityPackDefinition(
            PackId,
            "Desktop Shell",
            "Generic desktop shell, file system, and process capabilities.",
            CreateCapabilities(),
            PowerShellToolCatalog.CreateDefaultDefinitions(),
            Version: "0.1.0");
    }

    public static IReadOnlyList<CapabilityDefinition> CreateCapabilities()
    {
        return new[]
        {
            new CapabilityDefinition(
                PowerShellCapabilityIds.PowerShell,
                "PowerShell",
                "Run PowerShell commands through the host tool executor.",
                ToolRiskLevel.High),
            new CapabilityDefinition(
                PowerShellCapabilityIds.FileSystem,
                "File System",
                "Read, write, list, and delete file system items through registered tools.",
                ToolRiskLevel.High),
            new CapabilityDefinition(
                PowerShellCapabilityIds.Process,
                "Process",
                "Start local applications or processes through registered tools.",
                ToolRiskLevel.Medium)
        };
    }
}
