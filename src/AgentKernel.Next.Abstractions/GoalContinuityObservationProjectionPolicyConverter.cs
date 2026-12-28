using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Strict new policy namespace, independent of caller and legacy payload serializer options.</summary>
public sealed class GoalContinuityObservationProjectionPolicyConverter : JsonConverter<GoalContinuityObservationProjectionPolicy>
{
    public override GoalContinuityObservationProjectionPolicy Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected observation projection policy object.");
        string? schema = null;
        int count = 0;
        foreach (JsonProperty member in value.EnumerateObject())
        {
            if (++count != 1 || member.Name != nameof(GoalContinuityObservationProjectionPolicy.Schema) || member.Value.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid observation projection policy member.");
            schema = member.Value.GetString();
        }
        if (schema != GoalContinuityObservationProjectionPolicy.BoundedV1.Schema)
            throw new JsonException("Unknown or missing observation projection policy schema.");
        return GoalContinuityObservationProjectionPolicy.BoundedV1;
    }

    public override void Write(Utf8JsonWriter writer, GoalContinuityObservationProjectionPolicy value, JsonSerializerOptions options)
    {
        if (!GoalContinuityObservationProjectionRules.ValidatePolicy(value)) throw new JsonException("Unknown observation projection policy schema.");
        writer.WriteStartObject();
        writer.WriteString(nameof(GoalContinuityObservationProjectionPolicy.Schema), value.Schema);
        writer.WriteEndObject();
    }
}
