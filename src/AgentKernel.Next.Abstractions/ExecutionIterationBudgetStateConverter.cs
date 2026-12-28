using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Strict versioned namespace for enrolled state; legacy payload codecs remain untouched.</summary>
public sealed class ExecutionIterationBudgetStateConverter : JsonConverter<ExecutionIterationBudgetState>
{
    private readonly bool _durableAdvice;

    public ExecutionIterationBudgetStateConverter() { }

    /// <summary>The joint store owns the only serializer that can read and persist advice content.</summary>
    internal ExecutionIterationBudgetStateConverter(bool durableAdvice) => _durableAdvice = durableAdvice;

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict
    };

    private sealed record WireState(ExecutionIterationBudgetPolicy Policy, string PolicyFingerprint,
        int RunIterationLimit, ExecutionBudgetEnvironmentBinding Environment,
        ExecutionBudgetStorageReadiness StorageReadiness, IReadOnlyList<ExecutionRunBudgetReservation> Reservations,
        string Schema)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionEvaluationAdviceRecord? EvaluationAdviceSlot { get; init; }
    }

    public override ExecutionIterationBudgetState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        if (!document.RootElement.TryGetProperty("Schema", out JsonElement schemaValue)) throw new JsonException("Missing execution budget schema.");
        string? schema = schemaValue.GetString();
        bool advice = schema == ExecutionIterationBudgetRules.AdviceStateSchema;
        if (advice && !_durableAdvice) throw new JsonException("Advice enrollment requires the joint store codec.");
        bool verification = advice || schema == ExecutionVerificationFeedbackRules.StateSchema;
        if (!verification && schema != ExecutionIterationBudgetRules.StateSchema) throw new JsonException("Unknown execution budget schema.");
        if (!advice) ValidateObject(document.RootElement, typeof(WireState), verification);
        WireState wire = document.RootElement.Deserialize<WireState>(WireOptions)
            ?? throw new JsonException("Missing execution budget state.");
        ExecutionIterationBudgetState state = new(wire.Policy, wire.PolicyFingerprint, wire.RunIterationLimit,
            wire.Environment, wire.StorageReadiness, wire.Reservations)
        { Schema = wire.Schema, EvaluationAdviceSlot = wire.EvaluationAdviceSlot };
        if (!ExecutionIterationBudgetRules.ValidateState(state)) throw new JsonException("Invalid execution budget state.");
        if (advice)
        {
            // Comparing the explicit v3 writer shape rejects defaults for omitted zero/null members,
            // unknown members, duplicate members and computed identities supplied by the input.
            JsonElement canonical = JsonSerializer.SerializeToElement(wire, WireOptions);
            ValidateAdviceShape(document.RootElement, canonical);
        }
        return state;
    }

    public override void Write(Utf8JsonWriter writer, ExecutionIterationBudgetState value, JsonSerializerOptions options)
    {
        if (!ExecutionIterationBudgetRules.ValidateState(value)) throw new JsonException("Invalid execution budget state.");
        JsonSerializer.Serialize(writer, new WireState(value.Policy, value.PolicyFingerprint, value.RunIterationLimit,
            value.Environment, value.StorageReadiness, value.Reservations, value.Schema)
        { EvaluationAdviceSlot = _durableAdvice ? value.EvaluationAdviceSlot : null }, WireOptions);
    }

    private static void ValidateObject(JsonElement element, Type type, bool verification)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException("Expected execution budget object.");
        Dictionary<string, PropertyInfo> properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);
        // V1 has exactly its original members. V2 requires the policy extension; null is never a downgrade.
        if (!verification && type == typeof(ExecutionIterationBudgetPolicy))
            properties.Remove(nameof(ExecutionIterationBudgetPolicy.VerificationFeedbackPolicy));
        if (type == typeof(ExecutionIterationBudgetPolicy))
            properties.Remove(nameof(ExecutionIterationBudgetPolicy.EvaluationAdvicePolicy));
        if (type == typeof(WireState))
            properties.Remove(nameof(WireState.EvaluationAdviceSlot));
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name) || !properties.TryGetValue(property.Name, out PropertyInfo? descriptor))
                throw new JsonException("Duplicate or unknown execution budget member.");
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                if (type != typeof(ExecutionRunBudgetReservation) || property.Name != nameof(ExecutionRunBudgetReservation.PredecessorExitReceiptId))
                    throw new JsonException("Null execution budget member.");
                continue;
            }
            Type member = descriptor.PropertyType;
            if (member.IsGenericType && member.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                if (property.Value.ValueKind != JsonValueKind.Array) throw new JsonException("Expected execution budget array.");
                Type itemType = member.GetGenericArguments()[0];
                foreach (JsonElement item in property.Value.EnumerateArray())
                {
                    if (itemType == typeof(string))
                    {
                        if (item.ValueKind != JsonValueKind.String) throw new JsonException("Invalid observation identity.");
                    }
                    else ValidateObject(item, itemType, verification);
                }
            }
            else if (!member.IsPrimitive && !member.IsEnum && member != typeof(string)) ValidateObject(property.Value, member, verification);
        }
        if (properties.Keys.Any(name => !seen.Contains(name) &&
            !(type == typeof(ExecutionVerificationFeedbackPolicy) &&
              name == nameof(ExecutionVerificationFeedbackPolicy.BudgetExhaustedVerification))))
            throw new JsonException("Missing execution budget member.");
    }

    private static void ValidateAdviceShape(JsonElement actual, JsonElement canonical)
    {
        if (actual.ValueKind != canonical.ValueKind) throw new JsonException("Invalid advice budget member kind.");
        if (canonical.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (JsonProperty property in actual.EnumerateObject())
            {
                if (!seen.Add(property.Name) || !canonical.TryGetProperty(property.Name, out JsonElement expected))
                    throw new JsonException("Duplicate or unknown advice budget member.");
                ValidateAdviceShape(property.Value, expected);
            }
            if (seen.Count != canonical.EnumerateObject().Count()) throw new JsonException("Missing advice budget member.");
        }
        else if (canonical.ValueKind == JsonValueKind.Array)
        {
            if (actual.GetArrayLength() != canonical.GetArrayLength()) throw new JsonException("Invalid advice budget array.");
            for (int index = 0; index < actual.GetArrayLength(); index++)
                ValidateAdviceShape(actual[index], canonical[index]);
        }
        else if (canonical.ValueKind == JsonValueKind.String && actual.GetString() != canonical.GetString())
            throw new JsonException("Advice budget identity changed during decoding.");
    }
}
