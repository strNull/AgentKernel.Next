using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>The new envelope namespace rejects missing, duplicate and unknown members independently of caller options.</summary>
public sealed class ExecutionVerificationFeedbackConverter : JsonConverter<ExecutionVerificationFeedback>
{
    private static readonly JsonSerializerOptions WireOptions = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    private sealed record WireFeedback(ExecutionVerificationRequest Request, ExecutionVerificationConclusion Conclusion,
        AgentExecutionVerificationReference VerificationRef, ExecutionVerificationEvidenceManifest Manifest,
        string ObservationIdentity, string GapSummary, string Schema)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionVerificationContinuationReadiness? ContinuationReadiness { get; init; }
    }

    public override ExecutionVerificationFeedback Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        ValidateObject(document.RootElement, typeof(WireFeedback));
        WireFeedback wire = document.RootElement.Deserialize<WireFeedback>(WireOptions) ?? throw new JsonException("Missing feedback.");
        ExecutionVerificationFeedback result = new(wire.Request, wire.Conclusion, wire.VerificationRef, wire.Manifest,
            wire.ObservationIdentity, wire.GapSummary) { Schema = wire.Schema, ContinuationReadiness = wire.ContinuationReadiness };
        if (document.RootElement.GetProperty("Request").GetProperty("VerificationRequestId").GetString() != result.Request.VerificationRequestId ||
            !ExecutionVerificationFeedbackRules.ValidateFeedback(result)) throw new JsonException("Invalid verification feedback.");
        return result;
    }

    public override void Write(Utf8JsonWriter writer, ExecutionVerificationFeedback value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new WireFeedback(value.Request, value.Conclusion, value.VerificationRef,
            value.Manifest, value.ObservationIdentity, value.GapSummary, value.Schema)
            { ContinuationReadiness = value.ContinuationReadiness }, WireOptions);

    private static void ValidateObject(JsonElement element, Type type)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException("Expected verification object.");
        Dictionary<string, PropertyInfo> properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name) || !properties.TryGetValue(property.Name, out PropertyInfo? descriptor))
                throw new JsonException("Duplicate or unknown verification member.");
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                if (type != typeof(ExecutionVerificationEvidenceReference) || property.Name is not ("InvocationId" or "ToolExecutionId" or "ApprovalId"))
                    throw new JsonException("Null verification member.");
                continue;
            }
            Type member = Nullable.GetUnderlyingType(descriptor.PropertyType) ?? descriptor.PropertyType;
            if (member.IsGenericType && member.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                if (property.Value.ValueKind != JsonValueKind.Array) throw new JsonException("Expected verification array.");
                foreach (JsonElement item in property.Value.EnumerateArray()) ValidateObject(item, member.GetGenericArguments()[0]);
            }
            else if (!member.IsPrimitive && !member.IsEnum && member != typeof(string)) ValidateObject(property.Value, member);
        }
        if (properties.Keys.Any(name => !seen.Contains(name) &&
            !(type == typeof(ExecutionVerificationFeedbackPolicy) &&
              name == nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification)) &&
            !(type == typeof(WireFeedback) && name == nameof(WireFeedback.ContinuationReadiness))))
            throw new JsonException("Missing verification member.");
    }
}
