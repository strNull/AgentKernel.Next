using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ModelActiveContextReconcilerTests
{
    [Fact]
    public void Create_UsesObservedBaselinePlusDirectlyEstimatedSuffixForExactPrefix()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("tool:0", ModelInputComponentKind.Tool, "tool-a", 5),
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 42, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            CreateComponent("tool:0", ModelInputComponentKind.Tool, "tool-a", 5),
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10),
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", 7));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix, result.Basis);
        Assert.Equal(49, result.EffectiveInputTokens);
        Assert.Equal(7, result.EstimatedSuffix?.TokenCount);
        Assert.Equal(42, result.ObservedBaseline?.InputTokens);
        Assert.Equal("baseline", result.ObservedBaseline?.InputRevision);
        Assert.Equal(100, result.EffectiveInputCapacity);
    }

    [Fact]
    public void Create_FallsBackToFullEstimateWhenProviderPrefixDoesNotMatch()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-changed", 12));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Equal(12, result.EffectiveInputTokens);
        Assert.Null(result.ObservedBaseline);
        Assert.Null(result.EstimatedSuffix);
    }

    [Fact]
    public void Create_KeepsUnknownDistinctFromZeroWhenInputCannotBeEstimated()
    {
        ModelInputSnapshot snapshot = new(
            "provider",
            "model",
            "projection-v1",
            "image-input",
            new[]
            {
                new ModelInputComponentSnapshot(
                    "message:0",
                    ModelInputComponentKind.Message,
                    "image",
                    Estimate: null)
            });

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            snapshot,
            fullEstimate: null,
            baseline: null,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.Unknown, result.Basis);
        Assert.Null(result.EffectiveInputTokens);
    }

    [Fact]
    public void Create_ReusesObservedImagePrefixWhenAppendedSuffixIsEstimable()
    {
        ModelInputSnapshot baselineSnapshot = new(
            "provider",
            "model",
            "projection-v1",
            "image-baseline",
            new[]
            {
                new ModelInputComponentSnapshot(
                    "message:0",
                    ModelInputComponentKind.Message,
                    "image",
                    Estimate: null)
            });
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 42, DateTimeOffset.UtcNow);
        ModelInputTokenEstimate suffixEstimate = new(
            7,
            "image-suffix-estimator",
            new Dictionary<string, string>
            {
                ["uncertainty"] = "coarse-heuristic",
                ["enforcement"] = "advisory"
            })
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
        ModelInputSnapshot currentSnapshot = new(
            "provider",
            "model",
            "projection-v1",
            "image-plus-text",
            new[]
            {
                baselineSnapshot.Components[0],
                new ModelInputComponentSnapshot(
                    "message:1",
                    ModelInputComponentKind.Message,
                    "text",
                    suffixEstimate)
                {
                    EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
                }
            });

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            fullEstimate: null,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix, result.Basis);
        Assert.Equal(49, result.EffectiveInputTokens);
        Assert.Equal(7, result.EstimatedSuffix?.TokenCount);
        Assert.Equal("advisory", result.EstimatedSuffix?.Metadata?["enforcement"]);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, result.EstimatedSuffix?.Confidence);
    }

    [Fact]
    public void Create_UsesProviderObservationForIdenticalInputRevision()
    {
        ModelInputSnapshot snapshot = CreateSnapshot(
            "same",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(snapshot, 33, DateTimeOffset.UtcNow);

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            snapshot,
            snapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.ProviderObserved, result.Basis);
        Assert.Equal(33, result.EffectiveInputTokens);
        Assert.Equal(0, result.EstimatedSuffix?.TokenCount);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Enforceable, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.High, result.EstimatedSuffix?.Confidence);
        Assert.Null(result.Uncertainty);
    }

    [Fact]
    public void Create_MixedSuffixAuthorityBecomesAdvisoryWithWeakestConfidence()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputTokenEstimate enforceableHigh = new(7, "verified-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = ModelInputTokenEstimateConfidence.High
        };
        ModelInputTokenEstimate advisoryLow = new(3, "heuristic-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            baselineSnapshot.Components[0],
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", enforceableHigh),
            CreateComponent("message:2", ModelInputComponentKind.Message, "message-c", advisoryLow));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix, result.Basis);
        Assert.Equal(60, result.EffectiveInputTokens);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, result.EstimatedSuffix?.Confidence);
    }

    [Fact]
    public void Create_AllEnforceableHighSuffixRemainsEnforceableHigh()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputTokenEstimate first = new(7, "verified-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = ModelInputTokenEstimateConfidence.High
        };
        ModelInputTokenEstimate second = new(3, "verified-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = ModelInputTokenEstimateConfidence.High
        };
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            baselineSnapshot.Components[0],
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", first),
            CreateComponent("message:2", ModelInputComponentKind.Message, "message-c", second));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelInputTokenEstimateEnforcement.Enforceable, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.High, result.EstimatedSuffix?.Confidence);
    }

    [Fact]
    public void Create_UndefinedSuffixConfidenceDegradesToUnspecified()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputTokenEstimate estimate = new(7, "future-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = (ModelInputTokenEstimateConfidence)999
        };
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            baselineSnapshot.Components[0],
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", estimate));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelInputTokenEstimateEnforcement.Enforceable, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Unspecified, result.EstimatedSuffix?.Confidence);
    }

    [Fact]
    public void Create_MetadataCannotAuthorizeSuffixEstimate()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputTokenEstimate metadataOnly = new(
            7,
            "metadata-only-estimator",
            new Dictionary<string, string>
            {
                ["enforcement"] = "exact",
                ["confidence"] = "high"
            });
        ModelInputSnapshot currentSnapshot = CreateSnapshot(
            "current",
            baselineSnapshot.Components[0],
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", metadataOnly));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, result.EstimatedSuffix?.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Unspecified, result.EstimatedSuffix?.Confidence);
    }

    [Fact]
    public void Create_DoesNotTreatDifferentRevisionAsIdenticalObservation()
    {
        ModelInputComponentSnapshot component =
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10);
        ModelInputSnapshot baselineSnapshot = CreateSnapshot("baseline-revision", component);
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 33, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = CreateSnapshot("different-revision", component);

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Equal(10, result.EffectiveInputTokens);
        Assert.Null(result.ObservedBaseline);
        Assert.Null(result.EstimatedSuffix);
    }

    [Fact]
    public void Create_DoesNotReuseObservedBaselineWhenSuffixEstimateViolatesContract()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = new(
            "provider",
            "model",
            "projection-v1",
            "current",
            new[]
            {
                CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10),
                new ModelInputComponentSnapshot(
                    "message:1",
                    ModelInputComponentKind.Message,
                    "invalid",
                    new ModelInputTokenEstimate(-1, string.Empty))
            },
            new ModelInputTokenEstimate(12, "valid-full-estimator"));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Equal(12, result.EffectiveInputTokens);
        Assert.Null(result.ObservedBaseline);
    }

    [Fact]
    public void Create_DoesNotAddStandaloneComponentEstimateToObservedPrefix()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputComponentSnapshot standaloneSuffix = new(
            "message:1",
            ModelInputComponentKind.Message,
            "message-b",
            new ModelInputTokenEstimate(7, "standalone-estimator"))
        {
            EstimateRole = ModelInputComponentEstimateRole.Standalone
        };
        ModelInputSnapshot currentSnapshot = new(
            "provider",
            "model",
            "projection-v1",
            "current",
            baselineSnapshot.Components.Append(standaloneSuffix).ToArray(),
            new ModelInputTokenEstimate(19, "full-estimator"));

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Equal(19, result.EffectiveInputTokens);
        Assert.Null(result.ObservedBaseline);
        Assert.Null(result.EstimatedSuffix);
    }

    [Fact]
    public void Create_DoesNotReuseObservedBaselineAcrossProviderConfigurations()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10)) with
        {
            ProviderConfigurationFingerprint = "provider-config-a"
        };
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = (CreateSnapshot(
            "current",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10),
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", 7))) with
        {
            ProviderConfigurationFingerprint = "provider-config-b"
        };

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Null(result.ObservedBaseline);
        Assert.Null(result.EstimatedSuffix);
    }

    [Fact]
    public void Create_DoesNotReuseObservedBaselineAcrossModels()
    {
        ModelInputSnapshot baselineSnapshot = CreateSnapshot(
            "baseline",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ObservedModelInputBaseline baseline = new(baselineSnapshot, 50, DateTimeOffset.UtcNow);
        ModelInputSnapshot currentSnapshot = (CreateSnapshot(
            "current",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10),
            CreateComponent("message:1", ModelInputComponentKind.Message, "message-b", 7))) with
        {
            ModelName = "different-model"
        };

        ModelActiveContextSnapshot result = ModelActiveContextReconciler.Create(
            currentSnapshot,
            currentSnapshot.FullEstimate,
            baseline,
            effectiveInputCapacity: 100);

        Assert.Equal(ModelActiveContextBasis.EstimateOnly, result.Basis);
        Assert.Null(result.ObservedBaseline);
        Assert.Null(result.EstimatedSuffix);
    }

    [Fact]
    public void TryCreateObservedBaseline_ReturnsNullWhenProviderInputUsageIsMissing()
    {
        ModelInputSnapshot snapshot = CreateSnapshot(
            "request",
            CreateComponent("message:0", ModelInputComponentKind.Message, "message-a", 10));
        ModelCompletionResponse response = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
            Array.Empty<ToolCall>())
        {
            InputSnapshot = snapshot,
            ProviderReportedUsage = new ModelProviderReportedTokenUsage(OutputTokens: 3)
        };

        Assert.Null(ModelActiveContextReconciler.TryCreateObservedBaseline(response));
    }

    private static ModelInputSnapshot CreateSnapshot(
        string revision,
        params ModelInputComponentSnapshot[] components)
    {
        int total = components.Sum(component => component.Estimate?.TokenCount ?? 0);
        return new ModelInputSnapshot(
            "provider",
            "model",
            "projection-v1",
            revision,
            components,
            new ModelInputTokenEstimate(total, "test-estimator"));
    }

    private static ModelInputComponentSnapshot CreateComponent(
        string componentId,
        ModelInputComponentKind kind,
        string fingerprint,
        int tokens)
    {
        return CreateComponent(
            componentId,
            kind,
            fingerprint,
            new ModelInputTokenEstimate(tokens, "test-estimator"));
    }

    private static ModelInputComponentSnapshot CreateComponent(
        string componentId,
        ModelInputComponentKind kind,
        string fingerprint,
        ModelInputTokenEstimate estimate)
    {
        return new ModelInputComponentSnapshot(
            componentId,
            kind,
            fingerprint,
            estimate)
        {
            EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
        };
    }
}
