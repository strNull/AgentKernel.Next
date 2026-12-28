using AgentKernel.Next.Abstractions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default in-process background job runner for agent workflow runs.
/// </summary>
public sealed class DefaultAgentRunJobRunner : IAgentRunJobRunner, IManagedExternalInputJobRunner, IAsyncDisposable
{
    private readonly IAgentOrchestrator _orchestrator;
    private readonly IAgentRunJobStore _jobStore;
    private IToolExecutionStateStore? _toolExecutionStore;
    private readonly IAgentRunControlStore _runControlStore;
    private readonly ILogger<DefaultAgentRunJobRunner> _logger;
    private readonly IOrchestrationEventRecorder _eventRecorder;
    private readonly string _ownerId;
    private readonly AgentRunJobLeaseMaintenancePolicy _leaseMaintenancePolicy;
    private readonly AgentRunJobRetryPolicy _retryPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _activeExecutionsGate = new();
    private readonly HashSet<Task> _activeExecutions = new();
    private readonly CancellationTokenSource _shutdownSource = new();
    private int _activeAdmissions;
    private TaskCompletionSource? _admissionsDrainedSource;
    private bool _shutdownStarted;
    private Task? _shutdownTask;
    private AgentExecutionAdmissionCoordinator? _executionAdmissionCoordinator;
    private AgentExecutionBoundaryCoordinator? _executionBoundaryCoordinator;
    private Func<AgentExecutionScope, string, Task>? _executionBudgetCompletion;

    public DefaultAgentRunJobRunner(
        IAgentOrchestrator orchestrator,
        IAgentRunJobStore jobStore,
        IAgentRunControlStore? runControlStore = null,
        ILogger<DefaultAgentRunJobRunner>? logger = null,
        string? ownerId = null,
        TimeSpan? leaseDuration = null,
        AgentRunJobRetryPolicy? retryPolicy = null,
        IOrchestrationEventRecorder? orchestrationEventRecorder = null)
        : this(
            orchestrator,
            jobStore,
            runControlStore,
            logger,
            ownerId,
            retryPolicy,
            orchestrationEventRecorder,
            AgentRunJobLeaseMaintenancePolicy.CreateDefault(leaseDuration),
            TimeProvider.System)
    {
    }

    internal DefaultAgentRunJobRunner(
        IAgentOrchestrator orchestrator,
        IAgentRunJobStore jobStore,
        IAgentRunControlStore? runControlStore,
        ILogger<DefaultAgentRunJobRunner>? logger,
        string? ownerId,
        AgentRunJobRetryPolicy? retryPolicy,
        IOrchestrationEventRecorder? orchestrationEventRecorder,
        AgentRunJobLeaseMaintenancePolicy leaseMaintenancePolicy,
        TimeProvider timeProvider,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _jobStore = jobStore ?? throw new ArgumentNullException(nameof(jobStore));
        _toolExecutionStore = jobStore as IToolExecutionStateStore;
        _runControlStore = runControlStore ?? NullAgentRunControlStore.Instance;
        _logger = logger ?? NullLogger<DefaultAgentRunJobRunner>.Instance;
        _eventRecorder = orchestrationEventRecorder ?? NullOrchestrationEventRecorder.Instance;
        _ownerId = string.IsNullOrWhiteSpace(ownerId) ? Guid.NewGuid().ToString("N") : ownerId;
        _leaseMaintenancePolicy = ValidateLeaseMaintenancePolicy(leaseMaintenancePolicy);
        _retryPolicy = retryPolicy ?? new AgentRunJobRetryPolicy();
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _delayAsync = delayAsync ?? ((delay, cancellationToken) =>
            Task.Delay(delay, _timeProvider, cancellationToken));
    }

    public async Task<AgentRunJobDescriptor> SubmitRunAsync(
        AgentProfile agent,
        AgentRunRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;

        string threadId = string.IsNullOrWhiteSpace(request.ThreadId)
            ? Guid.NewGuid().ToString("N")
            : request.ThreadId;
        string jobId = string.IsNullOrWhiteSpace(request.Options?.RunId)
            ? Guid.NewGuid().ToString("N")
            : request.Options.RunId;
        AgentRunOptions resolvedOptions = (request.Options ?? new AgentRunOptions()) with
        {
            RunId = jobId
        };
        AgentRunRequest resolvedRequest = request with
        {
            ThreadId = threadId,
            Options = resolvedOptions
        };
        ExecutionAdmissionWriteOutcome? entryOutcome = await EnterRunExecutionAdmissionAsync(
            agent, resolvedRequest, operationToken);
        AgentRunJobDescriptor job = CreateJob(jobId, AgentRunJobKind.Run, agent, resolvedRequest.SessionId, threadId, request.Options?.Metadata);
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: resolvedRequest,
            Metadata: request.Options?.Metadata)
        { VerificationFeedbackRef = resolvedRequest.Options?.VerificationFeedbackRef };

