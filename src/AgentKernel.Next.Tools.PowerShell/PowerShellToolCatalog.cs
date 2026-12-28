using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Tools.PowerShell;

public sealed class PowerShellToolCatalog : IToolCatalog
{
    private readonly IReadOnlyDictionary<string, ToolDefinition> _definitions;

    public PowerShellToolCatalog()
        : this(PowerShellCapabilityPack.CreateDefault().Tools)
    {
    }

    public PowerShellToolCatalog(IEnumerable<ToolDefinition> definitions)
    {
        _definitions = definitions.ToDictionary(
            definition => definition.ToolId,
            definition => definition,
            StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ToolDefinition> GetAvailableTools(AgentProfile agent)
    {
        if (agent.AllowedToolIds is null || agent.AllowedToolIds.Count == 0)
        {
            return _definitions.Values.ToArray();
        }

        return agent.AllowedToolIds
            .Select(toolId => _definitions.TryGetValue(toolId, out ToolDefinition? definition) ? definition : null)
            .Where(definition => definition is not null)
            .Cast<ToolDefinition>()
            .ToArray();
    }

    public bool TryGetDefinition(string toolId, out ToolDefinition? definition)
    {
        return _definitions.TryGetValue(toolId, out definition);
    }

    public static IReadOnlyList<ToolDefinition> CreateDefaultDefinitions()
    {
        string executePowerShellSchema = $$"""
            {
              "type": "object",
              "required": ["command"],
              "additionalProperties": false,
              "properties": {
                "command": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": {{PowerShellExecutionLimits.MaximumCommandLength}}
                },
                "workingDirectory": { "type": "string" },
                "timeoutSeconds": {
                  "type": "integer",
                  "minimum": {{PowerShellExecutionLimits.MinimumTimeoutSeconds}},
                  "maximum": {{PowerShellExecutionLimits.MaximumTimeoutSeconds}}
                },
                "maxOutputChars": {
                  "type": "integer",
                  "minimum": {{PowerShellExecutionLimits.MinimumOutputChars}},
                  "maximum": {{PowerShellExecutionLimits.MaximumOutputChars}}
                }
              }
            }
            """;

        return new[]
        {
            new ToolDefinition(
                PowerShellToolIds.ExecutePowerShell,
                "Execute PowerShell",
                "Run a PowerShell command. Arguments: command, workingDirectory, timeoutSeconds, maxOutputChars.",
                ToolRiskLevel.High,
                RequiresConfirmation: true,
                ParametersJsonSchema: executePowerShellSchema,
                CapabilityId: PowerShellCapabilityIds.PowerShell,
                RequiredPermission: CapabilityPermission.Execute,
                DefaultTimeoutSeconds: PowerShellExecutionLimits.DefaultTimeoutSeconds,
                MaxOutputChars: PowerShellExecutionLimits.DefaultMaxOutputChars,
                SideEffectKind: ToolSideEffectKind.Execute),
            new ToolDefinition(
                PowerShellToolIds.ListFileSystem,
                "List File System",
                "List files and directories under a path. Arguments: path.",
                ToolRiskLevel.Low,
                ParametersJsonSchema: """
                {
                  "type": "object",
                  "required": ["path"],
                  "additionalProperties": false,
                  "properties": {
                    "path": { "type": "string" }
                  }
                }
                """,
                CapabilityId: PowerShellCapabilityIds.FileSystem,
                RequiredPermission: CapabilityPermission.Read,
                MaxOutputChars: 12000,
                SideEffectKind: ToolSideEffectKind.Read),
            new ToolDefinition(
                PowerShellToolIds.ReadTextFile,
                "Read Text File",
                "Read text from a file. Arguments: path, maxChars.",
                ToolRiskLevel.Medium,
                ParametersJsonSchema: """
                {
                  "type": "object",
                  "required": ["path"],
                  "additionalProperties": false,
                  "properties": {
                    "path": { "type": "string" },
                    "maxChars": { "type": "integer" }
                  }
                }
                """,
                CapabilityId: PowerShellCapabilityIds.FileSystem,
                RequiredPermission: CapabilityPermission.Read,
                MaxOutputChars: 12000,
                SideEffectKind: ToolSideEffectKind.Read),
            new ToolDefinition(
                PowerShellToolIds.WriteTextFile,
                "Write Text File",
                "Write text to a file. Arguments: path, content, overwrite.",
                ToolRiskLevel.High,
                RequiresConfirmation: true,
                ParametersJsonSchema: """
                {
                  "type": "object",
                  "required": ["path", "content"],
                  "additionalProperties": false,
                  "properties": {
                    "path": { "type": "string" },
                    "content": { "type": "string" },
                    "overwrite": { "type": "boolean" }
                  }
                }
                """,
                CapabilityId: PowerShellCapabilityIds.FileSystem,
                RequiredPermission: CapabilityPermission.Modify,
                SideEffectKind: ToolSideEffectKind.Modify),
            new ToolDefinition(
                PowerShellToolIds.DeleteFileSystemItem,
                "Delete File System Item",
                "Delete a file or directory. Arguments: path, recursive.",
                ToolRiskLevel.High,
                RequiresConfirmation: true,
                ParametersJsonSchema: """
                {
                  "type": "object",
                  "required": ["path"],
                  "additionalProperties": false,
                  "properties": {
                    "path": { "type": "string" },
                    "recursive": { "type": "boolean" }
                  }
                }
                """,
                CapabilityId: PowerShellCapabilityIds.FileSystem,
                RequiredPermission: CapabilityPermission.Modify,
                SideEffectKind: ToolSideEffectKind.Modify,
                IsDestructive: true),
            new ToolDefinition(
                PowerShellToolIds.StartProcess,
                "Start Process",
                "Start an application or process. Arguments: fileName, arguments, workingDirectory.",
                ToolRiskLevel.Medium,
                ParametersJsonSchema: """
                {
                  "type": "object",
                  "required": ["fileName"],
                  "additionalProperties": false,
                  "properties": {
                    "fileName": { "type": "string" },
                    "arguments": { "type": "string" },
                    "workingDirectory": { "type": "string" }
                  }
                }
                """,
                CapabilityId: PowerShellCapabilityIds.Process,
                RequiredPermission: CapabilityPermission.Execute,
                SideEffectKind: ToolSideEffectKind.Execute)
        };
    }
}
