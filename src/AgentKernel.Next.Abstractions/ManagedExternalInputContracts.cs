using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Explicit Start-only enrollment. TextV1 supports model-issued Text input only.</summary>
public sealed record ManagedExternalInputPolicy(string Schema)
{
    public static ManagedExternalInputPolicy TextV1 { get; } = new("managed-external-input-text-v1");
}

/// <summary>Immutable response content. This is input data, not an execution permission or a new goal.</summary>
public sealed record ManagedExternalInputSubmission(string RequestId, string CheckpointId,
    string CheckpointDigest, string SourceToolCallId, string Text)
{
    public override string ToString() => nameof(ManagedExternalInputSubmission);
}

/// <summary>Durable delivery payload for the original Run and a new fenced activation.</summary>
public sealed record ManagedExternalInputResumeRequest(string SessionId, string ThreadId,
    ManagedExternalInputSubmission Submission)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionActivationFence? ExecutionAdmission { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackPolicy? VerificationFeedbackPolicy { get; init; }
    public override string ToString() => nameof(ManagedExternalInputResumeRequest);
}

public sealed record ManagedExternalInputState(ManagedExternalInputPolicy Policy,
    IReadOnlyList<ManagedExternalInputRecord> Requests);

/// <summary>The single managed input authority within the Execution aggregate.</summary>
public sealed record ManagedExternalInputRecord(ExternalInputRequest Request, string RequestIdentity,
    string SourceAdmissionId, long SourceAdmissionGeneration, string SourceActivationId,
    string CheckpointDigest, ManagedExternalInputResponse? Response = null)
{
    public override string ToString() => nameof(ManagedExternalInputRecord);
}

/// <summary>Proves immutable input acceptance/application only. Job/Run outcomes remain separate authority.</summary>
public sealed record ManagedExternalInputResponse(string ContinuationRequestId, string PayloadIdentity,
    ManagedExternalInputSubmission Submission, string ToolResultMessageId, string UserMessageId,
    DateTimeOffset AcceptedAtUtc, bool InputApplied = false)
{
    public override string ToString() => nameof(ManagedExternalInputResponse);
}

public sealed record ManagedExternalInputWaitRequest(AgentExecutionScope Scope,
    ExecutionBoundaryFence Fence, ExternalInputRequest Request)
{
    public AgentRunJobLeaseIdentity? JobLease { get; init; }
    public string CheckpointDigest { get; init; } = string.Empty;
    public override string ToString() => nameof(ManagedExternalInputWaitRequest);
}

public sealed record ManagedExternalInputApplyRequest(AgentExecutionScope Scope,
    string AgentExecutionId, string ContinuationRequestId, AgentExecutionActivationFence Activation,
    AgentRunJobLeaseIdentity JobLease);

public enum ManagedExternalInputWriteDisposition { Stored, Idempotent, Applied, Conflict, NotFound, Unavailable }

public sealed record ManagedExternalInputWriteResult(ManagedExternalInputWriteDisposition Disposition,
    ManagedExternalInputRecord? Input = null, AgentExecutionSnapshot? Snapshot = null);

/// <summary>Optional joint capability. Implementations share the original Execution/Job mutation fences.
/// This surface does not grant Tool authority or permission to retry an entered delivery.</summary>
public interface IAgentExecutionExternalInputStore : IAgentExecutionContinuationStore, IAgentExecutionJobBoundaryStore
{
    Task<ManagedExternalInputWriteResult> SaveManagedExternalInputRequestAsync(
        ManagedExternalInputWaitRequest request, CancellationToken cancellationToken = default);
    Task<ManagedExternalInputRecord?> GetManagedExternalInputAsync(AgentExecutionScope scope,
        string executionId, string requestId, CancellationToken cancellationToken = default);
    Task<ExecutionContinuationWriteResult> TryBindManagedExternalInputContinuationAsync(
        ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default);
    Task<ManagedExternalInputWriteResult> ApplyManagedExternalInputAsync(
        ManagedExternalInputApplyRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Optional fenced managed runtime capability, separate from ordinary synchronous resume.</summary>
public interface IManagedExternalInputWorkflowRuntime
{
    Task<AgentRunResult> ResumeManagedExternalInputAsync(AgentProfile agent,
        ManagedExternalInputResumeRequest request, IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional delivery capability; submission means durable Job only.</summary>
public interface IManagedExternalInputJobRunner
{
    Task<AgentRunJobDescriptor> SubmitResumeExternalInputAsync(AgentProfile agent,
        ManagedExternalInputResumeRequest request, IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);
}
