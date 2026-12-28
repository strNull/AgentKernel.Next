namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Durable background job status for an agent workflow run.
/// </summary>
public enum AgentRunJobStatus
{
    Queued = 0,
    Running = 1,
    WaitingForApproval = 2,
    Completed = 3,
    Failed = 4,
    CancelRequested = 5,
    Cancelled = 6,
    SuspendRequested = 7,
    Suspended = 8,
    WaitingForExternalInput = 9
}

/// <summary>
/// Durable background job kind.
/// </summary>
public enum AgentRunJobKind
{
    Run = 0,
    ResumeApproval = 1,
    ResumeExternalInput = 2
}

/// <summary>
/// 后台任务相关 metadata 字段名。
/// </summary>
public static class AgentRunJobMetadataKeys
{
    public const string JobId = "jobId";
    public const string JobKind = "jobKind";
    public const string JobStatus = "jobStatus";
    public const string AgentId = "agentId";
    public const string ThreadId = "threadId";
    public const string Attempt = "attempt";
    public const string OwnerId = "ownerId";
    public const string NextAttemptAtUtc = "nextAttemptAtUtc";
    public const string RecoveryAction = "recoveryAction";
}

/// <summary>
/// Recovery behavior for jobs whose runner lease has expired.
/// </summary>
public enum AgentRunJobRecoveryAction
{
    LeaveUnchanged = 0,
    MarkFailed = 1,
    Requeue = 2
}

/// <summary>
/// Durable background job descriptor.
/// </summary>
public sealed record AgentRunJobDescriptor(
    string JobId,
    AgentRunJobKind Kind,
    AgentRunJobStatus Status,
    string AgentId,
    string SessionId,
    string ThreadId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    string? Error = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? OwnerId = null,
    DateTimeOffset? LeaseUntilUtc = null,
    DateTimeOffset? HeartbeatAtUtc = null,
    DateTimeOffset? NextAttemptAtUtc = null,
    int Attempt = 0);

/// <summary>
/// Immutable identity of one executable job attempt. The attempt is a fencing
/// generation and must be presented together with its owner for lease-bound writes.
/// </summary>
public sealed record AgentRunJobLeaseIdentity(
    string JobId,
    int Attempt,
    string OwnerId)
{
    public static AgentRunJobLeaseIdentity FromDescriptor(AgentRunJobDescriptor job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.JobId) ||
            job.Attempt <= 0 ||
            string.IsNullOrWhiteSpace(job.OwnerId))
        {
            throw new ArgumentException("The job descriptor does not identify an acquired attempt.", nameof(job));
        }

        return new AgentRunJobLeaseIdentity(job.JobId, job.Attempt, job.OwnerId);
    }
}

/// <summary>
/// Host policy for maintaining one acquired job-attempt lease. The kernel owns
/// the renewal mechanism; the host owns these operational timing choices.
/// </summary>
public sealed record AgentRunJobLeaseMaintenancePolicy(
    TimeSpan LeaseDuration,
    TimeSpan HeartbeatInterval,
    TimeSpan TransientFailureRetryInterval)
{
    public static AgentRunJobLeaseMaintenancePolicy CreateDefault(TimeSpan? leaseDuration = null)
    {
        TimeSpan resolvedLeaseDuration = leaseDuration ?? TimeSpan.FromMinutes(5);
        return new AgentRunJobLeaseMaintenancePolicy(
            resolvedLeaseDuration,
            TimeSpan.FromTicks(Math.Max(1, resolvedLeaseDuration.Ticks / 3)),
            TimeSpan.FromTicks(Math.Max(1, resolvedLeaseDuration.Ticks / 12)));
    }
}

/// <summary>
/// Indicates that the authoritative job store rejected a lease renewal because
/// the attempt is no longer the current unexpired owner.
/// </summary>
public sealed class AgentRunJobLeaseOwnershipLostException : InvalidOperationException
{
    public AgentRunJobLeaseOwnershipLostException(
        AgentRunJobLeaseIdentity lease,
        string message)
        : base(message)
    {
        Lease = lease ?? throw new ArgumentNullException(nameof(lease));
    }

