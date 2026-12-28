using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal static class ExternalInputControlTool
{
    public const string ToolId = "kernel.request_external_input";
    public const string ProtocolErrorCode = "externalInput.protocolError";

    public static ToolDefinition Definition { get; } = new(
        ToolId,
        "Request external input",
        "Pause this run and ask the host for required input that cannot be obtained from current context or available tools. This control tool must be the only tool call in the response.",
        ToolRiskLevel.Low,
        RequiresConfirmation: false,
        ParametersJsonSchema:
            """
            {
              "type": "object",
              "properties": {
                "prompt": {
                  "type": "string",
                  "minLength": 1,
                  "description": "A user-facing explanation of the input required to continue."
                },
                "inputKind": {
                  "type": "string",
                  "enum": ["text", "structured", "file_reference", "multimodal", "any"]
                },
                "description": { "type": "string" },
                "jsonSchema": { "type": ["object", "string", "null"] },
                "allowedMimeTypes": {
                  "type": "array",
                  "items": { "type": "string" }
                },
                "minimumItems": { "type": "integer", "minimum": 0 },
                "maximumItems": { "type": "integer", "minimum": 0 }
              },
              "required": ["prompt"],
              "additionalProperties": false
            }
            """,
        SupportsCancellation: true,
        SideEffectKind: ToolSideEffectKind.None);

    public static bool IsControlCall(ToolCall call)
    {
        return call.ToolId.Equals(ToolId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParse(
        ToolCall call,
        out string prompt,
        out ExternalInputRequirement requirement,
        out string? error)
    {
        prompt = string.Empty;
        requirement = new ExternalInputRequirement(ExternalInputKind.Any);
        error = null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(call.ArgumentsJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("prompt", out JsonElement promptElement) ||
                promptElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(promptElement.GetString()))
            {
                error = "The control tool requires a non-empty 'prompt'.";
                return false;
            }

            prompt = promptElement.GetString()!.Trim();
            ExternalInputKind kind = ParseKind(root);
            string? description = GetOptionalString(root, "description");
            string? jsonSchema = GetOptionalJson(root, "jsonSchema");
            IReadOnlyList<string>? allowedMimeTypes = GetStringArray(root, "allowedMimeTypes");
            int? minimumItems = GetOptionalInt32(root, "minimumItems");
            int? maximumItems = GetOptionalInt32(root, "maximumItems");

            if (minimumItems is < 0 || maximumItems is < 0)
            {
                error = "Item count constraints cannot be negative.";
                return false;
            }

            if (minimumItems is not null &&
                maximumItems is not null &&
                minimumItems > maximumItems)
            {
                error = "'minimumItems' cannot be greater than 'maximumItems'.";
                return false;
            }

            requirement = new ExternalInputRequirement(
                kind,
                description,
                jsonSchema,
                allowedMimeTypes,
                minimumItems,
                maximumItems);
            return true;
        }
        catch (JsonException exception)
        {
            error = $"Arguments are not valid JSON: {exception.Message}";
            return false;
        }
        catch (InvalidOperationException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static ExternalInputKind ParseKind(JsonElement root)
    {
        string? value = GetOptionalString(root, "inputKind");
        return value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "any" => ExternalInputKind.Any,
            "text" => ExternalInputKind.Text,
            "structured" => ExternalInputKind.Structured,
            "file_reference" => ExternalInputKind.FileReference,
            "multimodal" => ExternalInputKind.Multimodal,
            _ => throw new InvalidOperationException(
                $"'inputKind' value '{value}' is not supported.")
        };
    }

    private static string? GetOptionalString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"'{propertyName}' must be a string.");
        }

        return value.GetString();
    }

    private static string? GetOptionalJson(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.GetRawText();
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"'{propertyName}' must be an array.");
        }

        List<string> items = new();
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new InvalidOperationException(
                    $"'{propertyName}' must contain non-empty strings.");
            }

            items.Add(item.GetString()!);
        }

        return items;
    }

    private static int? GetOptionalInt32(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (!value.TryGetInt32(out int result))
        {
            throw new InvalidOperationException($"'{propertyName}' must be an integer.");
        }

        return result;
    }
}
