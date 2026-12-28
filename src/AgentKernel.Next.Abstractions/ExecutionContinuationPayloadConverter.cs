using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Scoped wire codec for the durable continuation payload, not a global messaging converter.</summary>
public sealed class ExecutionContinuationPayloadConverter : JsonConverter<AgentRunJobPayload>
{
    private static JsonSerializerOptions Options()
    {
        JsonSerializerOptions options = new();
        options.Converters.Add(new PartConverter());
        return options;
    }
    public override AgentRunJobPayload? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<AgentRunJobPayload>(ref reader, Options());
    public override void Write(Utf8JsonWriter writer, AgentRunJobPayload value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, Options());
    private sealed class PartConverter : JsonConverter<MessagePart>
    {
        public override MessagePart? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            JsonElement value = document.RootElement;
            return value.GetProperty("Kind").GetString() switch
            {
                "text" => value.Deserialize<TextMessagePart>(options),
                "image" => value.Deserialize<ImageMessagePart>(options),
                "binary" => value.Deserialize<BinaryMessagePart>(options),
                "file" => value.Deserialize<FileReferenceMessagePart>(options),
                "artifact" => value.Deserialize<ArtifactMessagePart>(options),
                "structured" => value.Deserialize<StructuredDataMessagePart>(options),
                _ => throw new JsonException("Unsupported continuation message part.")
            };
        }
        public override void Write(Utf8JsonWriter writer, MessagePart value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}
