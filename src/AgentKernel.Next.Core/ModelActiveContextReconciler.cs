using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record ObservedModelInputBaseline(
    ModelInputSnapshot Snapshot,
    long InputTokens,
    DateTimeOffset ObservedAtUtc)
{
    public ModelObservedInputBaseline ToContract()
    {
        return new ModelObservedInputBaseline(
            Snapshot.Revision,
            InputTokens,
            Snapshot.Components.Count,
            Snapshot.ProviderName,
            Snapshot.ModelName,
            Snapshot.ProjectionVersion,
            ObservedAtUtc,
            InvocationId,
            InvocationAttempt)
        {
            ProviderConfigurationFingerprint = Snapshot.ProviderConfigurationFingerprint
        };
    }

    public string? InvocationId { get; init; }

    public int? InvocationAttempt { get; init; }
}

internal static class ModelActiveContextReconciler
{
    public static ModelActiveContextSnapshot Create(
        ModelInputSnapshot? snapshot,
        ModelInputTokenEstimate? fullEstimate,
        ObservedModelInputBaseline? baseline,
        int? effectiveInputCapacity)
    {
        int? normalizedCapacity = effectiveInputCapacity is > 0
            ? effectiveInputCapacity
            : null;

        if (snapshot is not null &&
            baseline is not null &&
            HasExactPrefix(baseline.Snapshot, snapshot) &&
            TryEstimateSuffix(
                snapshot.Components,
                baseline.Snapshot.Components.Count,
                out ModelInputTokenEstimate? suffixEstimate))
        {
            long effectiveTokens = checked(baseline.InputTokens + suffixEstimate.TokenCount);
            bool hasAppendedComponents = baseline.Snapshot.Components.Count < snapshot.Components.Count;
            return new ModelActiveContextSnapshot(
                hasAppendedComponents
                    ? ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix
                    : ModelActiveContextBasis.ProviderObserved,
                snapshot.Revision,
                effectiveTokens,
                normalizedCapacity,
                fullEstimate,
                baseline.ToContract(),
                suffixEstimate,
                hasAppendedComponents
                    ? "Provider-observed input baseline plus explicitly append-marginal estimates of appended provider-wire components."
                    : null);
        }

        if (fullEstimate is not null)
        {
            return new ModelActiveContextSnapshot(
                ModelActiveContextBasis.EstimateOnly,
                snapshot?.Revision,
                fullEstimate.TokenCount,
                normalizedCapacity,
                fullEstimate,
                Uncertainty: fullEstimate.Metadata?.GetValueOrDefault("uncertainty")
                    ?? "Provider/model-specific estimate; not provider-reported actual usage.");
        }

        return new ModelActiveContextSnapshot(
            ModelActiveContextBasis.Unknown,
            snapshot?.Revision,
            EffectiveInputTokens: null,
            normalizedCapacity,
            FullEstimate: null,
            Uncertainty: snapshot is null
                ? "The model client does not expose a provider-wire input snapshot."
                : "The provider-wire input contains components that the configured estimator cannot account for.");
    }

    public static ObservedModelInputBaseline? TryCreateObservedBaseline(
        ModelCompletionResponse response)
    {
        long? inputTokens = response.ProviderReportedUsage?.InputTokens;
        if (response.InputSnapshot is null || inputTokens is null || inputTokens < 0)
        {
            return null;
        }

        return new ObservedModelInputBaseline(
            response.InputSnapshot,
            inputTokens.Value,
            DateTimeOffset.UtcNow)
        {
            InvocationId = response.InvocationId,
            InvocationAttempt = response.InvocationAttempt
        };
    }

