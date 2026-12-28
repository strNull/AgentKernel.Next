using System.Security.Cryptography;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Candidate identity shared by the coordinator and stores that support validation v1.</summary>
public static class AgentDecisionValidationRules
{
    public static string CandidateDigest(AgentDecisionCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return Hash(JsonSerializer.Serialize(new object[] { "decision-candidate/v1", candidate }));
    }

    internal static void ValidateProfile(AgentDecisionValidationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!IsIdentifier(profile.ValidatorId) || !IsIdentifier(profile.RulesVersion))
            throw new ArgumentException("Invalid decision validation profile.", nameof(profile));
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => c is >= '!' and <= '~');

    internal static void ValidateFeedback(AgentDecisionValidationDisposition disposition,
        IReadOnlyList<AgentDecisionValidationIssue> issues, int proposalCount, int sourceCount)
    {
        ArgumentNullException.ThrowIfNull(issues);
        bool validCount = disposition switch
        {
            AgentDecisionValidationDisposition.Ready or AgentDecisionValidationDisposition.Unavailable => issues.Count == 0,
            AgentDecisionValidationDisposition.Correctable or AgentDecisionValidationDisposition.NeedsClarification => issues.Count is >= 1 and <= 8,
            AgentDecisionValidationDisposition.Rejected => issues.Count <= 8,
            _ => false
        };
        if (!validCount)
            throw new ArgumentException("Invalid decision validation disposition or issue count.");
        HashSet<AgentDecisionValidationIssue> unique = [];
        foreach (var issue in issues)
            if (issue is null || !Enum.IsDefined(issue.Kind) || !unique.Add(issue) ||
                issue.ProposalIndex is int p && (p < 0 || p >= proposalCount) ||
                issue.SourcePartIndex is int s && (s < 0 || s >= sourceCount))
                throw new ArgumentException("Invalid decision validation issue.");
    }

    internal static string Hash(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream)) WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in value.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (JsonElement item in value.EnumerateArray()) WriteCanonical(writer, item);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }
}
