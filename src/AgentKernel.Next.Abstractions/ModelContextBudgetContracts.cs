namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Provider/model-specific estimate of the input tokens required by one model request.
/// This is predictive input accounting, not provider-reported actual usage.
/// </summary>
/// <param name="TokenCount">Estimated input token count for the fully assembled request.</param>
/// <param name="EstimatorName">Stable name of the tokenizer or estimation strategy.</param>
/// <param name="Metadata">Optional estimator diagnostics.</param>
public sealed record ModelInputTokenEstimate(
    int TokenCount,
    string EstimatorName,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// Whether this estimate may participate in a hard preflight decision. The default is
    /// deliberately unspecified so older producers and persisted records do not acquire authority.
    /// </summary>
    public ModelInputTokenEstimateEnforcement Enforcement { get; init; }

    /// <summary>
    /// Typed confidence in the known estimate. This is independent from whether an estimate exists:
    /// a null estimate is unknown, while a non-null low-confidence estimate is a known diagnostic.
    /// </summary>
    public ModelInputTokenEstimateConfidence Confidence { get; init; }
}

/// <summary>
/// Whether a token estimate can be used to enforce a hard preflight limit.
/// </summary>
public enum ModelInputTokenEstimateEnforcement
{
    Unspecified = 0,
    Advisory = 1,
    Enforceable = 2
}

/// <summary>
/// Confidence attached to an estimate when the estimate is known. Unspecified is intentionally
/// distinct from both an unknown estimate (null) and a low-confidence estimate.
/// </summary>
public enum ModelInputTokenEstimateConfidence
{
    Unspecified = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

/// <summary>
/// Optional model-client capability for estimating a fully assembled request's input token count.
/// Returning null means this estimator cannot account for the specific request reliably.
/// </summary>
public interface IModelInputTokenEstimator
{
    ModelInputTokenEstimate? EstimateInputTokens(ModelCompletionRequest request);
}

/// <summary>
/// Provider-wire component category used to prove append-only input evolution.
/// </summary>
public enum ModelInputComponentKind
{
    Tool = 0,
    ResponseFormat = 1,
    Message = 2
}

/// <summary>
/// Defines how a component estimate may participate in incremental context accounting.
/// </summary>
public enum ModelInputComponentEstimateRole
{
    /// <summary>No additive guarantee was supplied.</summary>
    Unspecified = 0,

    /// <summary>
    /// The estimate describes this component in isolation and must not be added to an observed prefix.
    /// </summary>
    Standalone = 1,

    /// <summary>
    /// The estimate is the provider/model-specific marginal cost of appending this component after
    /// all preceding snapshot components and may be summed with adjacent append-marginal estimates.
    /// </summary>
    AppendMarginal = 2
}

/// <summary>
/// Content-free identity and optional estimate for one ordered, provider-visible input component.
/// </summary>
public sealed record ModelInputComponentSnapshot(
    string ComponentId,
    ModelInputComponentKind Kind,
    string Fingerprint,
    ModelInputTokenEstimate? Estimate = null)
{
    /// <summary>
    /// Explicit composition guarantee for <see cref="Estimate"/>. The default is deliberately
    /// non-additive for legacy and third-party snapshot providers.
    /// </summary>
    public ModelInputComponentEstimateRole EstimateRole { get; init; }
}

/// <summary>
/// Versioned identity for the fully projected input that a Provider is prepared to send.
/// Fingerprints identify content without persisting the content itself.
/// </summary>
public sealed record ModelInputSnapshot(
    string ProviderName,
    string ModelName,
    string ProjectionVersion,
    string Revision,
    IReadOnlyList<ModelInputComponentSnapshot> Components,
    ModelInputTokenEstimate? FullEstimate = null,
    string? LastMessageId = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>
    /// Non-secret stable identity for the configured provider deployment/endpoint. This is distinct
    /// from the adapter protocol name and prevents observations crossing provider configurations.
    /// </summary>
    public string? ProviderConfigurationFingerprint { get; init; }
}

/// <summary>
/// Optional Provider capability for creating identity and accounting from its final wire projection.
/// </summary>
public interface IModelInputSnapshotProvider
{
    ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request);
}

/// <summary>
/// Describes the evidence used to account for the currently active model input.
/// </summary>
public enum ModelActiveContextBasis
{
    Unknown = 0,
    EstimateOnly = 1,
    ProviderObserved = 2,
    ProviderObservedBaselinePlusEstimatedSuffix = 3
}

/// <summary>
/// Provider-observed input baseline bound to one exact provider projection revision.
/// </summary>
public sealed record ModelObservedInputBaseline(
    string InputRevision,
    long InputTokens,
    int ComponentCount,
    string ProviderName,
    string ModelName,
    string ProjectionVersion,
    DateTimeOffset ObservedAtUtc,
    string? InvocationId = null,
    int? InvocationAttempt = null)
{
    /// <summary>Provider configuration identity inherited from the observed input snapshot.</summary>
    public string? ProviderConfigurationFingerprint { get; init; }
}

/// <summary>
/// Active-context observation for one request. Provider observation and local estimates remain distinct.
/// </summary>
public sealed record ModelActiveContextSnapshot(
    ModelActiveContextBasis Basis,
    string? InputRevision,
    long? EffectiveInputTokens,
    int? EffectiveInputCapacity,
    ModelInputTokenEstimate? FullEstimate = null,
    ModelObservedInputBaseline? ObservedBaseline = null,
    ModelInputTokenEstimate? EstimatedSuffix = null,
    string? Uncertainty = null);

/// <summary>
/// Provider-neutral snapshot of configured model capacity and predicted input consumption.
/// Unknown capacity or consumption is represented by null rather than a guessed value.
/// </summary>
/// <param name="MaxInputTokens">Configured provider/model input allowance, when known.</param>
/// <param name="MaxOutputTokens">Configured provider/model output limit, when known.</param>
/// <param name="InputEstimate">Optional provider/model-specific input estimate.</param>
/// <param name="RemainingInputTokens">Estimated input capacity remaining, clamped at zero.</param>
/// <param name="InputTokenOverage">Estimated amount over the input allowance, clamped at zero.</param>
/// <param name="FitsInputLimit">Whether the estimate fits; null when capacity or consumption is unknown.</param>
public sealed record ModelContextBudgetSnapshot(
    int? MaxInputTokens,
    int? MaxOutputTokens,
    ModelInputTokenEstimate? InputEstimate,
    int? RemainingInputTokens,
    int? InputTokenOverage,
    bool? FitsInputLimit)
{
    /// <summary>Optional active-context evidence used for capacity accounting.</summary>
    public ModelActiveContextSnapshot? ActiveContext { get; init; }

    /// <summary>
    /// Effective input consumption selected for this preflight. This may be an observed baseline plus
    /// estimated suffix; it is not provider billing usage.
    /// </summary>
    public long? AccountedInputTokens { get; init; }
}
