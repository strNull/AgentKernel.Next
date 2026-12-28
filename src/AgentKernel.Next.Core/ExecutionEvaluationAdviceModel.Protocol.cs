using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed partial class ExecutionEvaluationAdviceModel
{
    internal static ExecutionEvaluationAdvice ParseAdvice(ModelCompletionResponse response, IReadOnlySet<int> allowedIndices)
    {
        if (response.StopReason != "stop" || response.ToolCalls.Count != 0 ||
            response.AssistantMessage is not { Role: MessageRole.Assistant, ToolCallId: null, ProviderContinuation: null } message ||
            message.ToolCalls is { Count: > 0 } || message.Parts.Count != 1 ||
            message.Parts[0] is not TextMessagePart part || part.Text is null || Encoding.UTF8.GetByteCount(part.Text) > 16 * 1024)
            throw new ArgumentException("evaluation_advice.invalid_response");
        using JsonDocument document = JsonDocument.Parse(part.Text);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("evaluation_advice.invalid_response");
        var properties = root.EnumerateObject().Select(x => x.Name).ToArray();
        if (properties.Length != 3 || properties.Distinct(StringComparer.Ordinal).Count() != 3 ||
            !properties.ToHashSet(StringComparer.Ordinal).SetEquals(["conclusion", "evidenceIndices", "gaps"]))
            throw new ArgumentException("evaluation_advice.invalid_response");
        if (!TryReadEnum(root.GetProperty("conclusion"), out ExecutionEvaluationAdviceConclusion conclusion))
            throw new ArgumentException("evaluation_advice.invalid_response");
        JsonElement indices = root.GetProperty("evidenceIndices"), gaps = root.GetProperty("gaps");
        if (indices.ValueKind != JsonValueKind.Array || indices.GetArrayLength() > 64 ||
            gaps.ValueKind != JsonValueKind.Array || gaps.GetArrayLength() > 8)
            throw new ArgumentException("evaluation_advice.invalid_response");
        List<int> references = [];
        foreach (JsonElement value in indices.EnumerateArray())
        {
            if (!value.TryGetInt32(out int index) || !allowedIndices.Contains(index) || references.Contains(index))
                throw new ArgumentException("evaluation_advice.invalid_response");
            references.Add(index);
        }
        List<ExecutionEvaluationGapKind> gapKinds = [];
        foreach (JsonElement value in gaps.EnumerateArray())
        {
            if (!TryReadEnum(value, out ExecutionEvaluationGapKind kind) || gapKinds.Contains(kind))
                throw new ArgumentException("evaluation_advice.invalid_response");
            gapKinds.Add(kind);
        }
        if (conclusion != ExecutionEvaluationAdviceConclusion.InsufficientInformation && references.Count == 0)
            throw new ArgumentException("evaluation_advice.invalid_response");
        return new(conclusion, references.AsReadOnly(), gapKinds.AsReadOnly());
    }

    private static bool TryReadEnum<T>(JsonElement value, out T result) where T : struct, Enum
    {
        result = default;
        return value.ValueKind == JsonValueKind.String &&
            Enum.GetNames<T>().Contains(value.GetString(), StringComparer.Ordinal) &&
            Enum.TryParse(value.GetString(), out result);
    }
}
