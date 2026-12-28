using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// A conservative novelty heuristic, never proof of goal success or permission for another
/// effect. Generated invocation identities and bookkeeping timestamps cannot create progress.
/// Only hashes leave this helper; raw arguments and result bodies must not enter diagnostics.
/// </summary>
internal static class ExecutionBudgetObservation
{
    internal static IReadOnlyList<string> Fingerprints(IEnumerable<ToolExecutionState> states, string runId)
    {
        HashSet<string> observations = new(StringComparer.Ordinal);
        foreach (ToolExecutionState state in states.Where(x => x.Preparation.RunId == runId))
        {
            if (!ToolExecutionStateRules.IsCoherentTerminal(state) || state.EffectKnowledge == ToolEffectKnowledge.Unknown)
                throw new InvalidOperationException("Budget progress requires settled effect authority.");
            if (state.EffectKnowledge != ToolEffectKnowledge.OutcomeObserved ||
                state.Result is not { Success: true, OutputTruncated: false, FailureKind: ToolExecutionFailureKind.None } result)
                continue;
            using JsonDocument arguments = JsonDocument.Parse(state.Preparation.ArgumentsJson);
            using JsonDocument observation = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                Schema = "execution-budget-observation-v1",
                state.Preparation.ToolId,
                Arguments = arguments.RootElement,
                state.EffectKnowledge,
                result.Output,
                result.StandardOutput,
                result.StandardError,
                result.ExitCode
            }));
            using MemoryStream bytes = new();
            using (Utf8JsonWriter writer = new(bytes))
                AgentExecutionContinuationCoordinator.WriteCanonical(writer, observation.RootElement);
            observations.Add(Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant());
        }
        return observations.Order(StringComparer.Ordinal).ToArray();
    }
}
