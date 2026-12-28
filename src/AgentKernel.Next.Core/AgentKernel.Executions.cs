using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    /// <summary>Creates identity only. No Run, Job, Approval or Tool is started.</summary>
    public async Task<AgentExecutionWriteResult> CreateAgentExecutionAsync(
        AgentExecutionCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateCreate(request);
        IAgentExecutionStore store = AgentExecutionStore
            ?? throw new InvalidOperationException("AgentExecution store is not configured.");
        ConversationThread? thread = await ThreadStateStore.GetAsync(
            request.PrimaryThreadId, cancellationToken);
        if (thread is null || thread.SessionId != request.Scope.SessionId ||
            thread.AgentId != request.Scope.AgentId)
            return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.NotFound);
        return await store.CreateAsync(request, cancellationToken);
    }

    public Task<AgentExecutionSnapshot?> GetAgentExecutionAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        return AgentExecutionStore is null
            ? Task.FromResult<AgentExecutionSnapshot?>(null)
            : AgentExecutionStore.GetAsync(scope, agentExecutionId, cancellationToken);
    }

    /// <summary>Observes existing authorities only; the result is not a dispatch claim.</summary>
    public Task<AgentExecutionResumePreflightResult> PreflightAgentExecutionResumeAsync(
        AgentExecutionResumePreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionPreflight preflight = new(
            AgentExecutionStore,
            ThreadStateStore,
            AgentExecutionJobStore,
            ApprovalStore,
            AgentExecutionAuthorityToolStore);
        return preflight.InspectAsync(request, cancellationToken);
    }

    public Task<ExecutionAdmissionTransitionResult> TryMarkAgentExecutionAdmissionReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken = default) =>
        RequireExecutionAdmissionCoordinator().TryMarkReadyAsync(request, cancellationToken);

    public Task<ExecutionAdmissionTransitionResult> TryActivateAgentExecutionAdmissionAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken = default) =>
        RequireExecutionAdmissionCoordinator().TryActivateAsync(request, cancellationToken);

    public Task<ExecutionAdmissionTransitionResult> ClassifyAgentExecutionRecoveryAsync(
        ExecutionAdmissionRecoveryRequest request,
        CancellationToken cancellationToken = default) =>
        RequireExecutionAdmissionCoordinator().ClassifyRecoveryAsync(request, cancellationToken);

    private AgentExecutionAdmissionCoordinator RequireExecutionAdmissionCoordinator() =>
        ExecutionAdmissionCoordinator ?? throw new InvalidOperationException(
            "An AgentExecution admission-capable store is not configured.");

    /// <summary>Closes new work admission. It does not release the current activation.</summary>
    public Task<ExecutionAdmissionWriteResult> BeginAgentExecutionHandoffAsync(
        ExecutionHandoffBeginRequest request, CancellationToken cancellationToken = default) =>
        RequireExecutionBoundaryCoordinator().BeginAsync(request, cancellationToken);

    /// <summary>Validates a durable boundary and explicitly publishes its exit receipt.</summary>
    public Task<AgentExecutionBoundaryResult> CommitAgentExecutionBoundaryAsync(
        AgentExecutionBoundaryRequest request, CancellationToken cancellationToken = default) =>
        RequireExecutionBoundaryCoordinator().CommitAsync(request, cancellationToken);

    /// <summary>Retires a yielded handoff after its original waiting authority is satisfied.</summary>
    public Task<AgentExecutionBoundaryResult> AcceptAgentExecutionHandoffAsync(
        ExecutionHandoffAcceptRequest request, CancellationToken cancellationToken = default) =>
        RequireExecutionBoundaryCoordinator().AcceptAsync(request, cancellationToken);

    /// <summary>Revalidates a predecessor boundary before competing for a new admission.</summary>
    public Task<AgentExecutionBoundaryResult> TryReserveAgentExecutionSuccessorAsync(
        ExecutionAdmissionReserveRequest request, CancellationToken cancellationToken = default) =>
        RequireExecutionBoundaryCoordinator().ReserveSuccessorAsync(request, cancellationToken);

    private AgentExecutionBoundaryCoordinator RequireExecutionBoundaryCoordinator() =>
        ExecutionBoundaryCoordinator ?? throw new InvalidOperationException(
            "An AgentExecution boundary-capable store is not configured.");
}
