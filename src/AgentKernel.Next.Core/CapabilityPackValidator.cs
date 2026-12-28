using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public enum CapabilityPackValidationSeverity
{
    Warning = 0,
    Error = 1
}

public sealed record CapabilityPackValidationIssue(
    CapabilityPackValidationSeverity Severity,
    string Code,
    string Message);

public sealed record CapabilityPackValidationResult(
    IReadOnlyList<CapabilityPackValidationIssue> Issues)
{
    public bool IsValid => Issues.All(issue => issue.Severity != CapabilityPackValidationSeverity.Error);

    public IReadOnlyList<CapabilityPackValidationIssue> Errors =>
        Issues.Where(issue => issue.Severity == CapabilityPackValidationSeverity.Error).ToArray();

    public IReadOnlyList<CapabilityPackValidationIssue> Warnings =>
        Issues.Where(issue => issue.Severity == CapabilityPackValidationSeverity.Warning).ToArray();
}

public sealed class CapabilityPackValidator
{
    public CapabilityPackValidationResult Validate(
        CapabilityPackDefinition pack,
        IReadOnlySet<string>? knownCapabilityIds = null)
    {
        ArgumentNullException.ThrowIfNull(pack);

        List<CapabilityPackValidationIssue> issues = new();
        ValidatePackIdentity(pack, issues);
        ValidateCapabilities(pack, issues);
        ValidateTools(pack, knownCapabilityIds, issues);

        return new CapabilityPackValidationResult(issues);
    }

    private static void ValidatePackIdentity(
        CapabilityPackDefinition pack,
        List<CapabilityPackValidationIssue> issues)
    {
        AddErrorIfBlank(issues, pack.PackId, "pack.id.empty", "Capability pack id is required.");
        AddErrorIfBlank(issues, pack.DisplayName, "pack.displayName.empty", $"Capability pack '{pack.PackId}' display name is required.");
        AddErrorIfBlank(issues, pack.Version, "pack.version.empty", $"Capability pack '{pack.PackId}' version is required.");
    }

    private static void ValidateCapabilities(
        CapabilityPackDefinition pack,
        List<CapabilityPackValidationIssue> issues)
    {
        HashSet<string> capabilityIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (CapabilityDefinition capability in pack.Capabilities)
        {
            AddErrorIfBlank(
                issues,
                capability.CapabilityId,
                "capability.id.empty",
                $"Capability pack '{pack.PackId}' contains a capability with an empty id.");

            if (!string.IsNullOrWhiteSpace(capability.CapabilityId) &&
                !capabilityIds.Add(capability.CapabilityId))
            {
                issues.Add(new CapabilityPackValidationIssue(
                    CapabilityPackValidationSeverity.Error,
                    "capability.id.duplicate",
                    $"Capability pack '{pack.PackId}' contains duplicate capability id '{capability.CapabilityId}'."));
            }

            AddErrorIfBlank(
                issues,
                capability.DisplayName,
                "capability.displayName.empty",
                $"Capability '{capability.CapabilityId}' display name is required.");
        }
    }