    private static bool HasExactPrefix(
        ModelInputSnapshot baseline,
        ModelInputSnapshot current)
    {
        if (!string.Equals(baseline.ProviderName, current.ProviderName, StringComparison.Ordinal) ||
            !string.Equals(baseline.ModelName, current.ModelName, StringComparison.Ordinal) ||
            !string.Equals(baseline.ProjectionVersion, current.ProjectionVersion, StringComparison.Ordinal) ||
            !string.Equals(
                baseline.ProviderConfigurationFingerprint,
                current.ProviderConfigurationFingerprint,
                StringComparison.Ordinal) ||
            baseline.Components.Count > current.Components.Count)
        {
            return false;
        }

        for (int index = 0; index < baseline.Components.Count; index++)
        {
            ModelInputComponentSnapshot expected = baseline.Components[index];
            ModelInputComponentSnapshot actual = current.Components[index];
            if (expected.Kind != actual.Kind ||
                !string.Equals(expected.Fingerprint, actual.Fingerprint, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return baseline.Components.Count != current.Components.Count ||
               string.Equals(baseline.Revision, current.Revision, StringComparison.Ordinal);
    }

    private static bool TryEstimateSuffix(
        IReadOnlyList<ModelInputComponentSnapshot> components,
        int startIndex,
        out ModelInputTokenEstimate estimate)
    {
        int total = 0;
        string estimatorName = string.Empty;
        bool hasAppendedComponents = startIndex < components.Count;
        bool allEnforceable = true;
        ModelInputTokenEstimateConfidence weakestConfidence = ModelInputTokenEstimateConfidence.High;
        HashSet<string> uncertainties = new(StringComparer.OrdinalIgnoreCase);
        for (int index = startIndex; index < components.Count; index++)
        {
            ModelInputTokenEstimate? componentEstimate = components[index].Estimate;
            if (componentEstimate is null ||
                components[index].EstimateRole != ModelInputComponentEstimateRole.AppendMarginal ||
                componentEstimate.TokenCount < 0 ||
                string.IsNullOrWhiteSpace(componentEstimate.EstimatorName))
            {
                estimate = null!;
                return false;
            }

            total = checked(total + componentEstimate.TokenCount);
            if (string.IsNullOrEmpty(estimatorName))
            {
                estimatorName = componentEstimate.EstimatorName;
            }
            else if (!string.Equals(estimatorName, componentEstimate.EstimatorName, StringComparison.Ordinal))
            {
                estimatorName = "mixed-component-estimates";
            }

            allEnforceable &= componentEstimate.Enforcement ==
                ModelInputTokenEstimateEnforcement.Enforceable;
            weakestConfidence = (ModelInputTokenEstimateConfidence)Math.Min(
                (int)weakestConfidence,
                (int)NormalizeConfidence(componentEstimate.Confidence));
            string? uncertainty = componentEstimate.Metadata?.GetValueOrDefault("uncertainty");
            if (!string.IsNullOrWhiteSpace(uncertainty))
            {
                uncertainties.Add(uncertainty);
            }
        }

        ModelInputTokenEstimateEnforcement enforcement = !hasAppendedComponents || allEnforceable
            ? ModelInputTokenEstimateEnforcement.Enforceable
            : ModelInputTokenEstimateEnforcement.Advisory;
        ModelInputTokenEstimateConfidence confidence = !hasAppendedComponents
            ? ModelInputTokenEstimateConfidence.High
            : weakestConfidence;

        Dictionary<string, string> metadata = new()
        {
            ["scope"] = "appended-provider-wire-components"
        };
        if (!hasAppendedComponents)
        {
            metadata["uncertainty"] = "none";
            metadata["enforcement"] = "exact";
        }
        else
        {
            metadata["uncertainty"] = uncertainties.Count == 0
                ? "unspecified"
                : string.Join(",", uncertainties.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
            metadata["enforcement"] = enforcement == ModelInputTokenEstimateEnforcement.Enforceable
                ? "enforceable"
                : "advisory";
            metadata["confidence"] = confidence.ToString().ToLowerInvariant();
        }

        estimate = new ModelInputTokenEstimate(
            total,
            string.IsNullOrEmpty(estimatorName) ? "no-appended-components" : estimatorName,
            metadata)
        {
            Enforcement = enforcement,
            Confidence = confidence
        };
        return true;
    }

    private static ModelInputTokenEstimateConfidence NormalizeConfidence(
        ModelInputTokenEstimateConfidence confidence)
    {
        return confidence switch
        {
            ModelInputTokenEstimateConfidence.Low => ModelInputTokenEstimateConfidence.Low,
            ModelInputTokenEstimateConfidence.Medium => ModelInputTokenEstimateConfidence.Medium,
            ModelInputTokenEstimateConfidence.High => ModelInputTokenEstimateConfidence.High,
            _ => ModelInputTokenEstimateConfidence.Unspecified
        };
    }
}