    public AgentRunJobLeaseIdentity Lease { get; }
}

/// <summary>
/// Query shape for durable agent run jobs.
/// </summary>
public sealed record AgentRunJobQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    AgentRunJobStatus? Status = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// Policy used to recover jobs that were running under an expired lease.
/// </summary>
public sealed record AgentRunJobRecoveryPolicy(
    AgentRunJobRecoveryAction ExpiredRunningJobAction = AgentRunJobRecoveryAction.MarkFailed,
    DateTimeOffset? NowUtc = null,
    string? Reason = null,
    int Take = 100);

/// <summary>
/// Retry policy for failed durable jobs.
/// </summary>
public sealed record AgentRunJobRetryPolicy(
    int MaxAttempts = 1,
    TimeSpan? InitialDelay = null,
    double BackoffFactor = 2.0,
    TimeSpan? MaxDelay = null);

/// <summary>
/// Serializable payload required to execute a durable agent run job.
/// </summary>
public sealed record AgentRunJobPayload(
    string JobId,
    AgentRunJobKind Kind,
    AgentProfile Agent,
    AgentRunRequest? RunRequest = null,
    ApprovalResumeRequest? ApprovalResumeRequest = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedExternalInputResumeRequest? ExternalInputResumeRequest { get; init; }
}

/// <summary>
/// Request shape for dispatching queued durable jobs.
/// </summary>
public sealed record AgentRunJobDispatchRequest(
    AgentRunJobQuery? Query = null,
    int MaxCount = 100,
    DateTimeOffset? NowUtc = null);

/// <summary>
/// Options for running the durable job scheduler loop.
/// </summary>
public sealed record AgentRunJobSchedulerOptions(
    TimeSpan? PollInterval = null,
    AgentRunJobRecoveryPolicy? RecoveryPolicy = null,
    AgentRunJobQuery? DispatchQuery = null,
    int MaxDispatchCount = 100,
    bool RecoverBeforeDispatch = true);

/// <summary>
/// Result produced by one durable job scheduler tick.
/// </summary>
public sealed record AgentRunJobSchedulerTickResult(
    DateTimeOffset RanAtUtc,
    IReadOnlyList<AgentRunJobDescriptor> RecoveredJobs,
    IReadOnlyList<AgentRunJobDescriptor> DispatchedJobs);

/// <summary>
/// 后台任务提交预检问题的稳定代码。
/// </summary>
public static class AgentRunJobSubmissionPreflightIssueCodes
{
    public const string JobRunnerNotConfigured = "job.submission.jobRunnerNotConfigured";
    public const string RunPreflightFailed = "job.submission.runPreflightFailed";
    public const string ApprovalResumePreflightFailed = "job.submission.approvalResumePreflightFailed";
}

