using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed class DefaultToolArgumentValidator : IToolArgumentValidator
{
    public static readonly DefaultToolArgumentValidator Instance = new();

    public ToolArgumentValidationResult Validate(ToolDefinition definition, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(call);

        return ValidateJson(definition.ParametersJsonSchema, call.ArgumentsJson);
    }

    // Pure schema validation shared with non-tool decision carriers. No synthetic call identity.
    internal static ToolArgumentValidationResult ValidateJson(string? parametersJsonSchema, string argumentsJson)
    {

        JsonDocument argumentsDocument;
        try
        {
            argumentsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException ex)
        {
            return ToolArgumentValidationResult.Invalid($"Arguments must be valid JSON: {ex.Message}");
        }

        using (argumentsDocument)
        {
            JsonElement arguments = argumentsDocument.RootElement;
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return ToolArgumentValidationResult.Invalid("Arguments must be a JSON object.");
            }

            if (string.IsNullOrWhiteSpace(parametersJsonSchema))
            {
                return ToolArgumentValidationResult.Valid();
            }

            JsonDocument schemaDocument;
            try
            {
                schemaDocument = JsonDocument.Parse(parametersJsonSchema);
            }
            catch (JsonException ex)
            {
                return ToolArgumentValidationResult.Invalid($"Tool parameter schema is invalid JSON: {ex.Message}");
            }

            using (schemaDocument)
            {
                JsonElement schema = schemaDocument.RootElement;
                if (schema.ValueKind != JsonValueKind.Object)
                {
                    return ToolArgumentValidationResult.Invalid("Tool parameter schema must be a JSON object.");
                }

                ValidationFailure? failure = ValidateRequiredProperties(schema, arguments)
                    ?? ValidatePropertyTypes(schema, arguments)
                    ?? ValidatePropertyConstraints(schema, arguments)
                    ?? ValidateNestedSchemas(schema, arguments)
                    ?? ValidateAdditionalProperties(schema, arguments);

                return failure is null
                    ? ToolArgumentValidationResult.Valid()
                    : ToolArgumentValidationResult.Invalid(
                        failure.Error,
                        metadata: failure.ToMetadata());
            }
        }
    }

    private static ValidationFailure? ValidateRequiredProperties(
        JsonElement schema,
        JsonElement arguments,
        string? pathPrefix = null)
    {
        if (!schema.TryGetProperty("required", out JsonElement requiredElement) ||
            requiredElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement requiredName in requiredElement.EnumerateArray())
        {
            string? propertyName = requiredName.GetString();
            if (!string.IsNullOrWhiteSpace(propertyName) &&
                !arguments.TryGetProperty(propertyName, out _))
            {
                string argumentPath = BuildArgumentPath(pathPrefix, propertyName);
                return new ValidationFailure(
                    $"Missing required argument '{argumentPath}'.",
                    argumentPath);
            }
        }

        return null;
    }

    private static ValidationFailure? ValidatePropertyTypes(
        JsonElement schema,
        JsonElement arguments,
        string? pathPrefix = null)
    {
        if (!schema.TryGetProperty("properties", out JsonElement propertiesElement) ||
            propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty schemaProperty in propertiesElement.EnumerateObject())
        {
            if (!arguments.TryGetProperty(schemaProperty.Name, out JsonElement value) ||
                !schemaProperty.Value.TryGetProperty("type", out JsonElement typeElement))
            {
                continue;
            }

            if (!MatchesType(value, typeElement))
            {
                string argumentPath = BuildArgumentPath(pathPrefix, schemaProperty.Name);
                return new ValidationFailure(
                    $"Argument '{argumentPath}' has the wrong type.",
                    argumentPath);
            }
        }

        return null;
    }

    private static ValidationFailure? ValidatePropertyConstraints(
        JsonElement schema,
        JsonElement arguments,
        string? pathPrefix = null)
    {
        if (!schema.TryGetProperty("properties", out JsonElement propertiesElement) ||
            propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty schemaProperty in propertiesElement.EnumerateObject())
        {
            if (!arguments.TryGetProperty(schemaProperty.Name, out JsonElement value))
            {
                continue;
            }

            string argumentPath = BuildArgumentPath(pathPrefix, schemaProperty.Name);
            ValidationFailure? failure = ValidateEnum(argumentPath, schemaProperty.Value, value)
                ?? ValidateStringLength(argumentPath, schemaProperty.Value, value)
                ?? ValidateNumberRange(argumentPath, schemaProperty.Value, value)
                ?? ValidateArrayLength(argumentPath, schemaProperty.Value, value);
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private static ValidationFailure? ValidateEnum(
        string propertyName,
        JsonElement schema,
        JsonElement value)
    {
        if (!schema.TryGetProperty("enum", out JsonElement enumElement) ||
            enumElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement candidate in enumElement.EnumerateArray())
        {
            if (JsonElementEquals(value, candidate))
            {
                return null;
            }
        }

        return new ValidationFailure(
            $"Argument '{propertyName}' must be one of the allowed enum values.",
            propertyName);
    }

    private static ValidationFailure? ValidateStringLength(
        string propertyName,
        JsonElement schema,
        JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        int length = value.GetString()?.Length ?? 0;
        if (schema.TryGetProperty("minLength", out JsonElement minLengthElement) &&
            minLengthElement.TryGetInt32(out int minLength) &&
            length < minLength)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must be at least {minLength} characters.",
                propertyName);
        }

        if (schema.TryGetProperty("maxLength", out JsonElement maxLengthElement) &&
            maxLengthElement.TryGetInt32(out int maxLength) &&
            length > maxLength)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must be at most {maxLength} characters.",
                propertyName);
        }

        return null;
    }

    private static ValidationFailure? ValidateNumberRange(
        string propertyName,
        JsonElement schema,
        JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out double number))
        {
            return null;
        }

        if (schema.TryGetProperty("minimum", out JsonElement minimumElement) &&
            minimumElement.TryGetDouble(out double minimum) &&
            number < minimum)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must be greater than or equal to {minimum}.",
                propertyName);
        }

        if (schema.TryGetProperty("maximum", out JsonElement maximumElement) &&
            maximumElement.TryGetDouble(out double maximum) &&
            number > maximum)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must be less than or equal to {maximum}.",
                propertyName);
        }

        return null;
    }

    private static ValidationFailure? ValidateArrayLength(
        string propertyName,
        JsonElement schema,
        JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int length = value.GetArrayLength();
        if (schema.TryGetProperty("minItems", out JsonElement minItemsElement) &&
            minItemsElement.TryGetInt32(out int minItems) &&
            length < minItems)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must contain at least {minItems} items.",
                propertyName);
        }

        if (schema.TryGetProperty("maxItems", out JsonElement maxItemsElement) &&
            maxItemsElement.TryGetInt32(out int maxItems) &&
            length > maxItems)
        {
            return new ValidationFailure(
                $"Argument '{propertyName}' must contain at most {maxItems} items.",
                propertyName);
        }

        return null;
    }

    private static ValidationFailure? ValidateNestedSchemas(
        JsonElement schema,
        JsonElement arguments,
        string? pathPrefix = null)
    {
        if (!schema.TryGetProperty("properties", out JsonElement propertiesElement) ||
            propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty schemaProperty in propertiesElement.EnumerateObject())
        {
            if (!arguments.TryGetProperty(schemaProperty.Name, out JsonElement value))
            {
                continue;
            }

            string argumentPath = BuildArgumentPath(pathPrefix, schemaProperty.Name);
            ValidationFailure? failure = ValidateNestedValue(argumentPath, schemaProperty.Value, value);
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private static ValidationFailure? ValidateNestedValue(
        string argumentPath,
        JsonElement schema,
        JsonElement value)
    {
        if (schema.TryGetProperty("type", out JsonElement typeElement) &&
            !MatchesType(value, typeElement))
        {
            return new ValidationFailure(
                $"Argument '{argumentPath}' has the wrong type.",
                argumentPath);
        }

        ValidationFailure? failure = ValidateEnum(argumentPath, schema, value)
            ?? ValidateStringLength(argumentPath, schema, value)
            ?? ValidateNumberRange(argumentPath, schema, value)
            ?? ValidateArrayLength(argumentPath, schema, value);
        if (failure is not null)
        {
            return failure;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            return ValidateRequiredProperties(schema, value, argumentPath)
                ?? ValidatePropertyTypes(schema, value, argumentPath)
                ?? ValidatePropertyConstraints(schema, value, argumentPath)
                ?? ValidateNestedSchemas(schema, value, argumentPath)
                ?? ValidateAdditionalProperties(schema, value, argumentPath);
        }

        if (value.ValueKind == JsonValueKind.Array &&
            schema.TryGetProperty("items", out JsonElement itemSchema) &&
            itemSchema.ValueKind == JsonValueKind.Object)
        {
            int index = 0;
            foreach (JsonElement item in value.EnumerateArray())
            {
                failure = ValidateNestedValue($"{argumentPath}[{index}]", itemSchema, item);
                if (failure is not null)
                {
                    return failure;
                }

                index++;
            }
        }

        return null;
    }

    private static ValidationFailure? ValidateAdditionalProperties(
        JsonElement schema,
        JsonElement arguments,
        string? pathPrefix = null)
    {
        if (!schema.TryGetProperty("additionalProperties", out JsonElement additionalProperties) ||
            additionalProperties.ValueKind != JsonValueKind.False ||
            !schema.TryGetProperty("properties", out JsonElement propertiesElement) ||
            propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        HashSet<string> allowed = propertiesElement
            .EnumerateObject()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (JsonProperty argument in arguments.EnumerateObject())
        {
            if (!allowed.Contains(argument.Name))
            {
                string argumentPath = BuildArgumentPath(pathPrefix, argument.Name);
                return new ValidationFailure(
                    $"Argument '{argumentPath}' is not allowed.",
                    argumentPath);
            }
        }

        return null;
    }

    private static bool MatchesType(JsonElement value, JsonElement typeElement)
    {
        if (typeElement.ValueKind == JsonValueKind.String)
        {
            return MatchesType(value, typeElement.GetString());
        }

        if (typeElement.ValueKind == JsonValueKind.Array)
        {
            return typeElement
                .EnumerateArray()
                .Any(type => type.ValueKind == JsonValueKind.String && MatchesType(value, type.GetString()));
        }

        return true;
    }

    private static bool MatchesType(JsonElement value, string? type)
    {
        return type switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };
    }

    private static bool JsonElementEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.TryGetDouble(out double leftNumber) &&
                                    right.TryGetDouble(out double rightNumber) &&
                                    leftNumber.Equals(rightNumber),
            JsonValueKind.True or JsonValueKind.False => left.GetBoolean() == right.GetBoolean(),
            JsonValueKind.Null => true,
            _ => left.GetRawText() == right.GetRawText()
        };
    }

    private static string BuildArgumentPath(string? prefix, string propertyName)
    {
        return string.IsNullOrWhiteSpace(prefix)
            ? propertyName
            : $"{prefix}.{propertyName}";
    }

    private sealed record ValidationFailure(
        string Error,
        string? ArgumentName = null)
    {
        public IReadOnlyDictionary<string, string>? ToMetadata()
        {
            if (string.IsNullOrWhiteSpace(ArgumentName))
            {
                return null;
            }

            return new Dictionary<string, string>
            {
                [ToolExecutionMetadataKeys.ArgumentName] = ArgumentName
            };
        }
    }
}