        if (!await _jobStore.CreateAsync(job, payload, operationToken))
        {
            if (entryOutcome == ExecutionAdmissionWriteOutcome.Idempotent)
            {
                AgentRunJobDescriptor? existing = await _jobStore.GetAsync(job.JobId, operationToken);
                AgentRunJobPayload? existingPayload = await _jobStore.GetPayloadAsync(job.JobId, operationToken);
                if (existing is not null && existingPayload is not null &&
                    JobPayloadMatches(existingPayload, payload))
                    return existing;
            }
            throw new InvalidOperationException($"Agent run job '{job.JobId}' already exists.");
        }
        await TryRecordJobEventAsync(OrchestrationEventType.JobQueued, job, "Agent run job queued.", operationToken);
        // If shutdown closed execution admission after the durable create, the job
        // intentionally remains queued for a later runner instead of becoming an
        // untracked local execution.
        StartDetachedExecution(() => ExecutePayloadJobAsync(job, payload, streamSink));
        return job;
    }

    public async Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;

        string jobId = request.ExecutionAdmission is null
            ? Guid.NewGuid().ToString("N")
            : CreateApprovalResumeJobId(
                request.ExecutionAdmission,
                request.SessionId,
                agent.AgentId,
                request.ThreadId);
        ExecutionAdmissionWriteOutcome? entryOutcome = await EnterApprovalExecutionAdmissionAsync(
            agent, request, jobId, operationToken);
        AgentRunJobDescriptor job = CreateJob(
            jobId,
            AgentRunJobKind.ResumeApproval,
            agent,
            request.SessionId,
            request.ThreadId,
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ApprovalId] = request.ApprovalId });
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            ApprovalResumeRequest: request,
            Metadata: job.Metadata)
        { VerificationFeedbackRef = request.VerificationFeedbackRef };

        if (!await _jobStore.CreateAsync(job, payload, operationToken))
        {
            if (entryOutcome == ExecutionAdmissionWriteOutcome.Idempotent)
            {
                AgentRunJobDescriptor? existing = await _jobStore.GetAsync(job.JobId, operationToken);
                AgentRunJobPayload? existingPayload = await _jobStore.GetPayloadAsync(job.JobId, operationToken);
                if (existing is not null && existingPayload is not null &&
                    JobPayloadMatches(existingPayload, payload))
                    return existing;
            }
            throw new InvalidOperationException($"Agent run job '{job.JobId}' already exists.");
        }
        await TryRecordJobEventAsync(OrchestrationEventType.JobQueued, job, "Agent approval resume job queued.", operationToken);
        // See SubmitRunAsync: a create admitted before shutdown may safely remain
        // durable and queued when local execution admission has already closed.
        StartDetachedExecution(() => ExecutePayloadJobAsync(job, payload, streamSink));
        return job;
    }

    public async Task<AgentRunJobDescriptor> SubmitResumeExternalInputAsync(
        AgentProfile agent,
        ManagedExternalInputResumeRequest request,
        IAgentStreamSink? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;

        if (request.ExecutionAdmission is null || _orchestrator is not IManagedExternalInputWorkflowRuntime)
            throw new InvalidOperationException("Managed external input requires a fenced, supported runtime.");
        string jobId = CreateExternalInputResumeJobId(
                request.ExecutionAdmission,
                request.SessionId,
                agent.AgentId,
                request.ThreadId);
        ExecutionAdmissionWriteOutcome? entryOutcome = await EnterExternalInputExecutionAdmissionAsync(
            agent, request, jobId, operationToken);
        AgentRunJobDescriptor job = CreateJob(
            jobId,
            AgentRunJobKind.ResumeExternalInput,
            agent,
            request.SessionId,
            request.ThreadId,
            new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ExternalInputRequestId] = request.Submission.RequestId });
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            Metadata: job.Metadata)
        { ExternalInputResumeRequest = request, VerificationFeedbackRef = request.VerificationFeedbackRef };

        if (!await _jobStore.CreateAsync(job, payload, operationToken))
        {
            if (entryOutcome == ExecutionAdmissionWriteOutcome.Idempotent)
            {
                AgentRunJobDescriptor? existing = await _jobStore.GetAsync(job.JobId, operationToken);
                AgentRunJobPayload? existingPayload = await _jobStore.GetPayloadAsync(job.JobId, operationToken);
                if (existing is not null && existingPayload is not null &&
                    JobPayloadMatches(existingPayload, payload))
                    return existing;
            }
            throw new InvalidOperationException($"Agent run job '{job.JobId}' already exists.");
        }
        await TryRecordJobEventAsync(OrchestrationEventType.JobQueued, job, "Agent external input resume job queued.", operationToken);
        // See SubmitRunAsync: a create admitted before shutdown may safely remain
        // durable and queued when local execution admission has already closed.
        StartDetachedExecution(() => ExecutePayloadJobAsync(job, payload, streamSink));
        return job;
    }

    public Task<AgentRunJobDescriptor?> GetJobAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return _jobStore.GetAsync(jobId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default)
    {
        return _jobStore.QueryAsync(query, cancellationToken);
    }

    public Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        return _jobStore.GetResultAsync(jobId, cancellationToken);
    }

    public Task<AgentRunJobDescriptor> RequestCancelAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return RequestControlAsync(jobId, AgentRunControlSignalKind.Cancel, AgentRunJobStatus.CancelRequested, reason, cancellationToken);
    }

    public Task<AgentRunJobDescriptor> RequestSuspendAsync(
        string jobId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return RequestControlAsync(jobId, AgentRunControlSignalKind.Suspend, AgentRunJobStatus.SuspendRequested, reason, cancellationToken);
    }

    public async Task<AgentRunJobDescriptor> HeartbeatAsync(
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        using AdmissionRegistration admission = EnterMutationAdmission();
        if (!string.Equals(lease.OwnerId, _ownerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Lease owner '{lease.OwnerId}' does not match runner '{_ownerId}'.");
        }

        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        return await _jobStore.RenewLeaseAsync(
            lease,
            _leaseMaintenancePolicy.LeaseDuration,
            _timeProvider.GetUtcNow(),
            operationCancellation.Token);
    }

    public async Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverAsync(
        AgentRunJobRecoveryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;
        if (policy.ExpiredRunningJobAction == AgentRunJobRecoveryAction.LeaveUnchanged)
        {
            return Array.Empty<AgentRunJobDescriptor>();
        }

        DateTimeOffset nowUtc = policy.NowUtc ?? DateTimeOffset.UtcNow;
        int take = Math.Clamp(policy.Take, 0, 1000);
        Dictionary<string, AgentRunJobDescriptor> recoverableJobs = new(StringComparer.Ordinal);
        AgentRunJobStatus[] recoverableStatuses =
        {
            AgentRunJobStatus.Running,
            AgentRunJobStatus.CancelRequested,
            AgentRunJobStatus.SuspendRequested
        };
        foreach (AgentRunJobStatus status in recoverableStatuses)
        {
            IReadOnlyList<AgentRunJobDescriptor> jobs = await _jobStore.QueryAsync(
                new AgentRunJobQuery(Status: status, Take: take),
                operationToken);
            foreach (AgentRunJobDescriptor job in jobs)
            {
                recoverableJobs[job.JobId] = job;
            }
        }

        List<AgentRunJobDescriptor> recovered = new();
        foreach (AgentRunJobDescriptor job in recoverableJobs.Values
                     .OrderByDescending(candidate => candidate.CreatedAtUtc)
                     .ThenBy(candidate => candidate.JobId, StringComparer.Ordinal)
                     .Take(take))
        {
            if (job.LeaseUntilUtc is null || job.LeaseUntilUtc > nowUtc)
            {
                continue;
            }

            // An explicit continuation cannot be converted into another attempt by
            // the generic recovery policy. Its uncertain effects require diagnosis.
            AgentRunJobPayload? recoveryPayload = await _jobStore.GetPayloadAsync(job.JobId, operationToken);
            if (IsExplicitContinuation(recoveryPayload)) continue;
            if (policy.ExpiredRunningJobAction == AgentRunJobRecoveryAction.Requeue &&
                !await CanRequeueAsync(job, recoveryPayload, operationToken)) continue;

            AgentRunJobDescriptor updated = policy.ExpiredRunningJobAction switch
            {
                AgentRunJobRecoveryAction.Requeue => job with
                {
                    Status = AgentRunJobStatus.Queued,
                    StartedAtUtc = null,
                    CompletedAtUtc = null,
                    Error = policy.Reason,
                    OwnerId = null,
                    LeaseUntilUtc = null,
                    HeartbeatAtUtc = null,
                    NextAttemptAtUtc = null
                },
                _ => job with
                {
                    Status = AgentRunJobStatus.Failed,
                    CompletedAtUtc = nowUtc,
                    Error = policy.Reason ?? "Agent run job lease expired.",
                    OwnerId = null,
                    LeaseUntilUtc = null,
                    HeartbeatAtUtc = null,
                    NextAttemptAtUtc = null
                }
            };

            AgentRunJobDescriptor? persisted = await _jobStore.TryRecoverAsync(job, updated, nowUtc, operationToken);
            if (persisted is null)
            {
                continue;
            }

            await TryRecordJobEventAsync(
                OrchestrationEventType.JobRecovered,
                persisted,
                $"Agent run job recovered as '{persisted.Status}'.",
                operationToken,
                new Dictionary<string, string>
                {
                    [AgentRunJobMetadataKeys.RecoveryAction] = policy.ExpiredRunningJobAction.ToString()
                });
            recovered.Add(persisted);
        }

        return recovered;
    }

    public async Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedAsync(
        AgentRunJobDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;
        if (request.MaxCount <= 0)
        {
            return Array.Empty<AgentRunJobDescriptor>();
        }

        DateTimeOffset nowUtc = request.NowUtc ?? DateTimeOffset.UtcNow;
        AgentRunJobQuery query = (request.Query ?? new AgentRunJobQuery()) with
        {
            Status = AgentRunJobStatus.Queued,
            Take = Math.Min(request.MaxCount, 1000)
        };
        IReadOnlyList<AgentRunJobDescriptor> queuedJobs = await _jobStore.QueryAsync(query, operationToken);
        List<AgentRunJobDescriptor> dispatched = new();
        foreach (AgentRunJobDescriptor job in queuedJobs)
        {
            if (job.NextAttemptAtUtc is not null && job.NextAttemptAtUtc > nowUtc)
            {
                continue;
            }

            AgentRunJobPayload? payload = await _jobStore.GetPayloadAsync(job.JobId, operationToken);
            DetachedExecutionReservation? execution = TryReserveDetachedExecution(
                () => ExecutePayloadJobAsync(job, payload, streamSink: null));
            if (execution is null)
            {
                continue;
            }

            bool releaseForExecution = false;
            try
            {
                await TryRecordJobEventAsync(
                    OrchestrationEventType.JobDispatched,
                    job,
                    "Agent run job dispatched.",
                    operationToken);
                // Lifecycle observation is advisory: its failure cannot suppress an
                // authoritative execution accepted by the runner lifecycle gate.
                releaseForExecution = !operationToken.IsCancellationRequested;
                if (releaseForExecution)
                {
                    dispatched.Add(job);
                }
            }
            finally
            {
                execution.Release(releaseForExecution);
            }
        }

        return dispatched;
    }

    public ValueTask DisposeAsync()
    {
        lock (_activeExecutionsGate)
        {
            if (_shutdownTask is not null)
            {
                return new ValueTask(_shutdownTask);
            }

            _shutdownStarted = true;
            Task admissionsDrained = _activeAdmissions == 0
                ? Task.CompletedTask
                : _admissionsDrainedSource!.Task;
            _shutdownTask = ShutdownAsync(admissionsDrained, _activeExecutions.ToArray());
            return new ValueTask(_shutdownTask);
        }
    }

    private async Task ShutdownAsync(
        Task admissionsDrained,
        IReadOnlyList<Task> activeExecutions)
    {
        TryCancel(_shutdownSource);
        try
        {
            await Task.WhenAll(admissionsDrained, Task.WhenAll(activeExecutions));
        }
        catch
        {
            // Every detached task is also observed by its tracking continuation.
        }
        finally
        {
            _shutdownSource.Dispose();
        }
    }

    private bool StartDetachedExecution(Func<Task> executeAsync)
    {
        DetachedExecutionReservation? reservation = TryReserveDetachedExecution(executeAsync);
        reservation?.Release(shouldExecute: true);
        return reservation is not null;
    }

    private DetachedExecutionReservation? TryReserveDetachedExecution(Func<Task> executeAsync)
    {
        DetachedExecutionReservation reservation = new();
        Task executionTask;
        CancellationToken shutdownToken = _shutdownSource.Token;
        lock (_activeExecutionsGate)
        {
            if (_shutdownStarted)
            {
                return null;
            }

            executionTask = Task.Run(
                async () =>
                {
                    bool shouldExecute;
                    try
                    {
                        shouldExecute = await reservation.WaitForReleaseAsync(shutdownToken);
                    }
                    catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!shouldExecute || shutdownToken.IsCancellationRequested)
                    {
                        return;
                    }

                    await executeAsync();
                },
                CancellationToken.None);
            _activeExecutions.Add(executionTask);
        }

        _ = executionTask.ContinueWith(
            completedTask =>
            {
                if (completedTask.Exception is not null)
                {
                    _logger.LogError(
                        completedTask.Exception.GetBaseException(),
                        "Detached agent run job execution failed unexpectedly.");
                }

                lock (_activeExecutionsGate)
                {
                    _activeExecutions.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return reservation;
    }

    private AdmissionRegistration EnterMutationAdmission()
    {
        lock (_activeExecutionsGate)
        {
            ObjectDisposedException.ThrowIf(_shutdownStarted, this);
            if (_activeAdmissions == 0)
            {
                _admissionsDrainedSource = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _activeAdmissions++;
            return new AdmissionRegistration(this);
        }
    }

    private void CompleteMutationAdmission()
    {
        TaskCompletionSource? admissionsDrained = null;
        lock (_activeExecutionsGate)
        {
            _activeAdmissions--;
            if (_activeAdmissions == 0)
            {
                admissionsDrained = _admissionsDrainedSource;
            }
        }

        admissionsDrained?.TrySetResult();
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel(throwOnFirstException: false);
        }
        catch (AggregateException)
        {
            // Cancellation callbacks have run; disposal must still await tracked work.
        }
    }

    private async Task ExecutePayloadJobAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload? payload,
        IAgentStreamSink? streamSink)
    {
        switch (payload?.Kind)
        {
            case AgentRunJobKind.Run when payload.RunRequest is not null:
                await ExecuteJobAsync(job, payload, streamSink, (progress, cancellationToken) =>
                    _orchestrator.RunAsync(
                        payload.Agent,
                        payload.RunRequest,
                        progress,
                        cancellationToken));
                return;
            case AgentRunJobKind.ResumeApproval when payload.ApprovalResumeRequest is not null:
                await ExecuteJobAsync(job, payload, streamSink, (progress, cancellationToken) =>
                    _orchestrator.ResumeApprovalAsync(
                        payload.Agent,
                        payload.ApprovalResumeRequest,
                        progress,
                        cancellationToken));
                return;
            case AgentRunJobKind.ResumeExternalInput when payload.ExternalInputResumeRequest is not null &&
                _orchestrator is IManagedExternalInputWorkflowRuntime externalRuntime:
                await ExecuteJobAsync(job, payload, streamSink, (progress, cancellationToken) =>
                    externalRuntime.ResumeManagedExternalInputAsync(payload.Agent, payload.ExternalInputResumeRequest, progress, cancellationToken));
                return;
            default:
                string message = payload is null
                    ? "Agent run job payload was not found."
                    : $"Agent run job payload is invalid for kind '{payload.Kind}'.";
                await ExecuteJobAsync(
                    job,
                    payload,
                    streamSink,
                    (_, _) => Task.FromException<AgentRunResult>(new InvalidOperationException(message)));
                return;
        }
    }

    private async Task ExecuteJobAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload? payload,
        IAgentStreamSink? streamSink,
        Func<IProgress<OrchestrationEvent>?, CancellationToken, Task<AgentRunResult>> execute)
    {
        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        AgentRunJobDescriptor? acquired = await _jobStore.TryAcquireAsync(
            job.JobId,
            _ownerId,
            _leaseMaintenancePolicy.LeaseDuration,
            nowUtc,
            _shutdownSource.Token);
        if (acquired is null)
        {
            _logger.LogWarning("Agent run job was not acquired. JobId={JobId}, OwnerId={OwnerId}", job.JobId, _ownerId);
            return;
        }

        AgentRunJobDescriptor running = acquired;
        AgentRunJobLeaseIdentity lease = AgentRunJobLeaseIdentity.FromDescriptor(running);
        AgentStreamProgressBridge? progress = streamSink is null ? null : new AgentStreamProgressBridge(streamSink);
        LeaseMaintenanceState leaseMaintenance = new(
            lease,
            running.LeaseUntilUtc!.Value,
            _shutdownSource.Token);
        leaseMaintenance.MaintenanceTask = MaintainLeaseAsync(leaseMaintenance);
        using CancellationTokenSource executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            leaseMaintenance.OwnershipLostToken,
            _shutdownSource.Token);
        AgentRunResult? result = null;
        Exception? executionException = null;
        // A rejected entry has performed no managed runtime work. Its failed Job
        // is not a resumable boundary and needs no manufactured exit receipt.
        bool managedHandoffCompleted = true;
        try
        {
            await ValidatePayloadExecutionAdmissionAsync(
                payload, lease, executionCancellation.Token);
            if (IsExplicitContinuation(payload) && _executionBoundaryCoordinator?.SupportsManagedExit != true)
                throw new InvalidOperationException("Managed Job requires atomic Job/boundary persistence before runtime entry.");
            managedHandoffCompleted = !IsExplicitContinuation(payload);
            await TryRecordJobEventAsync(OrchestrationEventType.JobAcquired, running, "Agent run job acquired.");
            await TryRecordJobEventAsync(OrchestrationEventType.JobStarted, running, "Agent run job started.");

            using AgentRunInfrastructureCancellationScope cancellationScope =
                AgentRunInfrastructureCancellationScope.Enter(executionCancellation.Token);
            AgentExecutionActivationFence? executionFence = PayloadFence(payload);
            using IDisposable? executionDelivery = executionFence is null ? null :
                AgentExecutionWorkContext.EnterJobDelivery(executionFence, lease);
            result = await execute(progress, executionCancellation.Token);
            if (progress is not null)
            {
                await progress.FlushAsync();
            }
        }
        catch (Exception exception)
        {
            executionException = exception;
            if (progress is not null)
            {
                try
                {
                    await progress.FlushAsync();
                }
                catch (Exception flushException)
                {
                    _logger.LogWarning(
                        flushException,
                        "Agent run stream flush failed while finalizing a failed attempt. JobId={JobId}, Attempt={Attempt}",
                        lease.JobId,
                        lease.Attempt);
                }
            }
        }
        finally
        {
            // Managed delivery ownership remains renewed throughout handoff. Job
            // terminal publication cannot stand in for an accepted exit boundary.
            if (!managedHandoffCompleted && !leaseMaintenance.IsOwnershipLost && !_shutdownSource.IsCancellationRequested)
            {
                try
                {
                    AgentExecutionActivationFence? exitFence = PayloadFence(payload);
                    if (exitFence is not null && _executionBoundaryCoordinator is not null)
                    {
                        using CancellationTokenSource handoffTimeout = CancellationTokenSource.CreateLinkedTokenSource(executionCancellation.Token);
                        handoffTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                        AgentExecutionBoundaryResult exit = await _executionBoundaryCoordinator.CompleteManagedAsync(
                            new(running.SessionId, running.AgentId), exitFence, lease, handoffTimeout.Token);
                        managedHandoffCompleted = exit.Write.Outcome is ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent;
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Managed exit could not be proven; Job remains unfinalized. JobId={JobId}", lease.JobId);
                }
            }
            await leaseMaintenance.StopAsync();
        }

        if (!managedHandoffCompleted) return;

        if (leaseMaintenance.IsOwnershipLost)
        {
            _logger.LogWarning(
                leaseMaintenance.OwnershipLossException,
                "Agent run attempt stopped after lease ownership was lost and will not publish an outcome. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}",
                lease.JobId,
                lease.Attempt,
                lease.OwnerId);
            return;
        }

        if (_shutdownSource.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Agent run attempt stopped by runner shutdown and will not publish an outcome. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}",
                lease.JobId,
                lease.Attempt,
                lease.OwnerId);
            return;
        }

        AgentRunJobDescriptor? finalized;
        OrchestrationEventType finalEventType;
        string finalMessage;
        IReadOnlyDictionary<string, string>? finalMetadata = null;
        if (executionException is null)
        {
            AgentRunJobDescriptor completed = running with
            {
                Status = MapStatus(result!),
                CompletedAtUtc = _timeProvider.GetUtcNow(),
                LeaseUntilUtc = null,
                NextAttemptAtUtc = null
            };
            finalized = await _jobStore.TryFinalizeAttemptAsync(
                lease,
                completed,
                result!,
                _timeProvider.GetUtcNow());
            if (finalized is null)
            {
                _logger.LogWarning(
                    "Stale agent run attempt could not publish its result. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}",
                    lease.JobId,
                    lease.Attempt,
                    lease.OwnerId);
                return;
            }

            finalEventType = finalized.Status == AgentRunJobStatus.Failed
                ? OrchestrationEventType.JobFailed
                : OrchestrationEventType.JobCompleted;
            finalMessage = $"Agent run job completed with status '{finalized.Status}'.";
        }
        else
        {
            _logger.LogError(executionException, "Agent run job failed. JobId={JobId}, ThreadId={ThreadId}", job.JobId, job.ThreadId);
            bool willRetry = !IsExplicitContinuation(payload) && ShouldRetry(running) &&
                await CanRequeueAsync(running, payload, _shutdownSource.Token);
            AgentKernelError error = AgentKernelErrorFactory.FromException(executionException, "job.runner", willRetry);
            AgentRunJobDescriptor failedOrRetry = CreateFailureOrRetry(running, executionException, _timeProvider.GetUtcNow(), willRetry);
            finalized = await _jobStore.TryFinalizeAttemptAsync(
                lease,
                failedOrRetry,
                result: null,
                _timeProvider.GetUtcNow());
            if (finalized is null)
            {
                _logger.LogWarning(
                    "Stale agent run attempt could not publish failure or retry. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}",
                    lease.JobId,
                    lease.Attempt,
                    lease.OwnerId);
                return;
            }

            finalEventType = finalized.Status == AgentRunJobStatus.Queued
                ? OrchestrationEventType.JobRetryScheduled
                : OrchestrationEventType.JobFailed;
            finalMessage = finalized.Status == AgentRunJobStatus.Queued
                ? "Agent run job scheduled for retry."
                : executionException.Message;
            finalMetadata = error.ToMetadata();
        }

        await TryRecordJobEventAsync(finalEventType, finalized, finalMessage, metadata: finalMetadata);
        AgentExecutionActivationFence? completedFence = PayloadFence(payload);
        if (executionException is null && completedFence is not null && _executionBudgetCompletion is not null)
        {
            // Only a wake after durable finalization/lease release; no recursive Run or generic retry.
            await _executionBudgetCompletion(new(finalized.SessionId, finalized.AgentId), completedFence.AgentExecutionId);
        }
    }

    internal void ConfigureExecutionBudgetCompletion(Func<AgentExecutionScope, string, Task> callback) =>
        _executionBudgetCompletion = callback;

    internal void ConfigureExecutionAdmissionCoordinator(
        AgentExecutionAdmissionCoordinator? coordinator) =>
        _executionAdmissionCoordinator = coordinator;

    internal void ConfigureExecutionBoundaryCoordinator(AgentExecutionBoundaryCoordinator? coordinator) =>
        _executionBoundaryCoordinator = coordinator;

    private Task ValidatePayloadExecutionAdmissionAsync(
        AgentRunJobPayload? payload,
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken) => payload switch
        {
            { Kind: AgentRunJobKind.Run, RunRequest: not null } =>
                ValidateRunExecutionAdmissionAsync(
                    payload.Agent, payload.RunRequest, lease, cancellationToken),
            { Kind: AgentRunJobKind.ResumeApproval, ApprovalResumeRequest: not null } =>
                ValidateApprovalExecutionAdmissionAsync(
                    payload.Agent, payload.ApprovalResumeRequest, lease, cancellationToken),
            { Kind: AgentRunJobKind.ResumeExternalInput, ExternalInputResumeRequest: not null } =>
                ValidateExternalInputExecutionAdmissionAsync(payload.Agent, payload.ExternalInputResumeRequest, lease, cancellationToken),
            _ => Task.CompletedTask
        };

    private async Task<ExecutionAdmissionWriteOutcome?> EnterRunExecutionAdmissionAsync(
        AgentProfile agent,
        AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.Options?.ExecutionAdmission;
        if (fence is null) return null;
        ValidateRunFenceShape(request, fence);
        return await RequireExecutionAdmissionCoordinator().EnterActivatedFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId!,
            ExecutionActivationKind.Run,
            approvalId: null,
            AgentExecutionActivationPayloadIdentity.ForRun(agent, request),
            approvalDecision: null,
            ExecutionActivationDeliveryKind.Job,
            fence.RunId,
            cancellationToken);
    }

    private async Task<ExecutionAdmissionWriteOutcome?> EnterApprovalExecutionAdmissionAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        string jobId,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null) return null;
        ValidateApprovalFenceShape(request, fence);
        return await RequireExecutionAdmissionCoordinator().EnterActivatedFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.ApprovalResume,
            request.ApprovalId,
            AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, request),
            request.Decision,
            ExecutionActivationDeliveryKind.Job,
            jobId,
            cancellationToken);
    }

    private async Task<ExecutionAdmissionWriteOutcome?> EnterExternalInputExecutionAdmissionAsync(
        AgentProfile agent,
        ManagedExternalInputResumeRequest request,
        string jobId,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null) throw new InvalidOperationException("Managed external input requires an activation fence.");
        ValidateExternalInputFenceShape(request, fence);
        return await RequireExecutionAdmissionCoordinator().EnterActivatedFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.ExternalInputResume,
            null,
            AgentExecutionActivationPayloadIdentity.ForExternalInputResume(agent, request),
            null,
            ExecutionActivationDeliveryKind.Job,
            jobId,
            cancellationToken);
    }

    private async Task ValidateRunExecutionAdmissionAsync(
        AgentProfile agent,
        AgentRunRequest request,
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.Options?.ExecutionAdmission;
        if (fence is null) return;
        ValidateRunFenceShape(request, fence);
        await RequireExecutionAdmissionCoordinator().ValidateActivatedJobFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId!,
            ExecutionActivationKind.Run,
            approvalId: null,
            AgentExecutionActivationPayloadIdentity.ForRun(agent, request),
            approvalDecision: null,
            lease,
            cancellationToken);
    }

    private async Task ValidateApprovalExecutionAdmissionAsync(
        AgentProfile agent,
        ApprovalResumeRequest request,
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null) return;
        ValidateApprovalFenceShape(request, fence);
        await RequireExecutionAdmissionCoordinator().ValidateActivatedJobFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.ApprovalResume,
            request.ApprovalId,
            AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, request),
            request.Decision,
            lease,
            cancellationToken);
    }

    private async Task ValidateExternalInputExecutionAdmissionAsync(
        AgentProfile agent,
        ManagedExternalInputResumeRequest request,
        AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken)
    {
        AgentExecutionActivationFence? fence = request.ExecutionAdmission;
        if (fence is null) throw new InvalidOperationException("Managed external input requires an activation fence.");
        ValidateExternalInputFenceShape(request, fence);
        await RequireExecutionAdmissionCoordinator().ValidateActivatedJobFenceAsync(
            fence,
            new AgentExecutionScope(request.SessionId, agent.AgentId),
            request.ThreadId,
            ExecutionActivationKind.ExternalInputResume,
            null,
            AgentExecutionActivationPayloadIdentity.ForExternalInputResume(agent, request),
            null,
            lease,
            cancellationToken);
    }

    private AgentExecutionAdmissionCoordinator RequireExecutionAdmissionCoordinator() =>
        _executionAdmissionCoordinator ?? throw new InvalidOperationException(
            "AgentExecution activation was requested but its admission coordinator is unavailable.");

    private static void ValidateRunFenceShape(
        AgentRunRequest request,
        AgentExecutionActivationFence fence)
    {
        if (string.IsNullOrWhiteSpace(request.ThreadId) ||
            request.ThreadId != fence.PrimaryThreadId ||
            request.Options?.RunId != fence.RunId ||
            fence.Kind != ExecutionActivationKind.Run || fence.ApprovalId is not null)
            throw new InvalidOperationException(
                "The AgentExecution activation fence does not match the Job Run request.");
    }

    private static void ValidateApprovalFenceShape(
        ApprovalResumeRequest request,
        AgentExecutionActivationFence fence)
    {
        if (request.ThreadId != fence.PrimaryThreadId ||
            fence.Kind != ExecutionActivationKind.ApprovalResume ||
            request.ApprovalId != fence.ApprovalId)
            throw new InvalidOperationException(
                "The AgentExecution activation fence does not match the Approval resume Job.");
    }

    private static void ValidateExternalInputFenceShape(ManagedExternalInputResumeRequest request, AgentExecutionActivationFence fence)
    {
        if (request.ThreadId != fence.PrimaryThreadId || fence.Kind != ExecutionActivationKind.ExternalInputResume ||
            fence.ApprovalId is not null || string.IsNullOrWhiteSpace(fence.ContinuationRequestId))
            throw new InvalidOperationException("The activation fence does not match the managed external input Job.");
    }

    private static AgentExecutionActivationFence? PayloadFence(AgentRunJobPayload? payload) =>
        payload?.RunRequest?.Options?.ExecutionAdmission ?? payload?.ApprovalResumeRequest?.ExecutionAdmission ??
        payload?.ExternalInputResumeRequest?.ExecutionAdmission;

    private static bool JobPayloadMatches(
        AgentRunJobPayload existing,
        AgentRunJobPayload expected)
    {
        if (existing.Kind != expected.Kind || existing.Agent.AgentId != expected.Agent.AgentId)
            return false;
        return existing.Kind switch
        {
            AgentRunJobKind.Run when existing.RunRequest is not null && expected.RunRequest is not null =>
                AgentExecutionActivationPayloadIdentity.ForRun(existing.Agent, existing.RunRequest) ==
                AgentExecutionActivationPayloadIdentity.ForRun(expected.Agent, expected.RunRequest),
            AgentRunJobKind.ResumeApproval when existing.ApprovalResumeRequest is not null &&
                expected.ApprovalResumeRequest is not null =>
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(
                    existing.Agent, existing.ApprovalResumeRequest) ==
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(
                    expected.Agent, expected.ApprovalResumeRequest),
            AgentRunJobKind.ResumeExternalInput when existing.ExternalInputResumeRequest is not null && expected.ExternalInputResumeRequest is not null =>
                AgentExecutionContinuationCoordinator.PayloadMatches(existing, expected),
            _ => false
        };
    }

    internal static string CreateExternalInputResumeJobId(AgentExecutionActivationFence fence, string sessionId, string agentId, string threadId) =>
        ExecutionContinuationRules.CreateExternalInputResumeJobId(fence, sessionId, agentId, threadId);

    internal static string CreateApprovalResumeJobId(
        AgentExecutionActivationFence fence,
        string sessionId,
        string agentId,
        string threadId) =>
        ExecutionContinuationRules.CreateApprovalResumeJobId(fence, sessionId, agentId, threadId);

    private async Task MaintainLeaseAsync(LeaseMaintenanceState state)
    {
        TimeSpan nextDelay = _leaseMaintenancePolicy.HeartbeatInterval;
        try
        {
            while (!state.StopToken.IsCancellationRequested && !state.IsOwnershipLost)
            {
                if (!await DelayBeforeDeadlineAsync(state, nextDelay))
                {
                    return;
                }

                AgentRunJobDescriptor? renewed;
                try
                {
                    renewed = await RenewBeforeDeadlineAsync(state);
                }
                catch (AgentRunJobLeaseOwnershipLostException exception)
                {
                    MarkOwnershipLost(state, exception);
                    return;
                }
                catch (OperationCanceledException) when (state.StopToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (_timeProvider.GetUtcNow() >= state.LeaseUntilUtc)
                    {
                        MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
                        return;
                    }

                    _logger.LogWarning(
                        exception,
                        "Agent run job lease renewal failed transiently; retrying before the last authoritative deadline. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}, LeaseUntilUtc={LeaseUntilUtc}",
                        state.Lease.JobId,
                        state.Lease.Attempt,
                        state.Lease.OwnerId,
                        state.LeaseUntilUtc);
                    nextDelay = _leaseMaintenancePolicy.TransientFailureRetryInterval;
                    continue;
                }

                if (renewed is null)
                {
                    return;
                }

                DateTimeOffset renewalObservedAtUtc = _timeProvider.GetUtcNow();
                if (renewalObservedAtUtc >= state.LeaseUntilUtc)
                {
                    MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
                    return;
                }

                if (!IsValidRenewal(state.Lease, renewed, renewalObservedAtUtc))
                {
                    MarkOwnershipLost(state, new AgentRunJobLeaseOwnershipLostException(
                        state.Lease,
                        $"Agent run job store returned an invalid renewal for lease '{state.Lease.JobId}/{state.Lease.Attempt}/{state.Lease.OwnerId}'."));
                    return;
                }

                state.UpdateLeaseUntil(renewed.LeaseUntilUtc!.Value);
                nextDelay = _leaseMaintenancePolicy.HeartbeatInterval;
            }
        }
        catch (OperationCanceledException) when (state.StopToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Agent run job lease maintenance failed unexpectedly. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}",
                state.Lease.JobId,
                state.Lease.Attempt,
                state.Lease.OwnerId);
            MarkOwnershipLost(state, exception);
        }
    }

    private async Task<bool> DelayBeforeDeadlineAsync(LeaseMaintenanceState state, TimeSpan requestedDelay)
    {
        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        TimeSpan remaining = state.LeaseUntilUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
            return false;
        }

        TimeSpan delay = requestedDelay < remaining ? requestedDelay : remaining;
        await _delayAsync(delay, state.StopToken);
        if (state.StopToken.IsCancellationRequested)
        {
            return false;
        }

        if (_timeProvider.GetUtcNow() >= state.LeaseUntilUtc)
        {
            MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
            return false;
        }

        return true;
    }

    private async Task<AgentRunJobDescriptor?> RenewBeforeDeadlineAsync(LeaseMaintenanceState state)
    {
        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        TimeSpan remaining = state.LeaseUntilUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
            return null;
        }

        using CancellationTokenSource renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(state.StopToken);
        Task<AgentRunJobDescriptor> renewalTask = _jobStore.RenewLeaseAsync(
            state.Lease,
            _leaseMaintenancePolicy.LeaseDuration,
            nowUtc,
            renewalCancellation.Token);
        if (renewalTask.IsCompleted)
        {
            return await renewalTask;
        }

        Task deadlineTask = _delayAsync(remaining, renewalCancellation.Token);
        Task winner = await Task.WhenAny(renewalTask, deadlineTask);
        if (winner == renewalTask)
        {
            renewalCancellation.Cancel();
            await ObserveExpectedCancellationAsync(deadlineTask);
            return await renewalTask;
        }

        if (state.StopToken.IsCancellationRequested)
        {
            renewalCancellation.Cancel();
            return await ObserveStoppedRenewalAsync(renewalTask);
        }

        MarkOwnershipLost(state, CreateDeadlineExpiredException(state.Lease));
        renewalCancellation.Cancel();
        await ObserveExpectedCancellationAsync(renewalTask);
        return null;
    }

    private static async Task<AgentRunJobDescriptor?> ObserveStoppedRenewalAsync(
        Task<AgentRunJobDescriptor> renewalTask)
    {
        try
        {
            return await renewalTask;
        }
        catch (AgentRunJobLeaseOwnershipLostException)
        {
            throw;
        }
        catch
        {
            // Once execution has stopped, non-authoritative renewal failures do not
            // replace the workflow outcome. A typed store rejection still wins.
            return null;
        }
    }

    private static async Task ObserveExpectedCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // The caller has already stopped maintenance or declared ownership lost.
            // Observing the task prevents a late renewal failure from becoming unobserved.
        }
    }

    private static bool IsValidRenewal(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor renewed,
        DateTimeOffset nowUtc)
    {
        return string.Equals(renewed.JobId, lease.JobId, StringComparison.Ordinal) &&
               renewed.Attempt == lease.Attempt &&
               string.Equals(renewed.OwnerId, lease.OwnerId, StringComparison.Ordinal) &&
               renewed.Status is AgentRunJobStatus.Running or AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested &&
               renewed.LeaseUntilUtc > nowUtc;
    }

    private static AgentRunJobLeaseOwnershipLostException CreateDeadlineExpiredException(
        AgentRunJobLeaseIdentity lease)
    {
        return new AgentRunJobLeaseOwnershipLostException(
            lease,
            $"Agent run job lease '{lease.JobId}/{lease.Attempt}/{lease.OwnerId}' reached its last authoritative deadline before renewal succeeded.");
    }

    private void MarkOwnershipLost(LeaseMaintenanceState state, Exception exception)
    {
        if (!state.TryMarkOwnershipLost(exception))
        {
            return;
        }

        _logger.LogWarning(
            exception,
            "Agent run job lease ownership lost; cooperative execution cancellation requested. JobId={JobId}, Attempt={Attempt}, OwnerId={OwnerId}, LeaseUntilUtc={LeaseUntilUtc}",
            state.Lease.JobId,
            state.Lease.Attempt,
            state.Lease.OwnerId,
            state.LeaseUntilUtc);
        state.CancelOwnedExecution();
    }

    private static AgentRunJobLeaseMaintenancePolicy ValidateLeaseMaintenancePolicy(
        AgentRunJobLeaseMaintenancePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.LeaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(policy.LeaseDuration), "Lease duration must be positive.");
        }

        if (policy.HeartbeatInterval <= TimeSpan.Zero || policy.HeartbeatInterval >= policy.LeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy.HeartbeatInterval),
                "Heartbeat interval must be positive and shorter than the lease duration.");
        }

        if (policy.TransientFailureRetryInterval <= TimeSpan.Zero ||
            policy.TransientFailureRetryInterval >= policy.LeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy.TransientFailureRetryInterval),
                "Transient failure retry interval must be positive and shorter than the lease duration.");
        }

        return policy;
    }

    private sealed class LeaseMaintenanceState
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stopSource;
        private readonly CancellationTokenSource _ownershipLostSource = new();
        private DateTimeOffset _leaseUntilUtc;
        private int _ownershipLost;

        public LeaseMaintenanceState(
            AgentRunJobLeaseIdentity lease,
            DateTimeOffset leaseUntilUtc,
            CancellationToken shutdownToken)
        {
            Lease = lease;
            _leaseUntilUtc = leaseUntilUtc;
            _stopSource = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        }

        public AgentRunJobLeaseIdentity Lease { get; }

        public DateTimeOffset LeaseUntilUtc
        {
            get
            {
                lock (_gate)
                {
                    return _leaseUntilUtc;
                }
            }
        }

        public CancellationToken StopToken => _stopSource.Token;

        public CancellationToken OwnershipLostToken => _ownershipLostSource.Token;

        public bool IsOwnershipLost => Volatile.Read(ref _ownershipLost) != 0;

        public Exception? OwnershipLossException { get; private set; }

        public Task MaintenanceTask { get; set; } = Task.CompletedTask;

        public void UpdateLeaseUntil(DateTimeOffset leaseUntilUtc)
        {
            lock (_gate)
            {
                if (!IsOwnershipLost)
                {
                    _leaseUntilUtc = leaseUntilUtc;
                }
            }
        }

        public bool TryMarkOwnershipLost(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _ownershipLost, 1, 0) != 0)
            {
                return false;
            }

            OwnershipLossException = exception;
            return true;
        }

        public void CancelOwnedExecution()
        {
            TryCancel(_ownershipLostSource);
        }

        public async Task StopAsync()
        {
            TryCancel(_stopSource);
            try
            {
                await MaintenanceTask;
            }
            catch (OperationCanceledException) when (_stopSource.IsCancellationRequested)
            {
            }
            finally
            {
                _stopSource.Dispose();
                _ownershipLostSource.Dispose();
            }
        }

        private static void TryCancel(CancellationTokenSource source)
        {
            try
            {
                source.Cancel(throwOnFirstException: false);
            }
            catch (AggregateException)
            {
                // Cancellation callback failures do not restore lost ownership.
            }
        }
    }

    private sealed class AdmissionRegistration : IDisposable
    {
        private DefaultAgentRunJobRunner? _owner;

        public AdmissionRegistration(DefaultAgentRunJobRunner owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.CompleteMutationAdmission();
        }
    }

    private async Task<AgentRunJobDescriptor> RequestControlAsync(
        string jobId,
        AgentRunControlSignalKind signalKind,
        AgentRunJobStatus requestedStatus,
        string? reason,
        CancellationToken cancellationToken)
    {
        using AdmissionRegistration admission = EnterMutationAdmission();
        using CancellationTokenSource operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownSource.Token);
        CancellationToken operationToken = operationCancellation.Token;
        AgentRunJobDescriptor? job = await _jobStore.GetAsync(jobId, operationToken);
        if (job is null)
        {
            throw new InvalidOperationException($"Agent run job '{jobId}' was not found.");
        }

        if (!IsActiveControlTarget(job, DateTimeOffset.UtcNow))
        {
            throw new InvalidOperationException(
                $"Agent run job '{jobId}' does not have an active, unexpired running lease.");
        }

        string signalId = Guid.NewGuid().ToString("N");
        DateTimeOffset requestedAtUtc = DateTimeOffset.UtcNow;
        Dictionary<string, string> signalMetadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentRunControlMetadataKeys.JobId] = job.JobId,
            [AgentRunControlMetadataKeys.ControlSignalId] = signalId,
            [AgentRunControlMetadataKeys.ControlSignalKind] = signalKind.ToString(),
            [AgentRunControlMetadataKeys.RequestedAtUtc] = requestedAtUtc.ToString("O")
        };

        if (!string.IsNullOrWhiteSpace(reason))
        {
            signalMetadata[AgentRunControlMetadataKeys.Reason] = reason;
        }

        await _runControlStore.SignalAsync(new AgentRunControlSignal(
            signalId,
            job.ThreadId,
            signalKind,
            requestedAtUtc,
            job.SessionId,
            job.AgentId,
            reason,
            signalMetadata),
            operationToken);

        AgentRunJobDescriptor updated = job with { Status = requestedStatus };
        AgentRunJobDescriptor? persisted = await _jobStore.TryRequestControlAsync(job, updated, operationToken);
        if (persisted is null)
        {
            await _runControlStore.ClearAsync(job.ThreadId, signalId, operationToken);
            throw new InvalidOperationException($"Agent run job '{jobId}' changed before the control request could be applied.");
        }

        await TryRecordJobEventAsync(
            OrchestrationEventType.JobControlRequested,
            persisted,
            $"Agent run job control requested: '{signalKind}'.",
            operationToken,
            new Dictionary<string, string>
            {
                [AgentRunControlMetadataKeys.ControlSignalId] = signalId,
                [AgentRunControlMetadataKeys.ControlSignalKind] = signalKind.ToString()
            });
        return persisted;
    }

    private static bool IsActiveControlTarget(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        return job.Status == AgentRunJobStatus.Running &&
               job.Attempt > 0 &&
               !string.IsNullOrWhiteSpace(job.OwnerId) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static AgentRunJobDescriptor CreateJob(
        string jobId,
        AgentRunJobKind kind,
        AgentProfile agent,
        string sessionId,
        string threadId,
        IReadOnlyDictionary<string, string>? metadata)
    {
        return new AgentRunJobDescriptor(
            jobId,
            kind,
            AgentRunJobStatus.Queued,
            agent.AgentId,
            sessionId,
            threadId,
            DateTimeOffset.UtcNow,
            Metadata: metadata);
    }

    private AgentRunJobDescriptor CreateFailureOrRetry(
        AgentRunJobDescriptor running,
        Exception exception,
        DateTimeOffset nowUtc,
        bool willRetry)
    {
        if (willRetry)
        {
            return running with
            {
                Status = AgentRunJobStatus.Queued,
                StartedAtUtc = null,
                CompletedAtUtc = null,
                Error = exception.Message,
                OwnerId = null,
                LeaseUntilUtc = null,
                HeartbeatAtUtc = null,
                NextAttemptAtUtc = nowUtc.Add(CalculateRetryDelay(running.Attempt))
            };
        }

        return running with
        {
            Status = AgentRunJobStatus.Failed,
            CompletedAtUtc = nowUtc,
            Error = exception.Message,
            OwnerId = null,
            LeaseUntilUtc = null,
            HeartbeatAtUtc = null,
            NextAttemptAtUtc = null
        };
    }

    private static bool IsExplicitContinuation(AgentRunJobPayload? payload) =>
        (PayloadFence(payload)?.ContinuationRequestId ?? PayloadFence(payload)?.StartRequestId) is not null;

    internal void ConfigureToolExecutionStore(IToolExecutionStateStore store) => _toolExecutionStore = store;

    private async Task<bool> CanRequeueAsync(
        AgentRunJobDescriptor job, AgentRunJobPayload? payload, CancellationToken cancellationToken)
    {
        if (payload is null) return false;
        // Standalone orchestrators without a tool authority retain their own retry contract.
        if (_toolExecutionStore is null) return true;

        // A new model turn need not reproduce the same tool list or order. Even when an earlier
        // tool completed successfully a generic retry would not be a safe continuation.
        string? runId = payload.RunRequest?.Options?.RunId;
        string? approvalId = payload.ApprovalResumeRequest?.ApprovalId;
        try
        {
            var observed = await _toolExecutionStore.QueryToolExecutionStatesAsync(
                new(job.SessionId, job.ThreadId, job.AgentId, RunId: runId, ApprovalId: approvalId, Take: 1),
                cancellationToken);
            if (observed.Count == 0) return true;
            _logger.LogWarning(
                "Job has tool execution evidence; reconcile before retrying. JobId={JobId}, Attempt={Attempt}",
                job.JobId, job.Attempt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Job retry blocked because tool evidence is unavailable. JobId={JobId}", job.JobId);
        }

        return false;
    }

    private bool ShouldRetry(AgentRunJobDescriptor running)
    {
        return _retryPolicy.MaxAttempts > 1 && running.Attempt < _retryPolicy.MaxAttempts;
    }

    private TimeSpan CalculateRetryDelay(int attempt)
    {
        TimeSpan initialDelay = _retryPolicy.InitialDelay ?? TimeSpan.Zero;
        if (initialDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double factor = Math.Max(1.0, _retryPolicy.BackoffFactor);
        double multiplier = Math.Pow(factor, Math.Max(0, attempt - 1));
        TimeSpan delay = TimeSpan.FromTicks((long)Math.Min(initialDelay.Ticks * multiplier, long.MaxValue));
        if (_retryPolicy.MaxDelay is not null && delay > _retryPolicy.MaxDelay)
        {
            return _retryPolicy.MaxDelay.Value;
        }

        return delay;
    }

    private Task RecordJobEventAsync(
        OrchestrationEventType eventType,
        AgentRunJobDescriptor job,
        string? message,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        Dictionary<string, string> eventMetadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentRunJobMetadataKeys.ThreadId] = job.ThreadId,
            [AgentRunJobMetadataKeys.JobId] = job.JobId,
            [AgentRunJobMetadataKeys.JobKind] = job.Kind.ToString(),
            [AgentRunJobMetadataKeys.JobStatus] = job.Status.ToString(),
            [AgentRunJobMetadataKeys.AgentId] = job.AgentId,
            [AgentRunJobMetadataKeys.Attempt] = job.Attempt.ToString()
        };

        if (!string.IsNullOrWhiteSpace(job.OwnerId))
        {
            eventMetadata[AgentRunJobMetadataKeys.OwnerId] = job.OwnerId;
        }

        if (job.NextAttemptAtUtc is not null)
        {
            eventMetadata[AgentRunJobMetadataKeys.NextAttemptAtUtc] = job.NextAttemptAtUtc.Value.ToString("O");
        }

        if (metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in metadata)
            {
                eventMetadata[pair.Key] = pair.Value;
            }
        }

        return _eventRecorder.RecordAsync(
            new OrchestrationEvent(
                eventType,
                job.SessionId,
                message ?? eventType.ToString(),
                DateTimeOffset.UtcNow,
                eventMetadata),
            cancellationToken);
    }

    private async Task TryRecordJobEventAsync(
        OrchestrationEventType eventType,
        AgentRunJobDescriptor job,
        string? message,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        try
        {
            await RecordJobEventAsync(eventType, job, message, cancellationToken, metadata);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Agent run job state was persisted but lifecycle observation failed. JobId={JobId}, Attempt={Attempt}, EventType={EventType}",
                job.JobId,
                job.Attempt,
                eventType);
        }
    }

    private sealed class DetachedExecutionReservation
    {
        private readonly TaskCompletionSource<bool> _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> WaitForReleaseAsync(CancellationToken cancellationToken)
        {
            return _release.Task.WaitAsync(cancellationToken);
        }

        public void Release(bool shouldExecute)
        {
            _release.TrySetResult(shouldExecute);
        }
    }

    private static AgentRunJobStatus MapStatus(AgentRunResult result)
    {
        if (result.PendingApproval is not null || result.Thread.Status == ConversationThreadStatus.WaitingForApproval)
        {
            return AgentRunJobStatus.WaitingForApproval;
        }

        if (result.PendingExternalInput is not null || result.Thread.Status == ConversationThreadStatus.WaitingForExternalInput)
            return AgentRunJobStatus.WaitingForExternalInput;

        return result.Thread.Status switch
        {
            ConversationThreadStatus.Completed when result.IsCompleted => AgentRunJobStatus.Completed,
            ConversationThreadStatus.Cancelled => AgentRunJobStatus.Cancelled,
            ConversationThreadStatus.Suspended => AgentRunJobStatus.Suspended,
            ConversationThreadStatus.Failed => AgentRunJobStatus.Failed,
            _ => result.IsCompleted ? AgentRunJobStatus.Completed : AgentRunJobStatus.Failed
        };
    }
}