    private static void ValidateTools(
        CapabilityPackDefinition pack,
        IReadOnlySet<string>? knownCapabilityIds,
        List<CapabilityPackValidationIssue> issues)
    {
        HashSet<string> localCapabilityIds = pack.Capabilities
            .Select(capability => capability.CapabilityId)
            .Where(capabilityId => !string.IsNullOrWhiteSpace(capabilityId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> toolIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (ToolDefinition tool in pack.Tools)
        {
            AddErrorIfBlank(
                issues,
                tool.ToolId,
                "tool.id.empty",
                $"Capability pack '{pack.PackId}' contains a tool with an empty id.");

            if (!string.IsNullOrWhiteSpace(tool.ToolId) && !toolIds.Add(tool.ToolId))
            {
                issues.Add(new CapabilityPackValidationIssue(
                    CapabilityPackValidationSeverity.Error,
                    "tool.id.duplicate",
                    $"Capability pack '{pack.PackId}' contains duplicate tool id '{tool.ToolId}'."));
            }

            AddErrorIfBlank(
                issues,
                tool.DisplayName,
                "tool.displayName.empty",
                $"Tool '{tool.ToolId}' display name is required.");

            ValidateToolCapability(pack, tool, localCapabilityIds, knownCapabilityIds, issues);
            ValidateToolSchema(tool, issues);
            ValidateToolOperationalHints(tool, issues);
        }
    }

    private static void ValidateToolCapability(
        CapabilityPackDefinition pack,
        ToolDefinition tool,
        IReadOnlySet<string> localCapabilityIds,
        IReadOnlySet<string>? knownCapabilityIds,
        List<CapabilityPackValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(tool.CapabilityId))
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Warning,
                "tool.capability.missing",
                $"Tool '{tool.ToolId}' does not declare a capability id."));
            return;
        }

        bool isKnownLocally = localCapabilityIds.Contains(tool.CapabilityId);
        bool isKnownGlobally = knownCapabilityIds?.Contains(tool.CapabilityId) == true;
        if (!isKnownLocally && !isKnownGlobally)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Error,
                "tool.capability.unknown",
                $"Tool '{tool.ToolId}' references unknown capability id '{tool.CapabilityId}' in capability pack '{pack.PackId}'."));
        }
    }

    private static void ValidateToolSchema(
        ToolDefinition tool,
        List<CapabilityPackValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(tool.ParametersJsonSchema))
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(tool.ParametersJsonSchema);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new CapabilityPackValidationIssue(
                    CapabilityPackValidationSeverity.Error,
                    "tool.schema.notObject",
                    $"Tool '{tool.ToolId}' parameter schema must be a JSON object."));
                return;
            }

            if (root.TryGetProperty("type", out JsonElement rootType) &&
                rootType.ValueKind == JsonValueKind.String &&
                !string.Equals(rootType.GetString(), "object", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new CapabilityPackValidationIssue(
                    CapabilityPackValidationSeverity.Error,
                    "tool.schema.rootType.invalid",
                    $"Tool '{tool.ToolId}' parameter schema root type must be 'object'."));
            }

            ValidateJsonSchemaObject(tool, root, "$", issues);
        }
        catch (JsonException ex)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Error,
                "tool.schema.invalidJson",
                $"Tool '{tool.ToolId}' parameter schema is invalid JSON: {ex.Message}"));
        }
    }

    private static void ValidateJsonSchemaObject(
        ToolDefinition tool,
        JsonElement schema,
        string path,
        List<CapabilityPackValidationIssue> issues)
    {
        if (schema.TryGetProperty("type", out JsonElement typeElement))
        {
            ValidateTypeKeyword(tool, typeElement, path, issues);
        }

        if (schema.TryGetProperty("required", out JsonElement requiredElement))
        {
            ValidateRequiredKeyword(tool, requiredElement, path, issues);
        }

        if (schema.TryGetProperty("properties", out JsonElement propertiesElement))
        {
            if (propertiesElement.ValueKind != JsonValueKind.Object)
            {
                AddSchemaError(tool, issues, "tool.schema.properties.invalid", path, "'properties' must be a JSON object.");
            }
            else
            {
                foreach (JsonProperty property in propertiesElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        AddSchemaError(tool, issues, "tool.schema.property.invalid", $"{path}.properties.{property.Name}", "Property schema must be a JSON object.");
                        continue;
                    }

                    ValidateJsonSchemaObject(tool, property.Value, $"{path}.properties.{property.Name}", issues);
                }
            }
        }

        if (schema.TryGetProperty("items", out JsonElement itemsElement))
        {
            if (itemsElement.ValueKind != JsonValueKind.Object)
            {
                AddSchemaError(tool, issues, "tool.schema.items.invalid", path, "'items' must be a JSON object.");
            }
            else
            {
                ValidateJsonSchemaObject(tool, itemsElement, $"{path}.items", issues);
            }
        }

        if (schema.TryGetProperty("additionalProperties", out JsonElement additionalPropertiesElement) &&
            additionalPropertiesElement.ValueKind is not JsonValueKind.True and not JsonValueKind.False and not JsonValueKind.Object)
        {
            AddSchemaError(tool, issues, "tool.schema.additionalProperties.invalid", path, "'additionalProperties' must be a boolean or JSON object.");
        }

        ValidateEnumKeyword(tool, schema, path, issues);
        ValidateIntegerKeyword(tool, schema, path, "minLength", "tool.schema.minLength.invalid", issues);
        ValidateIntegerKeyword(tool, schema, path, "maxLength", "tool.schema.maxLength.invalid", issues);
        ValidateIntegerKeyword(tool, schema, path, "minItems", "tool.schema.minItems.invalid", issues);
        ValidateIntegerKeyword(tool, schema, path, "maxItems", "tool.schema.maxItems.invalid", issues);
        ValidateNumberKeyword(tool, schema, path, "minimum", "tool.schema.minimum.invalid", issues);
        ValidateNumberKeyword(tool, schema, path, "maximum", "tool.schema.maximum.invalid", issues);
        ValidateRangePair(tool, schema, path, "minLength", "maxLength", "tool.schema.lengthRange.invalid", issues);
        ValidateRangePair(tool, schema, path, "minItems", "maxItems", "tool.schema.itemsRange.invalid", issues);
        ValidateRangePair(tool, schema, path, "minimum", "maximum", "tool.schema.numberRange.invalid", issues);
    }

    private static void ValidateTypeKeyword(
        ToolDefinition tool,
        JsonElement typeElement,
        string path,
        List<CapabilityPackValidationIssue> issues)
    {
        if (typeElement.ValueKind == JsonValueKind.String)
        {
            return;
        }

        if (typeElement.ValueKind == JsonValueKind.Array &&
            typeElement.EnumerateArray().All(type => type.ValueKind == JsonValueKind.String))
        {
            return;
        }

        AddSchemaError(tool, issues, "tool.schema.type.invalid", path, "'type' must be a string or an array of strings.");
    }

    private static void ValidateRequiredKeyword(
        ToolDefinition tool,
        JsonElement requiredElement,
        string path,
        List<CapabilityPackValidationIssue> issues)
    {
        if (requiredElement.ValueKind != JsonValueKind.Array)
        {
            AddSchemaError(tool, issues, "tool.schema.required.invalid", path, "'required' must be an array of strings.");
            return;
        }

        foreach (JsonElement requiredName in requiredElement.EnumerateArray())
        {
            if (requiredName.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(requiredName.GetString()))
            {
                AddSchemaError(tool, issues, "tool.schema.required.invalid", path, "'required' must contain only non-empty strings.");
                return;
            }
        }
    }

    private static void ValidateEnumKeyword(
        ToolDefinition tool,
        JsonElement schema,
        string path,
        List<CapabilityPackValidationIssue> issues)
    {
        if (schema.TryGetProperty("enum", out JsonElement enumElement) &&
            enumElement.ValueKind != JsonValueKind.Array)
        {
            AddSchemaError(tool, issues, "tool.schema.enum.invalid", path, "'enum' must be an array.");
        }
    }

    private static void ValidateIntegerKeyword(
        ToolDefinition tool,
        JsonElement schema,
        string path,
        string keyword,
        string code,
        List<CapabilityPackValidationIssue> issues)
    {
        if (schema.TryGetProperty(keyword, out JsonElement element) &&
            (!element.TryGetInt32(out int value) || value < 0))
        {
            AddSchemaError(tool, issues, code, path, $"'{keyword}' must be a non-negative integer.");
        }
    }

    private static void ValidateNumberKeyword(
        ToolDefinition tool,
        JsonElement schema,
        string path,
        string keyword,
        string code,
        List<CapabilityPackValidationIssue> issues)
    {
        if (schema.TryGetProperty(keyword, out JsonElement element) &&
            !element.TryGetDouble(out _))
        {
            AddSchemaError(tool, issues, code, path, $"'{keyword}' must be a number.");
        }
    }

    private static void ValidateRangePair(
        ToolDefinition tool,
        JsonElement schema,
        string path,
        string minimumKeyword,
        string maximumKeyword,
        string code,
        List<CapabilityPackValidationIssue> issues)
    {
        if (schema.TryGetProperty(minimumKeyword, out JsonElement minimumElement) &&
            schema.TryGetProperty(maximumKeyword, out JsonElement maximumElement) &&
            minimumElement.TryGetDouble(out double minimum) &&
            maximumElement.TryGetDouble(out double maximum) &&
            minimum > maximum)
        {
            AddSchemaError(tool, issues, code, path, $"'{minimumKeyword}' must be less than or equal to '{maximumKeyword}'.");
        }
    }

    private static void AddSchemaError(
        ToolDefinition tool,
        List<CapabilityPackValidationIssue> issues,
        string code,
        string path,
        string message)
    {
        issues.Add(new CapabilityPackValidationIssue(
            CapabilityPackValidationSeverity.Error,
            code,
            $"Tool '{tool.ToolId}' parameter schema at '{path}' is invalid: {message}"));
    }

    private static void ValidateToolOperationalHints(
        ToolDefinition tool,
        List<CapabilityPackValidationIssue> issues)
    {
        if (tool.DefaultTimeoutSeconds is <= 0)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Error,
                "tool.timeout.invalid",
                $"Tool '{tool.ToolId}' default timeout must be greater than zero."));
        }

        if (tool.MaxOutputChars is <= 0)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Error,
                "tool.outputLimit.invalid",
                $"Tool '{tool.ToolId}' max output chars must be greater than zero."));
        }

        if (tool.IsDestructive && tool.RiskLevel < ToolRiskLevel.High)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Warning,
                "tool.destructive.lowRisk",
                $"Tool '{tool.ToolId}' is destructive but is not marked high or critical risk."));
        }

        if (tool.IsDestructive && !tool.RequiresConfirmation)
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Warning,
                "tool.destructive.noConfirmation",
                $"Tool '{tool.ToolId}' is destructive but does not require confirmation by default."));
        }
    }

    private static void AddErrorIfBlank(
        List<CapabilityPackValidationIssue> issues,
        string? value,
        string code,
        string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            issues.Add(new CapabilityPackValidationIssue(
                CapabilityPackValidationSeverity.Error,
                code,
                message));
        }
    }
}
