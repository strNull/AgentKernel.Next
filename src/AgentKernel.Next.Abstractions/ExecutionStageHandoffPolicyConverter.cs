using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Strict opt-in namespace; caller serializer settings cannot silently change enrollment.</summary>
public sealed class ExecutionStageHandoffPolicyConverter : JsonConverter<ExecutionStageHandoffPolicy>
{
    public override ExecutionStageHandoffPolicy Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected stage handoff policy object.");
        string? schema = null;
        int count = 0;
        foreach (JsonProperty member in value.EnumerateObject())
        {
            if (++count != 1 || member.Name != nameof(ExecutionStageHandoffPolicy.Schema) || member.Value.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid stage handoff policy member.");
            schema = member.Value.GetString();
        }
        if (schema != ExecutionStageHandoffPolicy.ReportAndWaitV1.Schema)
            throw new JsonException("Unknown or missing stage handoff policy schema.");
        return ExecutionStageHandoffPolicy.ReportAndWaitV1;
    }

    public override void Write(Utf8JsonWriter writer, ExecutionStageHandoffPolicy value, JsonSerializerOptions options)
    {
        if (!ExecutionStageHandoffRules.ValidatePolicy(value)) throw new JsonException("Unknown stage handoff policy schema.");
        writer.WriteStartObject();
        writer.WriteString(nameof(ExecutionStageHandoffPolicy.Schema), value.Schema);
        writer.WriteEndObject();
    }
}
