using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record GoalContinuityObservationProjection(
    string SourceIdentity,
    string ProjectionIdentity,
    JsonElement Envelope,
    int EnvelopeUtf8Bytes,
    IReadOnlyList<GoalContinuityObservation> Observations);

/// <summary>
/// A pure, bounded view of already checked observations. It neither reads authority
/// stores nor changes tool results, effect knowledge, progress, or permission.
/// </summary>
internal static class GoalContinuityObservationProjector
{
    internal const int MaxEnvelopeUtf8Bytes = 128 * 1024;
    internal const int MaxResultUtf8Bytes = 8 * 1024;
    private const string Schema = "goal-continuity-observation-projection-v1";
    private const string ExcerptMarker =
        "\n[Observation excerpt; omitted text remains in the original ToolResult.]\n";
    private static readonly JsonSerializerOptions ProjectionJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly JsonSerializerOptions SourceJsonOptions = new()
    {
        Converters = { new LosslessStringConverter() }
    };

    internal static bool TryCreate(
        AgentExecutionScope scope,
        string executionId,
        string threadId,
        IReadOnlyList<ToolExecutionState> tools,
        out GoalContinuityObservationProjection? projection,
        out string issue)
    {
        projection = null;
        issue = "continuity.observation_projection_unavailable";
        if (scope is null || string.IsNullOrWhiteSpace(scope.SessionId) ||
            string.IsNullOrWhiteSpace(scope.AgentId) || string.IsNullOrWhiteSpace(executionId) ||
            string.IsNullOrWhiteSpace(threadId) || tools is null)
            return false;

        try
        {
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (ToolExecutionState tool in tools)
            {
                if (tool?.Preparation is not { } prepared ||
                    string.IsNullOrWhiteSpace(prepared.ExecutionId) ||
                    !ids.Add(prepared.ExecutionId) || string.IsNullOrWhiteSpace(prepared.RunId) ||
                    string.IsNullOrWhiteSpace(prepared.ToolId) || string.IsNullOrWhiteSpace(prepared.CallId) ||
                    !Enum.IsDefined(tool.Lifecycle) || !Enum.IsDefined(tool.EffectKnowledge) ||
                    tool.Result is { Output: null } ||
                    tool.Result?.Artifacts?.Any(artifact => artifact is null ||
                        string.IsNullOrWhiteSpace(artifact.ArtifactId) ||
                        (artifact.ArtifactRef is not null && string.IsNullOrWhiteSpace(artifact.ArtifactRef.ArtifactId))) == true)
                    return false;
            }

            ToolExecutionState[] ordered = tools.OrderBy(tool => tool.ExecutionId, StringComparer.Ordinal).ToArray();
            // Hash the complete durable source, before any presentation choice. Canonical
            // object keys survive differing dictionary insertion orders across stores;
            // arrays retain their original causal/result ordering.
            string sourceIdentity = Identity(JsonSerializer.SerializeToElement(new
            {
                schema = "goal-continuity-observation-source-v1",
                scope,
                executionId,
                threadId,
                tools = ordered
            }, SourceJsonOptions));
            string[] bodies = ordered.Select(tool => tool.Result is not { } result ? string.Empty :
                result.Success ? result.Output : $"Tool execution failed: {result.Error ?? result.Output}").ToArray();
            ObservationView[] views = ordered.Select((tool, index) => new ObservationView(
                tool.ExecutionId,
                tool.Preparation.RunId,
                tool.Preparation.Iteration,
                tool.Preparation.ToolOrdinal,
                tool.Preparation.ToolId,
                tool.Preparation.CallId,
                tool.Lifecycle.ToString(),
                tool.EffectKnowledge.ToString(),
                tool.Result?.Success,
                tool.Result?.FailureKind.ToString(),
                tool.Result?.Code,
                tool.Result?.ExitCode,
                tool.Result?.OutputTruncated,
                Identity(JsonSerializer.SerializeToElement(tool.Result, SourceJsonOptions)),
                bodies[index].Length,
                ArtifactReferenceIds(tool.Result),
                bodies[index].Length == 0 && tool.Result is not null ? "Full" : "ReferenceOnly",
                string.Empty)).ToArray();

            ProjectionMetadata metadata = new(Schema, sourceIdentity, views.Length,
                MaxEnvelopeUtf8Bytes, MaxResultUtf8Bytes);
            byte[] envelope = SerializeEnvelope(views, metadata);
            if (envelope.Length > MaxEnvelopeUtf8Bytes)
            {
                issue = "continuity.observation_references_limit";
                return false;
            }

            // Only result bodies are allocated. Every identity, status, original producer
            // truncation flag and artifact reference is already included in the inventory.
            // The conservative baseline uses the longest coverage label (ReferenceOnly).
            int[] demands = bodies.Select(body => Math.Min(MaxResultUtf8Bytes, StringBytes(body)) - 2).ToArray();
            int[] allocations = FairShares(demands, MaxEnvelopeUtf8Bytes - envelope.Length);
            for (int index = 0; index < views.Length; index++)
            {
                (string body, string coverage) = ProjectBody(bodies[index], allocations[index] + 2);
                views[index] = views[index] with
                {
                    Result = body,
                    TextCoverage = ordered[index].Result is null ? "ReferenceOnly" : coverage
                };
            }

            // Measure the final serialized envelope, including escaping, metadata and
            // excerpt markers. This is a UTF-8 byte bound, not a tokenizer estimate.
            envelope = SerializeEnvelope(views, metadata);
            if (envelope.Length > MaxEnvelopeUtf8Bytes || views.Any(view => StringBytes(view.Result) > MaxResultUtf8Bytes))
                return false;

            GoalContinuityObservation[] observations = views.Select((view, index) => new GoalContinuityObservation(
                view.ToolExecutionId, view.ToolId, view.CallId, ordered[index].EffectKnowledge, view.Result)).ToArray();
            using JsonDocument document = JsonDocument.Parse(envelope);
            projection = new GoalContinuityObservationProjection(sourceIdentity,
                Convert.ToHexString(SHA256.HashData(envelope)), document.RootElement.Clone(),
                envelope.Length, Array.AsReadOnly(observations));
            issue = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
        {
            // Diagnostics never contain tool content, arguments, paths, or exception text.
            return false;
        }
    }

    private static string[] ArtifactReferenceIds(ToolResult? result)
    {
        if (result?.Artifacts is not { } artifacts) return [];
        return artifacts.SelectMany(artifact => artifact.ArtifactRef is not { } reference ||
                reference.ArtifactId == artifact.ArtifactId
            ? new[] { artifact.ArtifactId }
            : new[] { artifact.ArtifactId, reference.ArtifactId }).ToArray();
    }

    private static byte[] SerializeEnvelope(ObservationView[] observations, ProjectionMetadata metadata) =>
        JsonSerializer.SerializeToUtf8Bytes(new { observations, observationProjection = metadata }, ProjectionJsonOptions);

    private static int[] FairShares(int[] demands, int available)
    {
        int[] allocated = new int[demands.Length];
        List<int> remaining = Enumerable.Range(0, demands.Length).Where(index => demands[index] > 0).ToList();
        while (remaining.Count > 0 && available > 0)
        {
            int share = available / remaining.Count;
            int[] satisfied = remaining.Where(index => demands[index] <= share).ToArray();
            if (satisfied.Length == 0)
            {
                int remainder = available % remaining.Count;
                foreach (int index in remaining)
                    allocated[index] = share + (remainder-- > 0 ? 1 : 0);
                break;
            }
            foreach (int index in satisfied)
            {
                allocated[index] = demands[index];
                available -= demands[index];
                remaining.Remove(index);
            }
        }
        return allocated;
    }

    private static (string Body, string Coverage) ProjectBody(string original, int maxBytes)
    {
        if (StringBytes(original) <= maxBytes) return (original, "Full");
        int low = 0;
        int high = Math.Min(original.Length - 1, maxBytes);
        string best = string.Empty;
        while (low <= high)
        {
            int keep = low + (high - low) / 2;
            int head = (keep + 1) / 2;
            int tailStart = original.Length - keep / 2;
            if (head > 0 && head < original.Length && char.IsHighSurrogate(original[head - 1]) &&
                char.IsLowSurrogate(original[head])) head--;
            if (tailStart > 0 && tailStart < original.Length && char.IsHighSurrogate(original[tailStart - 1]) &&
                char.IsLowSurrogate(original[tailStart])) tailStart++;
            string excerpt = original[..head] + ExcerptMarker + original[tailStart..];
            if (StringBytes(excerpt) <= maxBytes)
            {
                if (head > 0 && tailStart < original.Length) best = excerpt;
                low = keep + 1;
            }
            else high = keep - 1;
        }
        return best.Length == 0 ? (string.Empty, "ReferenceOnly") : (best, "Excerpt");
    }

    private static int StringBytes(string value) => JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 2;

    private static string Identity(JsonElement value)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer)) WriteCanonical(writer, value);
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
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

    // A malformed UTF-16 source must fail closed instead of silently replacing
    // different invalid sequences with the same JSON replacement character/hash.
    private sealed class LosslessStringConverter : JsonConverter<string>
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            _ = StrictUtf8.GetByteCount(value);
            writer.WriteStringValue(value);
        }

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            _ = StrictUtf8.GetByteCount(value);
            writer.WritePropertyName(value);
        }
    }

    private sealed record ProjectionMetadata(string Schema, string SourceIdentity, int ObservationCount,
        int MaxEnvelopeUtf8Bytes, int MaxResultUtf8Bytes);

    private sealed record ObservationView(
        string ToolExecutionId, string RunId, int Iteration, int ToolOrdinal, string ToolId, string CallId,
        string Lifecycle, string EffectKnowledge, bool? OriginalSuccess, string? OriginalFailureKind,
        string? OriginalCode, int? OriginalExitCode, bool? OriginalOutputTruncated, string SourceResultIdentity,
        int OriginalTextLength, string[] ArtifactReferenceIds, string TextCoverage, string Result);
}
