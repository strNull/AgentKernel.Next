namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Provider-neutral token counts reported after one model response.
/// This contract never carries a preflight estimate and never infers missing values.
/// Relationships between cached/reasoning tokens and their parent totals remain provider-defined.
/// </summary>
public sealed record ModelProviderReportedTokenUsage
{
    public ModelProviderReportedTokenUsage(
        long? InputTokens = null,
        long? CachedInputTokens = null,
        long? CacheWriteInputTokens = null,
        long? OutputTokens = null,
        long? ReasoningTokens = null,
        long? TotalTokens = null)
    {
        ValidateTokenCount(InputTokens, nameof(InputTokens));
        ValidateTokenCount(CachedInputTokens, nameof(CachedInputTokens));
        ValidateTokenCount(CacheWriteInputTokens, nameof(CacheWriteInputTokens));
        ValidateTokenCount(OutputTokens, nameof(OutputTokens));
        ValidateTokenCount(ReasoningTokens, nameof(ReasoningTokens));
        ValidateTokenCount(TotalTokens, nameof(TotalTokens));

        if (InputTokens is null &&
            CachedInputTokens is null &&
            CacheWriteInputTokens is null &&
            OutputTokens is null &&
            ReasoningTokens is null &&
            TotalTokens is null)
        {
            throw new ArgumentException("At least one provider-reported token count is required.");
        }

        this.InputTokens = InputTokens;
        this.CachedInputTokens = CachedInputTokens;
        this.CacheWriteInputTokens = CacheWriteInputTokens;
        this.OutputTokens = OutputTokens;
        this.ReasoningTokens = ReasoningTokens;
        this.TotalTokens = TotalTokens;
    }

    /// <summary>Total model-input tokens reported by the provider, when available.</summary>
    public long? InputTokens { get; }

    /// <summary>
    /// Cached-input tokens reported by the provider.
    /// Whether this is a subset of <see cref="InputTokens"/> is provider-specific.
    /// </summary>
    public long? CachedInputTokens { get; }

    /// <summary>Cache-write input tokens reported by the provider, when available.</summary>
    public long? CacheWriteInputTokens { get; }

    /// <summary>Total output tokens reported by the provider, when available.</summary>
    public long? OutputTokens { get; }

    /// <summary>
    /// Reasoning tokens reported by the provider.
    /// Whether this is included in <see cref="OutputTokens"/> is provider-specific.
    /// </summary>
    public long? ReasoningTokens { get; }

    /// <summary>
    /// Provider-reported total. The Kernel preserves this value and does not recompute it.
    /// </summary>
    public long? TotalTokens { get; }

    private static void ValidateTokenCount(long? tokenCount, string parameterName)
    {
        if (tokenCount < 0)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                tokenCount,
                "Provider-reported token counts cannot be negative.");
        }
    }
}
