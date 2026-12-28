using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace AgentKernel.Next.Core;

/// <summary>
/// Exact numeric checks for K0's supported schema subset. The shared legacy validator uses doubles;
/// it cannot distinguish neighboring Int64 values or high-precision decimal enum/bound values.
/// </summary>
internal static class AgentDecisionSchemaNumbers
{
    internal static bool Validate(JsonElement schema, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            Number current = Parse(value);
            if (schema.TryGetProperty("minimum", out JsonElement minimum) && Compare(current, Parse(minimum)) < 0) return false;
            if (schema.TryGetProperty("maximum", out JsonElement maximum) && Compare(current, Parse(maximum)) > 0) return false;
        }
        if (schema.TryGetProperty("enum", out JsonElement choices) && !choices.EnumerateArray().Any(x => Equal(x, value)))
            return false;
        if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out JsonElement properties))
            foreach (JsonProperty property in properties.EnumerateObject())
                if (value.TryGetProperty(property.Name, out JsonElement child) && !Validate(property.Value, child)) return false;
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out JsonElement items))
            foreach (JsonElement item in value.EnumerateArray()) if (!Validate(items, item)) return false;
        return true;
    }

    private static bool Equal(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Number: return Compare(Parse(left), Parse(right)) == 0;
            case JsonValueKind.String: return left.GetString() == right.GetString();
            case JsonValueKind.True: case JsonValueKind.False: case JsonValueKind.Null: return true;
            case JsonValueKind.Array:
                return left.GetArrayLength() == right.GetArrayLength() &&
                    left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => Equal(pair.First, pair.Second));
            case JsonValueKind.Object:
                return left.EnumerateObject().Count() == right.EnumerateObject().Count() &&
                    left.EnumerateObject().All(x => right.TryGetProperty(x.Name, out JsonElement other) && Equal(x.Value, other));
            default: return false;
        }
    }

    private readonly record struct Number(BigInteger Mantissa, int Scale);

    private static Number Parse(JsonElement element)
    {
        string text = element.GetRawText();
        // Reject unreasonable magnitudes rather than introducing an unbounded BigInteger workload.
        if (text.Length > 1024) throw new ArgumentException("decision.number.unsupported");
        int exponentIndex = text.IndexOfAny(['e', 'E']);
        int exponent = 0;
        if (exponentIndex >= 0)
        {
            if (!int.TryParse(text.AsSpan(exponentIndex + 1), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out exponent) || exponent is < -1000 or > 1000)
                throw new ArgumentException("decision.number.unsupported");
            text = text[..exponentIndex];
        }
        int decimalIndex = text.IndexOf('.');
        int scale = (decimalIndex < 0 ? 0 : text.Length - decimalIndex - 1) - exponent;
        string digits = text.Replace(".", "", StringComparison.Ordinal);
        if (!BigInteger.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger mantissa))
            throw new ArgumentException("decision.number.invalid");
        return new(mantissa, scale);
    }

    private static int Compare(Number left, Number right)
    {
        int scale = Math.Max(left.Scale, right.Scale);
        return (left.Mantissa * BigInteger.Pow(10, scale - left.Scale))
            .CompareTo(right.Mantissa * BigInteger.Pow(10, scale - right.Scale));
    }
}
