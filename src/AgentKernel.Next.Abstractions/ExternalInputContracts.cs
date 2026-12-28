namespace AgentKernel.Next.Abstractions;

/// <summary>
/// The structural kind of external input required before an agent run can continue.
/// </summary>
public enum ExternalInputKind
{
    Any = 0,
    Text = 1,
    Structured = 2,
    FileReference = 3,
    Multimodal = 4
}

/// <summary>
/// Persistence state of an external-input request. This is not a second run state.
/// </summary>
public enum ExternalInputRequestState
{
    Pending = 0,
    Resolving = 1,
    InputApplied = 2,
    Resolved = 3,
    Cancelled = 4
}

public sealed record ExternalInputRequirement(
    ExternalInputKind Kind,
    string? Description = null,
    string? JsonSchema = null,
    IReadOnlyList<string>? AllowedMimeTypes = null,
    int? MinimumItems = null,
    int? MaximumItems = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ExternalInputRequest(
    string RequestId,
    string RunId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string Prompt,
    ExternalInputRequirement Requirement,
    string SourceToolCallId,
    DateTimeOffset CreatedAtUtc,
    WorkflowCheckpoint Checkpoint,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public ModelResponseFormat? ResponseFormat { get; init; }
}

public sealed record ExternalInputResolution(
    string RequestId,
    DateTimeOffset ResolvedAtUtc,
    MultimodalMessage Input,
    string IdempotencyKey,
    string ToolResultMessageId,
    string UserMessageId,
    string Code,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ExternalInputResumeRequest(
    string SessionId,
    string ThreadId,
    string RequestId,
    MultimodalMessage Input,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ExternalInputQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    ExternalInputRequestState? State = null,
    int Take = 100);

public enum ExternalInputResolutionBeginStatus
{
    Started = 0,
    RequestNotFound = 1,
    IdempotentReplay = 2,
    Conflict = 3,
    AlreadyResolved = 4
}

public sealed record ExternalInputResolutionBeginResult(
    ExternalInputResolutionBeginStatus Status,
    ExternalInputRequest? Request = null,
    ExternalInputResolution? Resolution = null,
    ExternalInputRequestState? State = null,
    string? Error = null)
{
    public bool IsStarted => Status == ExternalInputResolutionBeginStatus.Started;
}

public static class ExternalInputResumePreflightIssueCodes
{
    public const string StoreUnavailable = "externalInput.resume.storeUnavailable";
    public const string RequestIdRequired = "externalInput.resume.requestIdRequired";
    public const string RequestNotFound = "externalInput.resume.requestNotFound";
    public const string AlreadyResolved = "externalInput.resume.alreadyResolved";
    public const string IdempotencyKeyRequired = "externalInput.resume.idempotencyKeyRequired";
    public const string IdempotencyConflict = "externalInput.resume.idempotencyConflict";
    public const string SessionMismatch = "externalInput.resume.sessionMismatch";
    public const string ThreadMismatch = "externalInput.resume.threadMismatch";
    public const string AgentMismatch = "externalInput.resume.agentMismatch";
    public const string ThreadNotFound = "externalInput.resume.threadNotFound";
    public const string ThreadStatusMismatch = "externalInput.resume.threadStatusMismatch";
    public const string CheckpointMismatch = "externalInput.resume.checkpointMismatch";
    public const string InputKindMismatch = "externalInput.resume.inputKindMismatch";
    public const string InputRejected = "externalInput.resume.inputRejected";
    public const string IterationLimitReached = "externalInput.resume.iterationLimitReached";
}

public sealed record ExternalInputResumePreflightIssue(
    string Code,
    string Message,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ExternalInputResumePreflightResult(
    AgentProfile Agent,
    ExternalInputResumeRequest Request,
    ExternalInputRequest? PendingRequest,
    ExternalInputResolution? ExistingResolution,
    ConversationThread? Thread,
    WorkflowCheckpoint? LatestCheckpoint,
    IReadOnlyList<ExternalInputResumePreflightIssue> Issues,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool CanResume => Issues.Count == 0;
}

/// <summary>
/// Companion persistence surface for external-input pause and resume.
/// </summary>
public interface IExternalInputStore
{
    Task SaveRequestAsync(
        ExternalInputRequest request,
        CancellationToken cancellationToken = default);

    Task<ExternalInputRequest?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExternalInputRequest>> QueryRequestsAsync(
        ExternalInputQuery query,
        CancellationToken cancellationToken = default);

    Task<ExternalInputResolutionBeginResult> TryBeginResolutionAsync(
        ExternalInputResolution resolution,
        CancellationToken cancellationToken = default);

    Task MarkInputAppliedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task MarkResolvedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<ExternalInputResolution?> GetResolutionAsync(
        string requestId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Additive runtime surface for resuming a run that is waiting for external input.
/// </summary>
public interface IExternalInputResumableAgentRuntime
{
    Task<ExternalInputResumePreflightResult> PreflightResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        CancellationToken cancellationToken = default);

    Task<AgentRunResult> ResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default);
}

public static class ExternalInputMetadataKeys
{
    public const string ExternalInputRequestId = "externalInputRequestId";
    public const string ExternalInputKind = "externalInputKind";
    public const string ResumeAttemptId = "resumeAttemptId";
    public const string SourceToolCallId = "sourceToolCallId";
}

public static class ExternalInputResolutionCodes
{
    public const string InputReceived = "externalInput.inputReceived";
}
