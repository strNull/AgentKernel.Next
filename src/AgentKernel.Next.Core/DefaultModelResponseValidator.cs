using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default lightweight response-format validator.
/// </summary>
public sealed class DefaultModelResponseValidator : IModelResponseValidator
{
    public ModelResponseValidationResult Validate(
        ModelCompletionRequest request,
        ModelCompletionResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        ModelResponseFormat? responseFormat = request.ResponseFormat;
        if (responseFormat is null || responseFormat.Kind == ModelResponseFormatKind.Text)
        {
            return ModelResponseValidationResult.Valid();
        }

        if (response.ToolCalls.Count > 0 &&
            string.IsNullOrWhiteSpace(response.AssistantMessage?.GetPrimaryText()))
        {
            return ModelResponseValidationResult.Valid(new Dictionary<string, string>
            {
                [ModelResponseValidationMetadataKeys.Skipped] = "tool_calls"
            });
        }

        string? text = response.AssistantMessage?.GetPrimaryText();
        if (string.IsNullOrWhiteSpace(text))
        {
            return ModelResponseValidationResult.Invalid("Structured response format requires assistant JSON content.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            return ModelResponseValidationResult.Invalid($"Structured response is not valid JSON: {exception.Message}");
        }

        using (document)
        {
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return ModelResponseValidationResult.Invalid("Structured response must be a JSON object.");
        }

        if (responseFormat.Kind == ModelResponseFormatKind.JsonObject)
        {
            return ModelResponseValidationResult.Valid(new Dictionary<string, string>
            {
                [ModelResponseValidationMetadataKeys.Format] = "json_object"
            });
        }

        return ValidateJsonSchemaSubset(document.RootElement, responseFormat);
        }
    }

    private static ModelResponseValidationResult ValidateJsonSchemaSubset(
        JsonElement response,
        ModelResponseFormat responseFormat)
    {
        if (string.IsNullOrWhiteSpace(responseFormat.JsonSchema))
        {
            return ModelResponseValidationResult.Invalid("JSON schema response format requires a schema payload.");
        }

        JsonDocument schemaDocument;
        try
        {
            schemaDocument = JsonDocument.Parse(responseFormat.JsonSchema);
        }
        catch (JsonException exception)
        {
            return ModelResponseValidationResult.Invalid($"Response format schema is not valid JSON: {exception.Message}");
        }

        using (schemaDocument)
        {
        JsonElement schema = schemaDocument.RootElement;
        if (schema.TryGetProperty("type", out JsonElement typeElement) &&
            typeElement.ValueKind == JsonValueKind.String &&
            !string.Equals(typeElement.GetString(), "object", StringComparison.OrdinalIgnoreCase))
        {
            return ModelResponseValidationResult.Invalid("Only object JSON schema roots are supported by the default validator.");
        }

        HashSet<string> required = ReadRequiredProperties(schema);
        foreach (string propertyName in required)
        {
            if (!response.TryGetProperty(propertyName, out _))
            {
                return ModelResponseValidationResult.Invalid($"Structured response is missing required property '{propertyName}'.");
            }
        }

        Dictionary<string, JsonElement> propertySchemas = ReadPropertySchemas(schema);
        foreach ((string propertyName, JsonElement propertySchema) in propertySchemas)
        {
            if (!response.TryGetProperty(propertyName, out JsonElement value))
            {
                continue;
            }

            if (!ValidatePropertyType(value, propertySchema, out string? error))
            {
                return ModelResponseValidationResult.Invalid($"Property '{propertyName}' {error}");
            }
        }

        if (schema.TryGetProperty("additionalProperties", out JsonElement additionalProperties) &&
            additionalProperties.ValueKind == JsonValueKind.False)
        {
            foreach (JsonProperty property in response.EnumerateObject())
            {
                if (!propertySchemas.ContainsKey(property.Name))
                {
                    return ModelResponseValidationResult.Invalid($"Structured response contains unexpected property '{property.Name}'.");
                }
            }
        }

        return ModelResponseValidationResult.Valid(new Dictionary<string, string>
        {
            [ModelResponseValidationMetadataKeys.Format] = "json_schema",
            [ModelResponseValidationMetadataKeys.Validator] = "default-subset"
        });
        }
    }

    private static HashSet<string> ReadRequiredProperties(JsonElement schema)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        if (!schema.TryGetProperty("required", out JsonElement requiredElement) ||
            requiredElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in requiredElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!);
            }
        }

        return result;
    }

    private static Dictionary<string, JsonElement> ReadPropertySchemas(JsonElement schema)
    {
        Dictionary<string, JsonElement> result = new(StringComparer.Ordinal);
        if (!schema.TryGetProperty("properties", out JsonElement propertiesElement) ||
            propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (JsonProperty property in propertiesElement.EnumerateObject())
        {
            result[property.Name] = property.Value.Clone();
        }

        return result;
    }

    private static bool ValidatePropertyType(
        JsonElement value,
        JsonElement propertySchema,
        out string? error)
    {
        error = null;
        if (!propertySchema.TryGetProperty("type", out JsonElement typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            return true;
        }

        string? expectedType = typeElement.GetString();
        bool isValid = expectedType switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };

        if (!isValid)
        {
            error = $"must be {expectedType}.";
        }

        return isValid;
    }
}
