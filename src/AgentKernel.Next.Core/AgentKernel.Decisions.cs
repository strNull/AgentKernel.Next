using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    internal AgentDecisionCoordinator? DecisionCoordinator { get; set; }

    /// <summary>
    /// Produces an isolated proposal-only candidate. Does not execute tools, activate a Run,
    /// submit a Job or apply Host business operations. Durable replay depends on the configured store.
    /// </summary>
    public Task<AgentDecisionResult> DecideAsync(AgentDecisionRequest request,
        CancellationToken cancellationToken = default) => DecisionCoordinator?.DecideAsync(request, cancellationToken)
        ?? Task.FromResult(new AgentDecisionResult(AgentDecisionOutcome.Unavailable, Code: "decision.not_configured"));

    /// <summary>Scoped read only; a pending/unknown invocation is never resampled by this method.</summary>
    public Task<AgentDecisionResult> GetDecisionAsync(AgentDecisionKey key,
        CancellationToken cancellationToken = default) => DecisionCoordinator?.GetAsync(key, cancellationToken)
        ?? Task.FromResult(new AgentDecisionResult(AgentDecisionOutcome.Unavailable, Code: "decision.not_configured"));

    /// <summary>Records immutable Host acceptance/rejection only, not execution or business completion.</summary>
    public Task<AgentDecisionResult> ResolveDecisionAsync(AgentDecisionResolutionRequest request,
        CancellationToken cancellationToken = default) => DecisionCoordinator?.ResolveAsync(request, cancellationToken)
        ?? Task.FromResult(new AgentDecisionResult(AgentDecisionOutcome.Unavailable, Code: "decision.not_configured"));
}

public sealed partial class AgentKernelBuilder
{
    private IAgentDecisionStore? _agentDecisionStore;
    private IAgentDecisionPolicy? _agentDecisionPolicy;
    private AgentDecisionValidationProfile? _decisionValidationProfile;
    private IAgentDecisionCandidateValidator? _decisionCandidateValidator;

    /// <summary>Registers the read-only validation rules for requests that explicitly select this profile.</summary>
    public AgentKernelBuilder WithAgentDecisionCandidateValidator(AgentDecisionValidationProfile profile,
        IAgentDecisionCandidateValidator validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        AgentDecisionValidationRules.ValidateProfile(profile);
        if (_decisionCandidateValidator is not null)
            throw new InvalidOperationException("A decision candidate validator is already registered.");
        _decisionValidationProfile = profile;
        _decisionCandidateValidator = validator;
        return this;
    }

    /// <summary>
    /// Opts into the proposal-only decision boundary. The trusted Host supplies access/privacy
    /// policy. InMemory stores do not provide process-restart durability.
    /// Configured model adapters/estimators remain trusted Kernel components: snapshot diagnostic
    /// fields and optional metadata must be content-free. This boundary sanitizes provider errors
    /// and stop reasons; it is not a sandbox for arbitrary third-party adapter code.
    /// </summary>
    public AgentKernelBuilder WithAgentDecisions(IAgentDecisionStore store, IAgentDecisionPolicy policy)
    {
        _agentDecisionStore = store ?? throw new ArgumentNullException(nameof(store));
        _agentDecisionPolicy = policy ?? throw new ArgumentNullException(nameof(policy));
        return this;
    }
}
