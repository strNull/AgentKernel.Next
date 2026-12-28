using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Deterministic coordinator for tool-backed context acquisition.
/// It plans and projects results only; the Agent runtime remains the sole tool executor.
/// </summary>
public sealed class DefaultContextCoordinator : IContextCoordinator
{
    private readonly IContextProviderRegistry _providerRegistry;
    private readonly IContextResolver _resolver;

    public DefaultContextCoordinator(
        IContextProviderRegistry providerRegistry,
        IContextResolver resolver)
    {
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    public ContextAcquisitionPlan CreatePlan(ContextRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        List<ContextProviderToolCall> calls = new();
        HashSet<string> callIds = new(StringComparer.Ordinal);
        foreach (IContextProvider provider in _providerRegistry.GetProviders(request))
        {
            ToolCall toolCall = provider.BuildToolCall(request)
                ?? throw new InvalidOperationException(
                    $"Context provider '{provider.ProviderId}' returned no tool call.");

            if (string.IsNullOrWhiteSpace(toolCall.CallId) || string.IsNullOrWhiteSpace(toolCall.ToolId))
            {
                throw new InvalidOperationException(
                    $"Context provider '{provider.ProviderId}' returned an invalid tool call.");
            }

            if (!callIds.Add(toolCall.CallId))
            {
                throw new InvalidOperationException(
                    $"Context providers produced duplicate tool call id '{toolCall.CallId}'.");
            }

            calls.Add(new ContextProviderToolCall(provider.ProviderId, toolCall));
        }

        return new ContextAcquisitionPlan(request, calls);
    }

    public ContextCoordinationResult Resolve(
        ContextAcquisitionPlan plan,
        IReadOnlyList<ToolResult> toolResults,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(toolResults);

        Dictionary<string, ToolResult> resultsByCallId = toolResults
            .GroupBy(result => result.CallId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        List<ContextEvidence> evidence = new();

        foreach (ContextProviderToolCall providerCall in plan.ProviderToolCalls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!resultsByCallId.TryGetValue(providerCall.ToolCall.CallId, out ToolResult? toolResult))
            {
                continue;
            }

            if (!_providerRegistry.TryGetProvider(providerCall.ProviderId, out IContextProvider? provider) ||
                provider is null)
            {
                return new ContextCoordinationResult(
                    plan,
                    new ContextResolution(
                        ContextResolutionStatus.Failed,
                        Array.Empty<ContextEvidence>(),
                        Array.Empty<ContextEvidence>(),
                        Array.Empty<ContextEvidenceEvaluation>(),
                        $"Context provider '{providerCall.ProviderId}' is no longer registered."),
                    toolResults);
            }

            IReadOnlyList<ContextEvidence> converted = provider.ConvertToolResult(
                plan.Request,
                providerCall.ToolCall,
                toolResult);
            if (converted is not null)
            {
                evidence.AddRange(converted);
            }
        }

        ContextResolution resolution = _resolver.Resolve(plan.Request, evidence, cancellationToken);
        return new ContextCoordinationResult(plan, resolution, toolResults);
    }
}