/// <summary>
/// 后台任务提交预检中的单条问题。
/// </summary>
public sealed record AgentRunJobSubmissionPreflightIssue(
    string Code,
    string Message,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 后台任务提交预检结果；不创建任务、不写入任务存储。
/// </summary>
public sealed record AgentRunJobSubmissionPreflightResult(
    AgentRunJobKind Kind,
    AgentProfile Agent,
    bool SupportsJobSubmission,
    AgentRunPreflightResult? RunPreflight = null,
    ApprovalResumePreflightResult? ApprovalResumePreflight = null,
    IReadOnlyList<AgentRunJobSubmissionPreflightIssue>? Issues = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool CanSubmit =>
        SupportsJobSubmission &&
        (Issues is null || Issues.Count == 0) &&
        (RunPreflight is null || RunPreflight.CanRun) &&
        (ApprovalResumePreflight is null || ApprovalResumePreflight.CanResume);
}

/// <summary>
/// 安全后台任务提交结果；预检未通过时不会创建后台任务。
/// </summary>
public sealed record AgentRunJobSubmissionResult(
    AgentRunJobSubmissionPreflightResult Preflight,
    AgentRunJobDescriptor? Job = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool IsSubmitted => Preflight.CanSubmit && Job is not null;
}

/// <summary>
/// 后台任务控制预检中的稳定问题代码。
/// </summary>
public static class AgentRunJobControlPreflightIssueCodes
{
    public const string JobIdRequired = "job.control.jobIdRequired";
    public const string JobRunnerNotConfigured = "job.control.jobRunnerNotConfigured";
    public const string JobNotFound = "job.control.jobNotFound";
    public const string JobAlreadyTerminal = "job.control.jobAlreadyTerminal";
    public const string JobNotControllable = "job.control.jobNotControllable";
    public const string NoControlRequested = "job.control.noControlRequested";
}

/// <summary>
/// Host 在取消或挂起后台任务前提交给 Kernel 的预检请求。
/// </summary>
public sealed record AgentRunJobControlPreflightRequest(
    string JobId,
    AgentRunControlSignalKind Kind,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 后台任务控制预检发现的单个问题。
/// </summary>
public sealed record AgentRunJobControlPreflightIssue(
    string Code,
    string Message,
    string? Detail = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 后台任务控制预检结果；不写入控制信号、不改变任务状态。
/// </summary>
public sealed record AgentRunJobControlPreflightResult(
    AgentRunJobControlPreflightRequest Request,
    bool SupportsJobControl,
    AgentRunJobDescriptor? Job,
    IReadOnlyList<AgentRunJobControlPreflightIssue> Issues,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool CanRequest => SupportsJobControl && Issues.Count == 0;
}

/// <summary>
/// 安全后台任务控制请求结果；预检未通过时不会写入控制信号或改变任务状态。
/// </summary>
public sealed record AgentRunJobControlRequestResult(
    AgentRunJobControlPreflightResult Preflight,
    AgentRunJobDescriptor? Job = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public bool IsAccepted => Preflight.CanRequest && Job is not null;
}

/// <summary>
/// Stores durable job descriptors and completed run results.
/// </summary>
public interface IAgentRunJobStore
{
    /// <summary>
    /// Creates a matching job descriptor and executable payload as one create-only submission.
    /// </summary>
    Task<bool> CreateAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload payload,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor?> GetAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobPayload?> GetPayloadAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor?> TryAcquireAsync(
        string jobId,
        string ownerId,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Renews the exact current attempt. Implementations must throw
    /// <see cref="AgentRunJobLeaseOwnershipLostException"/> when authoritative
    /// state proves that the lease is missing, stale, expired, or owned by another
    /// attempt. Other failures are treated as transient only until the last
    /// successfully observed <see cref="AgentRunJobDescriptor.LeaseUntilUtc"/>.
    /// </summary>
    Task<AgentRunJobDescriptor> RenewLeaseAsync(
        AgentRunJobLeaseIdentity lease,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the result, when present, and transitions the current executable
    /// attempt only if its unexpired lease still matches. Stale attempts cannot write.
    /// </summary>
    Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovers an observed expired attempt only if the stored lease snapshot has not changed.
    /// </summary>
    Task<AgentRunJobDescriptor?> TryRecoverAsync(
        AgentRunJobDescriptor observedExpiredJob,
        AgentRunJobDescriptor recoveredJob,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a host control-request transition only if the observed descriptor is still current.
    /// </summary>
    Task<AgentRunJobDescriptor?> TryRequestControlAsync(
        AgentRunJobDescriptor observedJob,
        AgentRunJobDescriptor requestedJob,
        CancellationToken cancellationToken = default);

    Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Submits and controls durable background agent runs.
/// </summary>
public interface IAgentRunJobRunner
{
    Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor?> GetJobAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default);

    Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor> RequestCancelAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor> RequestSuspendAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<AgentRunJobDescriptor> HeartbeatAsync(
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverAsync(
        AgentRunJobRecoveryPolicy policy,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedAsync(
        AgentRunJobDispatchRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs the host-facing scheduler loop for durable agent jobs.
/// </summary>
public interface IAgentRunJobScheduler
{
    Task<AgentRunJobSchedulerTickResult> RunOnceAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default);

    Task RunAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default);
}
