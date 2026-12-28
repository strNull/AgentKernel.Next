namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Complete runtime persistence surface used by the default kernel composition.
/// </summary>
/// <remarks>
/// This is a host convenience contract, not a storage mandate. Hosts can still wire each
/// store interface separately when they need mixed backends.
/// </remarks>
public interface IAgentRuntimeStore :
    IConversationStore,
    IThreadStateStore,
    IApprovalStore,
    IToolExecutionAuditStore,
    IOrchestrationEventStore,
    IAgentArtifactStore,
    IAgentRunControlStore,
    IAgentRunJobStore,
    IAgentPlanStore,
    IMemoryAccessAuditStore,
    IModelInvocationAuditStore
{
}
