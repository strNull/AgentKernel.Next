using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    public Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        IAgentRunJobRunner runner = RequireJobRunner();
        EnsureAdmissionAwareRunner(runner, request.Options?.ExecutionAdmission);
        return runner.SubmitRunAsync(agent, request, streamSink, cancellationToken);
    }

    public async Task<AgentRunJobSubmissionResult> TrySubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        AgentRunJobSubmissionPreflightResult preflight = await PreflightSubmitRunAsync(
            agent,
            request,
            cancellationToken);
        if (!preflight.CanSubmit)
        {
            return new AgentRunJobSubmissionResult(preflight);
        }

        AgentRunJobDescriptor job = await SubmitRunAsync(agent, request, streamSink, cancellationToken);
        return new AgentRunJobSubmissionResult(preflight, job);
    }

    public async Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        AgentRunPreflightResult runPreflight = await PreflightRunAsync(
            new AgentRunPreflightRequest(agent, request),
            cancellationToken);
        List<AgentRunJobSubmissionPreflightIssue> issues = CreateJobSubmissionIssues();
        if (!runPreflight.CanRun)
        {
            issues.Add(new AgentRunJobSubmissionPreflightIssue(
                AgentRunJobSubmissionPreflightIssueCodes.RunPreflightFailed,
                "Agent run preflight did not pass."));
        }

        return new AgentRunJobSubmissionPreflightResult(
            AgentRunJobKind.Run,
            agent,
            JobRunner is not null,
            RunPreflight: runPreflight,
            Issues: issues);
    }

    public Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return PreflightSubmitRunAsync(agent, HostAdapter.ToRunRequest(input), cancellationToken);
    }

    public Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        return SubmitRunAsync(agent, HostAdapter.ToRunRequest(input), streamSink, cancellationToken);
    }

    public Task<AgentRunJobSubmissionResult> TrySubmitRunAsync(
        AgentProfile agent,
        AgentHostTurnInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TrySubmitRunAsync(agent, HostAdapter.ToRunRequest(input), streamSink, cancellationToken);
    }

    public Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        IAgentRunJobRunner runner = RequireJobRunner();
        EnsureAdmissionAwareRunner(runner, request.ExecutionAdmission);
        return runner.SubmitResumeApprovalAsync(agent, request, streamSink, cancellationToken);
    }

    public async Task<AgentRunJobSubmissionResult> TrySubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        AgentRunJobSubmissionPreflightResult preflight = await PreflightSubmitResumeApprovalAsync(
            agent,
            request,
            cancellationToken);
        if (!preflight.CanSubmit)
        {
            return new AgentRunJobSubmissionResult(preflight);
        }

        AgentRunJobDescriptor job = await SubmitResumeApprovalAsync(agent, request, streamSink, cancellationToken);
        return new AgentRunJobSubmissionResult(preflight, job);
    }

    public async Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        ApprovalResumePreflightResult approvalPreflight = await PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, request),
            cancellationToken);
        List<AgentRunJobSubmissionPreflightIssue> issues = CreateJobSubmissionIssues();
        if (!approvalPreflight.CanResume)
        {
            issues.Add(new AgentRunJobSubmissionPreflightIssue(
                AgentRunJobSubmissionPreflightIssueCodes.ApprovalResumePreflightFailed,
                "Approval resume preflight did not pass."));
        }

        return new AgentRunJobSubmissionPreflightResult(
            AgentRunJobKind.ResumeApproval,
            agent,
            JobRunner is not null,
            ApprovalResumePreflight: approvalPreflight,
            Issues: issues);
    }

    public Task<AgentRunJobSubmissionPreflightResult> PreflightSubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return PreflightSubmitResumeApprovalAsync(
            agent,
            HostAdapter.ToApprovalResumeRequest(input),
            cancellationToken);
    }

    public Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        return SubmitResumeApprovalAsync(agent, HostAdapter.ToApprovalResumeRequest(input), streamSink, cancellationToken);
    }

    public Task<AgentRunJobSubmissionResult> TrySubmitResumeApprovalAsync(
        AgentProfile agent,
        AgentHostApprovalResumeInput input,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TrySubmitResumeApprovalAsync(
            agent,
            HostAdapter.ToApprovalResumeRequest(input),
            streamSink,
            cancellationToken);
    }

    public Task<AgentRunJobDescriptor?> GetJobAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().GetJobAsync(jobId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().QueryJobsAsync(query, cancellationToken);
    }

    public Task<AgentRunResult?> GetJobResultAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().GetResultAsync(jobId, cancellationToken);
    }

    public async Task<AgentRunJobControlPreflightResult> PreflightJobControlAsync(
        AgentRunJobControlPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        List<AgentRunJobControlPreflightIssue> issues = new();
        if (JobRunner is null)
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.JobRunnerNotConfigured,
                "Background job runner is not configured."));
        }

        if (request.Kind == AgentRunControlSignalKind.None)
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.NoControlRequested,
                "Job-control signal kind is not specified."));
        }

        if (string.IsNullOrWhiteSpace(request.JobId))
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.JobIdRequired,
                "Job id is required before requesting job control."));

            return new AgentRunJobControlPreflightResult(
                request,
                JobRunner is not null,
                null,
                issues,
                request.Metadata);
        }

        AgentRunJobDescriptor? job = null;
        if (JobRunner is not null)
        {
            job = await JobRunner.GetJobAsync(request.JobId, cancellationToken);
        }

        if (JobRunner is not null && job is null)
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.JobNotFound,
                "Background job was not found."));
        }
        else if (job is not null && IsTerminalJobStatus(job.Status))
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.JobAlreadyTerminal,
                "Background job is already in a terminal state.",
                job.Status.ToString()));
        }
        else if (job is not null && !IsActiveControllableJob(job, DateTimeOffset.UtcNow))
        {
            issues.Add(new AgentRunJobControlPreflightIssue(
                AgentRunJobControlPreflightIssueCodes.JobNotControllable,
                "Background job is not in a controllable state.",
                job.Status.ToString()));
        }

        return new AgentRunJobControlPreflightResult(
            request,
            JobRunner is not null,
            job,
            issues,
            request.Metadata);
    }

    public Task<AgentRunJobDescriptor> RequestJobCancelAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().RequestCancelAsync(jobId, reason, cancellationToken);
    }

    public Task<AgentRunJobControlRequestResult> TryRequestJobCancelAsync(
        string jobId,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return TryRequestJobControlAsync(
            jobId,
            AgentRunControlSignalKind.Cancel,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<AgentRunJobDescriptor> RequestJobSuspendAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().RequestSuspendAsync(jobId, reason, cancellationToken);
    }

    public Task<AgentRunJobControlRequestResult> TryRequestJobSuspendAsync(
        string jobId,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return TryRequestJobControlAsync(
            jobId,
            AgentRunControlSignalKind.Suspend,
            reason,
            metadata,
            cancellationToken);
    }

    public Task<AgentRunJobDescriptor> HeartbeatJobAsync(
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().HeartbeatAsync(lease, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverJobsAsync(
        AgentRunJobRecoveryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().RecoverAsync(policy, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedJobsAsync(
        AgentRunJobDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        return RequireJobRunner().DispatchQueuedAsync(request, cancellationToken);
    }

    public Task<AgentRunJobSchedulerTickResult> RunJobSchedulerOnceAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return RequireJobScheduler().RunOnceAsync(options, cancellationToken);
    }

    public Task RunJobSchedulerAsync(
        AgentRunJobSchedulerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return RequireJobScheduler().RunAsync(options, cancellationToken);
    }

    private List<AgentRunJobSubmissionPreflightIssue> CreateJobSubmissionIssues()
    {
        List<AgentRunJobSubmissionPreflightIssue> issues = new();
        if (JobRunner is null)
        {
            issues.Add(new AgentRunJobSubmissionPreflightIssue(
                AgentRunJobSubmissionPreflightIssueCodes.JobRunnerNotConfigured,
                "Background job runner is not configured."));
        }

        return issues;
    }

    private static AgentStreamEvent CreateRunStreamEvent(
        AgentStreamEventKind kind,
        AgentProfile agent,
        string sessionId,
        string? threadId,
        string text,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentStreamEvent(
            Guid.NewGuid().ToString("N"),
            kind,
            DateTimeOffset.UtcNow,
            sessionId,
            threadId,
            agent.AgentId,
            text,
            Metadata: metadata);
    }

    private async Task<AgentRunControlSignal> RequestRunControlAsync(
        string threadId,
        AgentRunControlSignalKind kind,
        string? sessionId,
        string? agentId,
        string? reason,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ArgumentException("Thread id is required.", nameof(threadId));
        }

        string signalId = Guid.NewGuid().ToString("N");
        DateTimeOffset createdAtUtc = DateTimeOffset.UtcNow;
        AgentRunControlSignal signal = new(
            signalId,
            threadId,
            kind,
            createdAtUtc,
            sessionId,
            agentId,
            reason,
            NormalizeRunControlMetadata(metadata, signalId, kind, reason, createdAtUtc));

        await RunControlStore.SignalAsync(signal, cancellationToken);
        return signal;
    }

    private async Task<RunControlRequestResult> TryRequestRunControlAsync(
        string threadId,
        AgentRunControlSignalKind kind,
        string? sessionId,
        string? agentId,
        string? reason,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        RunControlPreflightResult preflight = await PreflightRunControlAsync(
            new RunControlPreflightRequest(threadId, kind, sessionId, agentId, metadata),
            cancellationToken);
        if (!preflight.CanSignal)
        {
            return new RunControlRequestResult(preflight, Metadata: metadata);
        }

        AgentRunControlSignal signal = await RequestRunControlAsync(
            threadId,
            kind,
            sessionId,
            agentId,
            reason,
            metadata,
            cancellationToken);

        return new RunControlRequestResult(preflight, signal, metadata);
    }

    private async Task<AgentRunJobControlRequestResult> TryRequestJobControlAsync(
        string jobId,
        AgentRunControlSignalKind kind,
        string? reason,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        AgentRunJobControlPreflightResult preflight = await PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(jobId, kind, metadata),
            cancellationToken);
        if (!preflight.CanRequest)
        {
            return new AgentRunJobControlRequestResult(preflight, Metadata: metadata);
        }

        AgentRunJobDescriptor job = kind == AgentRunControlSignalKind.Cancel
            ? await RequestJobCancelAsync(jobId, reason, cancellationToken)
            : await RequestJobSuspendAsync(jobId, reason, cancellationToken);

        return new AgentRunJobControlRequestResult(preflight, job, metadata);
    }

    private static bool IsActiveControllableJob(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        return job.Status == AgentRunJobStatus.Running &&
               job.Attempt > 0 &&
               !string.IsNullOrWhiteSpace(job.OwnerId) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static IReadOnlyDictionary<string, string> NormalizeRunControlMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string signalId,
        AgentRunControlSignalKind kind,
        string? reason,
        DateTimeOffset requestedAtUtc)
    {
        Dictionary<string, string> normalized = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentRunControlMetadataKeys.ControlSignalId] = signalId,
            [AgentRunControlMetadataKeys.ControlSignalKind] = kind.ToString(),
            [AgentRunControlMetadataKeys.RequestedAtUtc] = requestedAtUtc.ToString("O")
        };

        if (!string.IsNullOrWhiteSpace(reason))
        {
            normalized[AgentRunControlMetadataKeys.Reason] = reason;
        }

        if (metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in metadata)
            {
                if (!normalized.ContainsKey(pair.Key))
                {
                    normalized[pair.Key] = pair.Value;
                }
            }
        }

        return normalized;
    }

    private IAgentRunJobRunner RequireJobRunner()
    {
        return JobRunner ?? throw new InvalidOperationException("Agent run job runner is not configured.");
    }

    private static void EnsureAdmissionAwareRunner(
        IAgentRunJobRunner runner,
        AgentExecutionActivationFence? fence)
    {
        if (fence is not null && runner is not DefaultAgentRunJobRunner)
            throw new InvalidOperationException(
                "The configured Job runner does not implement the Kernel AgentExecution admission gate.");
    }

    private IMemoryIngestionPipeline RequireMemoryIngestionPipeline()
    {
        return MemoryIngestionPipeline ?? throw new InvalidOperationException("Memory ingestion pipeline is not configured.");
    }

    private IVectorMemoryStore RequireVectorMemoryStore()
    {
        return VectorMemoryStore ?? throw new InvalidOperationException("Vector memory store is not configured.");
    }

    private IMemoryAccessAuditStore RequireMemoryAccessAuditStore()
    {
        return MemoryAccessAuditStore ?? throw new InvalidOperationException("Memory access audit store is not configured.");
    }

    private IToolExecutionAuditStore RequireToolExecutionAuditStore()
    {
        return ToolExecutionAuditStore ?? throw new InvalidOperationException("Tool execution audit store is not configured.");
    }

    private IModelInvocationAuditStore RequireModelInvocationAuditStore()
    {
        return ModelInvocationAuditStore ?? throw new InvalidOperationException("Model invocation audit store is not configured.");
    }

    private IAgentArtifactStore RequireArtifactStore()
    {
        return ArtifactStore ?? throw new InvalidOperationException("Agent artifact store is not configured.");
    }

    private IOrchestrationEventStore RequireOrchestrationEventStore()
    {
        return OrchestrationEventStore ?? throw new InvalidOperationException("Orchestration event store is not configured.");
    }

    private IAgentRunJobScheduler RequireJobScheduler()
    {
        return JobScheduler ?? throw new InvalidOperationException("Agent run job scheduler is not configured.");
    }
}
