namespace AgentKernel.Next.Abstractions;

/// <summary>A trusted Host's goal verdict, not a Tool outcome or a model response.</summary>
public enum AgentExecutionTerminalOutcome { Succeeded, Failed }

/// <summary>Identity of an immutable Host verification record. The digest identifies content;
/// it is neither an authorization signature nor independent Kernel verification of business facts.</summary>
public sealed record AgentExecutionVerificationReference(
    string Authority,
    string Id,
    string Revision,
    string ContentIdentity,
    string Schema = "host-verification-reference-v1")
{
    public const string SupportedSchema = "host-verification-reference-v1";
}

/// <summary>The Host retains the verification record and its exact goal/control version.
/// This immutable statement must come from the trusted control plane, never directly from a model.</summary>
public sealed record AgentExecutionHostVerdict(
    AgentExecutionTerminalOutcome Outcome,
    string GoalAnchorRef,
    AgentExecutionVerificationReference VerificationRef,
    string ReasonCode);

/// <summary>Explicit terminal intent. Persist and retry the complete original request, without
/// refreshing ExpectedExecutionVersion or replacing RequestId after an uncertain response.</summary>
public sealed record AgentExecutionTerminalizationRequest(
    AgentExecutionScope Scope,
    string AgentExecutionId,
    string RequestId,
    long ExpectedExecutionVersion,
    string AcceptedExitReceiptId,
    AgentExecutionHostVerdict HostVerdict);

/// <summary>Immutable child of the original Execution aggregate; not an authority ledger.</summary>
public sealed record AgentExecutionTerminalizationRecord(
    AgentExecutionTerminalizationRequest Request,
    long CommittedExecutionVersion,
    DateTimeOffset CommittedAt);

public enum AgentExecutionTerminalizationDisposition
{
    Committed,
    Idempotent,
    Conflict,
    NeedStop,
    NeedReconciliation,
    NeedVerification,
    Unknown,
    NotFound
}

public sealed record AgentExecutionTerminalizationResult(
    AgentExecutionTerminalizationDisposition Disposition,
    IReadOnlyList<string> Issues,
    AgentExecutionSnapshot? Snapshot = null);

/// <summary>Optional consistent authority domain. Implementations must inspect original authorities
/// and atomically commit the Execution receipt/state/version under their shared mutation boundary.
/// A preflight result or a caller-supplied safety assertion is never a commit permit.</summary>
public interface IAgentExecutionTerminalizationStore : IAgentExecutionStore, IAgentRunJobStore,
    IApprovalStore, IToolExecutionStateStore, IThreadStateStore
{
    Task<AgentExecutionTerminalizationResult> TryTerminalizeAsync(
        AgentExecutionTerminalizationRequest request, CancellationToken cancellationToken = default);
}
