using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    internal ExecutionVerificationCoordinator? VerificationCoordinator { get; set; }

    /// <summary>Evaluates one exact settled verification boundary. Never grants a fresh observation allowance.</summary>
    public Task<ExecutionVerificationAdvanceResult> TryAdvanceVerificationFeedbackAsync(
        ExecutionVerificationAdvanceRequest request, CancellationToken cancellationToken = default) =>
        VerificationCoordinator is { } coordinator
            ? coordinator.AdvanceAsync(request, cancellationToken)
            : Task.FromResult(new ExecutionVerificationAdvanceResult(ExecutionVerificationAdvanceDisposition.Unknown,
                Issues: ["verification.runtime_unavailable"]));

    /// <summary>Reads a durable feedback Run origin, including its current Approval delivery. No dispatch or recovery.</summary>
    public async Task<VerificationFeedbackActivationProof?> GetAgentExecutionVerificationFeedbackAsync(
        AgentExecutionScope scope, string executionId, string feedbackRequestId,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        AgentExecutionSnapshot? snapshot = AgentExecutionStore is null ? null :
            await AgentExecutionStore.GetAsync(scope, executionId, cancellationToken);
        if (snapshot is null || !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot)) return null;
        ExecutionContinuationRecord? operation = snapshot.Continuations.SingleOrDefault(x =>
            x.RequestId == feedbackRequestId && x.Intent == ExecutionContinuationIntent.VerificationFeedback);
        if (operation is null) return null;
        string admissionId = snapshot.Admission?.RunId == operation.Plan.RunId
            ? snapshot.Admission.AdmissionId : operation.Plan.AdmissionId;
        return ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(snapshot, admissionId);
    }
}

public sealed partial class AgentKernelBuilder
{
    private IExecutionOutcomeVerificationProvider? _executionOutcomeVerificationProvider;
    private IExecutionVerifiedOutcomeHost? _executionVerifiedOutcomeHost;

    /// <summary>Registers trusted, bounded evaluation of already durable evidence. No fresh target I/O, Tool, or model calls.</summary>
    public AgentKernelBuilder WithExecutionOutcomeVerificationProvider(IExecutionOutcomeVerificationProvider provider)
    {
        _executionOutcomeVerificationProvider = provider ?? throw new ArgumentNullException(nameof(provider));
        return this;
    }

    /// <summary>Registers the unique Host prepared-request owner, purpose-limited authorization and idempotent completion hooks.</summary>
    public AgentKernelBuilder WithExecutionVerifiedOutcomeHost(IExecutionVerifiedOutcomeHost host)
    {
        _executionVerifiedOutcomeHost = host ?? throw new ArgumentNullException(nameof(host));
        return this;
    }
}
