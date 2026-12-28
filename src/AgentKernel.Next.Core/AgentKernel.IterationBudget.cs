using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    internal ExecutionBudgetCoordinator? BudgetCoordinator { get; set; }
    internal ExecutionBudgetDriver? BudgetDriver { get; set; }
    internal ExecutionDriveObservation? DriveObservation { get; set; }

    /// <summary>Evaluates one exact settled boundary. Submission is not completion or a recovery permit.</summary>
    public Task<ExecutionBudgetAdvanceResult> TryAdvanceBudgetSegmentAsync(ExecutionBudgetAdvanceRequest request,
        CancellationToken cancellationToken = default) => BudgetCoordinator is { } coordinator
        ? coordinator.AdvanceAsync(request, cancellationToken)
        : Task.FromResult(new ExecutionBudgetAdvanceResult(ExecutionBudgetAdvanceDisposition.Unknown,
            Issues: ["budget.runtime_unavailable"]));

    /// <summary>Explicit execution-Host opt-in. Build, reads and diagnostics never start this driver.</summary>
    public Task<ExecutionBudgetDriverStartResult> StartExecutionBudgetDriverAsync(ExecutionBudgetDriverStartRequest request,
        CancellationToken cancellationToken = default) => BudgetDriver is { } driver
        ? driver.StartAsync(request, cancellationToken)
        : Task.FromResult(new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Unavailable));

    /// <summary>Reads exact existing delivery authority without starting or recovering work.</summary>
    public Task<AgentExecutionDriveSnapshot?> GetAgentExecutionDriveSnapshotAsync(AgentExecutionScope scope,
        string executionId, CancellationToken cancellationToken = default) =>
        (DriveObservation ?? throw new InvalidOperationException("Execution store is unavailable."))
        .ReadAsync(scope, executionId, cancellationToken);

    /// <summary>Reads a durable automatic Run origin; supplied projections are never authorization.</summary>
    public async Task<BudgetSegmentActivationProof?> GetAgentExecutionBudgetSegmentAsync(AgentExecutionScope scope,
        string executionId, string segmentRequestId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        AgentExecutionSnapshot? snapshot = AgentExecutionStore is null ? null :
            await AgentExecutionStore.GetAsync(scope, executionId, cancellationToken);
        if (snapshot is null || !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot)) return null;
        ExecutionContinuationRecord? operation = snapshot.Continuations.SingleOrDefault(x =>
            x.RequestId == segmentRequestId && x.Intent == ExecutionContinuationIntent.BudgetSegment);
        if (operation is null) return null;
        string admissionId = snapshot.Admission?.RunId == operation.Plan.RunId
            ? snapshot.Admission.AdmissionId : operation.Plan.AdmissionId;
        return ExecutionIterationBudgetRules.CreateSegmentProof(snapshot, admissionId);
    }
}

public sealed partial class AgentKernelBuilder
{
    private IExecutionContinuationAuthorizationProvider? _executionContinuationAuthorizationProvider;
    private ExecutionBudgetRuntimeBinding? _executionBudgetRuntimeBinding;
    private ExecutionBudgetStorageReadiness? _executionBudgetStorageReadiness;

    public AgentKernelBuilder WithExecutionContinuationAuthorizationProvider(IExecutionContinuationAuthorizationProvider provider)
    {
        _executionContinuationAuthorizationProvider = provider ?? throw new ArgumentNullException(nameof(provider));
        return this;
    }

    public AgentKernelBuilder WithExecutionBudgetRuntimeBinding(ExecutionBudgetRuntimeBinding binding)
    {
        _executionBudgetRuntimeBinding = binding ?? throw new ArgumentNullException(nameof(binding));
        return this;
    }

    /// <summary>Trusted deployment attestation. Does not technically fence an old incompatible binary.</summary>
    public AgentKernelBuilder WithExecutionBudgetStorageReadiness(ExecutionBudgetStorageReadiness readiness)
    {
        _executionBudgetStorageReadiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        return this;
    }
}
