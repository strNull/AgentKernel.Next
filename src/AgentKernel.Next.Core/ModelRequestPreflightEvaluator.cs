using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal static class ModelRequestPreflightEvaluator
{
    public static IReadOnlyList<ToolDefinition> GetModelVisibleTools(
        ModelClientCapabilities capabilities,
        IReadOnlyList<ToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(tools);

        if (tools.Count == 0)
        {
            return tools;
        }

        return capabilities.SupportsToolCalling
            ? tools
            : Array.Empty<ToolDefinition>();
    }

    public static ModelRequestPreflightResult Evaluate(
        ModelClientCapabilities capabilities,
        ModelRequestPreflightRequest request)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);

        bool hasVisionInput = ContainsImageInput(request.Request.Messages);
        bool requiresStructuredOutput = RequiresStructuredOutput(request.Request.ResponseFormat);
        bool requiresToolCalling = request.Request.AvailableTools.Count > 0;
        bool requiresStreaming = request.RequireStreaming;
        ModelContextBudgetSnapshot contextBudget = CreateContextBudget(
            capabilities,
            request.InputTokenEstimate,
            request.ActiveContext,
            request.Request.InputSnapshot);
        List<ModelRequestCompatibilityIssue> issues = new();

        if (hasVisionInput && !capabilities.SupportsVision)
        {
            issues.Add(new ModelRequestCompatibilityIssue(
                ModelRequestCompatibilityIssueCodes.VisionUnsupported,
                $"The configured model '{capabilities.ProviderName}/{capabilities.ModelName}' does not support vision input, but the request contains image message parts."));
        }

        if (requiresStructuredOutput && !capabilities.SupportsStructuredOutput)
        {
            issues.Add(new ModelRequestCompatibilityIssue(
                ModelRequestCompatibilityIssueCodes.StructuredOutputUnsupported,
                $"The configured model '{capabilities.ProviderName}/{capabilities.ModelName}' does not support structured output, but the request requires '{request.Request.ResponseFormat?.Kind}' response format."));
        }

        if (requiresToolCalling && !capabilities.SupportsToolCalling)
        {
            issues.Add(new ModelRequestCompatibilityIssue(
                ModelRequestCompatibilityIssueCodes.ToolCallingUnsupported,
                $"The configured model '{capabilities.ProviderName}/{capabilities.ModelName}' does not support tool calling, but the request exposes tools to the model."));
        }

        if (requiresStreaming && !capabilities.SupportsStreaming)
        {
            issues.Add(new ModelRequestCompatibilityIssue(
                ModelRequestCompatibilityIssueCodes.StreamingUnsupported,
                $"The configured model '{capabilities.ProviderName}/{capabilities.ModelName}' does not support streaming output, but the request requires streaming."));
        }

        if (contextBudget.FitsInputLimit is false)
        {
            issues.Add(new ModelRequestCompatibilityIssue(
                ModelRequestCompatibilityIssueCodes.EstimatedInputTokensExceeded,
                $"The estimated input token accounting value {contextBudget.AccountedInputTokens} exceeds the configured model input limit {contextBudget.MaxInputTokens} for '{capabilities.ProviderName}/{capabilities.ModelName}'.",
                new Dictionary<string, string>
                {
                    ["estimatedInputTokens"] = contextBudget.AccountedInputTokens!.Value.ToString(),
                    ["maxInputTokens"] = contextBudget.MaxInputTokens!.Value.ToString(),
                    ["inputTokenOverage"] = contextBudget.InputTokenOverage!.Value.ToString(),
                    ["estimatorName"] = contextBudget.InputEstimate?.EstimatorName
                        ?? contextBudget.ActiveContext?.Basis.ToString()
                        ?? "unknown"
                }));
        }

        return new ModelRequestPreflightResult(
            capabilities,
            issues.Count == 0,
            hasVisionInput,
            requiresStructuredOutput,
            requiresToolCalling,
            requiresStreaming,
            issues,
            request.Metadata)
        {
            ContextBudget = contextBudget
        };
    }

    private static ModelContextBudgetSnapshot CreateContextBudget(
        ModelClientCapabilities capabilities,
        ModelInputTokenEstimate? inputEstimate,
        ModelActiveContextSnapshot? activeContext,
        ModelInputSnapshot? requestSnapshot)
    {
        int? maxInputTokens = capabilities.MaxInputTokens is > 0
            ? capabilities.MaxInputTokens
            : null;
        int? maxOutputTokens = capabilities.MaxOutputTokens is > 0
            ? capabilities.MaxOutputTokens
            : null;

        if (inputEstimate is not null)
        {
            if (inputEstimate.TokenCount < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(inputEstimate),
                    inputEstimate.TokenCount,
                    "Estimated input token count cannot be negative.");
            }

            if (string.IsNullOrWhiteSpace(inputEstimate.EstimatorName))
            {
                throw new ArgumentException(
                    "Input token estimator name cannot be empty.",
                    nameof(inputEstimate));
            }
        }

        long? accountedInputTokens = activeContext?.EffectiveInputTokens ?? inputEstimate?.TokenCount;
        if (accountedInputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(activeContext),
                accountedInputTokens,
                "Accounted input token count cannot be negative.");
        }

        if (maxInputTokens is null || accountedInputTokens is null)
        {
            return new ModelContextBudgetSnapshot(
                maxInputTokens,
                maxOutputTokens,
                inputEstimate,
                RemainingInputTokens: null,
                InputTokenOverage: null,
                FitsInputLimit: null)
            {
                ActiveContext = activeContext,
                AccountedInputTokens = accountedInputTokens
            };
        }

        long rawOverage = accountedInputTokens.Value - maxInputTokens.Value;
        if (!CanHardEnforce(
                capabilities,
                inputEstimate,
                activeContext,
                requestSnapshot))
        {
            return new ModelContextBudgetSnapshot(
                maxInputTokens,
                maxOutputTokens,
                inputEstimate,
                RemainingInputTokens: (int)Math.Min(int.MaxValue, Math.Max(0L, -rawOverage)),
                InputTokenOverage: (int)Math.Min(int.MaxValue, Math.Max(0L, rawOverage)),
                FitsInputLimit: null)
            {
                ActiveContext = activeContext,
                AccountedInputTokens = accountedInputTokens
            };
        }

        int remainingInputTokens = (int)Math.Min(
            int.MaxValue,
            Math.Max(0L, -rawOverage));
        int inputTokenOverage = (int)Math.Min(
            int.MaxValue,
            Math.Max(0L, rawOverage));
        return new ModelContextBudgetSnapshot(
            maxInputTokens,
            maxOutputTokens,
            inputEstimate,
            remainingInputTokens,
            inputTokenOverage,
            inputTokenOverage == 0)
        {
            ActiveContext = activeContext,
            AccountedInputTokens = accountedInputTokens
        };
    }

    private static bool CanHardEnforce(
        ModelClientCapabilities capabilities,
        ModelInputTokenEstimate? inputEstimate,
        ModelActiveContextSnapshot? activeContext,
        ModelInputSnapshot? requestSnapshot)
    {
        if (activeContext is null)
        {
            return IsEnforceableHighConfidence(inputEstimate);
        }

        return activeContext.Basis switch
        {
            ModelActiveContextBasis.ProviderObserved =>
                activeContext.ObservedBaseline is not null &&
                IsBaselineBoundToCurrentSnapshot(
                    capabilities,
                    activeContext,
                    activeContext.ObservedBaseline,
                    requestSnapshot) &&
                string.Equals(
                    activeContext.InputRevision,
                    activeContext.ObservedBaseline.InputRevision,
                    StringComparison.Ordinal) &&
                activeContext.ObservedBaseline.ComponentCount == requestSnapshot!.Components.Count &&
                activeContext.EffectiveInputTokens == activeContext.ObservedBaseline.InputTokens,
            ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix =>
                activeContext.ObservedBaseline is not null &&
                IsBaselineBoundToCurrentSnapshot(
                    capabilities,
                    activeContext,
                    activeContext.ObservedBaseline,
                    requestSnapshot) &&
                activeContext.ObservedBaseline.ComponentCount >= 0 &&
                activeContext.ObservedBaseline.ComponentCount < requestSnapshot!.Components.Count &&
                IsConsistentEnforceableSuffix(activeContext),
            ModelActiveContextBasis.EstimateOnly =>
                IsConsistentEnforceableFullEstimate(activeContext),
            _ => false
        };
    }

    private static bool IsBaselineBoundToCurrentSnapshot(
        ModelClientCapabilities capabilities,
        ModelActiveContextSnapshot activeContext,
        ModelObservedInputBaseline baseline,
        ModelInputSnapshot? requestSnapshot)
    {
        if (requestSnapshot is null ||
            string.IsNullOrWhiteSpace(activeContext.InputRevision) ||
            string.IsNullOrWhiteSpace(baseline.InputRevision) ||
            string.IsNullOrWhiteSpace(baseline.ProviderName) ||
            string.IsNullOrWhiteSpace(baseline.ModelName) ||
            string.IsNullOrWhiteSpace(baseline.ProjectionVersion) ||
            string.IsNullOrWhiteSpace(requestSnapshot.Revision))
        {
            return false;
        }

        return string.Equals(
                   capabilities.ProviderName,
                   baseline.ProviderName,
                   StringComparison.Ordinal) &&
               string.Equals(
                   capabilities.ModelName,
                   baseline.ModelName,
                   StringComparison.Ordinal) &&
               string.Equals(requestSnapshot.ProviderName, baseline.ProviderName, StringComparison.Ordinal) &&
               string.Equals(requestSnapshot.ModelName, baseline.ModelName, StringComparison.Ordinal) &&
               string.Equals(
                   requestSnapshot.ProjectionVersion,
                   baseline.ProjectionVersion,
                   StringComparison.Ordinal) &&
               string.Equals(
                   requestSnapshot.ProviderConfigurationFingerprint,
                   baseline.ProviderConfigurationFingerprint,
                   StringComparison.Ordinal) &&
               string.Equals(
                   requestSnapshot.Revision,
                   activeContext.InputRevision,
                   StringComparison.Ordinal);
    }

    private static bool IsConsistentEnforceableFullEstimate(ModelActiveContextSnapshot activeContext)
    {
        ModelInputTokenEstimate? fullEstimate = activeContext.FullEstimate;
        return fullEstimate is not null &&
               IsEnforceableHighConfidence(fullEstimate) &&
               activeContext.EffectiveInputTokens == fullEstimate.TokenCount;
    }

    private static bool IsConsistentEnforceableSuffix(ModelActiveContextSnapshot activeContext)
    {
        ModelObservedInputBaseline baseline = activeContext.ObservedBaseline!;
        ModelInputTokenEstimate? suffix = activeContext.EstimatedSuffix;
        if (baseline.InputTokens < 0 ||
            suffix is null ||
            suffix.TokenCount < 0 ||
            baseline.InputTokens > long.MaxValue - suffix.TokenCount ||
            !IsEnforceableHighConfidence(suffix))
        {
            return false;
        }

        return activeContext.EffectiveInputTokens == baseline.InputTokens + suffix.TokenCount;
    }

    private static bool IsEnforceableHighConfidence(ModelInputTokenEstimate? estimate)
    {
        return estimate is
        {
            TokenCount: >= 0,
            Enforcement: ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence: ModelInputTokenEstimateConfidence.High
        } && !string.IsNullOrWhiteSpace(estimate.EstimatorName);
    }

    private static bool ContainsImageInput(IReadOnlyList<MultimodalMessage> messages)
    {
        return messages.Any(message => message.Parts.Any(part => part is ImageMessagePart));
    }

    private static bool RequiresStructuredOutput(ModelResponseFormat? responseFormat)
    {
        return responseFormat is not null &&
               responseFormat.Kind != ModelResponseFormatKind.Text;
    }
}
