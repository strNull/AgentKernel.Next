using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunJobRunnerTests
{
    [Fact]
    public async Task SubmitRunAsync_CompletesBackgroundJobAndStoresResult()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentKernel kernel = await CreateKernelAsync(jobStore);

        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-job", "Job", "Test agent."),
            new AgentRunRequest(
                "session-job",
                MultimodalMessageFactory.Text(MessageRole.User, "run in background"),
                "thread-job"));

        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobStore,
            job.JobId,
            AgentRunJobStatus.Completed);
        AgentRunResult? result = await kernel.GetJobResultAsync(job.JobId);

        Assert.Equal(AgentRunJobKind.Run, completed.Kind);
        Assert.Equal("session-job", completed.SessionId);
        Assert.Equal("thread-job", completed.ThreadId);
        Assert.NotNull(result);
        Assert.True(result.IsCompleted);
        Assert.Equal("background complete", result.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task SubmitRunAsync_PersistsExecutablePayload()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentKernel kernel = await CreateKernelAsync(jobStore);

        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-job-payload", "Job Payload", "Test agent."),
            new AgentRunRequest(
                "session-job-payload",
                MultimodalMessageFactory.Text(MessageRole.User, "persist payload"),
                "thread-job-payload"));

        AgentRunJobPayload? payload = await jobStore.GetPayloadAsync(job.JobId);

        Assert.NotNull(payload);
        Assert.Equal(job.JobId, payload.JobId);
        Assert.Equal(AgentRunJobKind.Run, payload.Kind);
        Assert.Equal("agent-job-payload", payload.Agent.AgentId);
        Assert.Equal("session-job-payload", payload.RunRequest?.SessionId);
        Assert.Equal("thread-job-payload", payload.RunRequest?.ThreadId);
        Assert.Equal(job.JobId, payload.RunRequest?.Options?.RunId);
        Assert.Equal("persist payload", payload.RunRequest?.UserMessage.GetPrimaryText());
    }

    [Fact]
    public async Task SubmitRunAsync_GeneratesJobId_WhenConfiguredRunIdIsBlank()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentKernel kernel = await CreateKernelAsync(jobStore);

        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-blank-run-id", "Blank", "Test agent."),
            new AgentRunRequest(
                "session-blank-run-id",
                MultimodalMessageFactory.Text(MessageRole.User, "blank id"),
                "thread-blank-run-id",
                Options: new AgentRunOptions(RunId: "   ")));

        Assert.False(string.IsNullOrWhiteSpace(job.JobId));
        AgentRunJobPayload? payload = await jobStore.GetPayloadAsync(job.JobId);
        Assert.Equal(job.JobId, payload?.RunRequest?.Options?.RunId);
        await WaitForJobStatusAsync(jobStore, job.JobId, AgentRunJobStatus.Completed);
    }

    [Fact]
    public void Constructor_RejectsNonPositiveLeaseDurationSynchronously()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DefaultAgentRunJobRunner(
            new BlockingOrchestrator(),
            new InMemoryAgentRunJobStore(),
            leaseDuration: TimeSpan.Zero));
    }

    [Fact]
    public async Task LifecycleObserverFailure_DoesNotChangeAuthoritativeJobOutcome()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DefaultAgentRunJobRunner runner = new(
            new SuccessfulOrchestrator("observer-independent"),
            jobStore,
            orchestrationEventRecorder: new AlwaysThrowingEventRecorder());

        AgentRunJobDescriptor job = await runner.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-observer", "Observer", "Test agent."),
            new AgentRunRequest(
                "session-observer",
                MultimodalMessageFactory.Text(MessageRole.User, "run"),
                "thread-observer"));
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobStore,
            job.JobId,
            AgentRunJobStatus.Completed);

        Assert.Equal(1, completed.Attempt);
        Assert.Equal("observer-independent", (await runner.GetResultAsync(job.JobId))?.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task SubmitRunAsync_RecordsJobLifecycleEvents()
    {
        InMemoryAgentRunJobStore jobStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new SingleResponseModelClient("background complete"))
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .WithOrchestrationEventStore(eventStore)
            .WithRunJobStore(jobStore)
            .BuildAsync();

        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-job-events", "Job Events", "Test agent."),
            new AgentRunRequest(
                "session-job-events",
                MultimodalMessageFactory.Text(MessageRole.User, "record events"),
                "thread-job-events"));
        await WaitForJobStatusAsync(jobStore, job.JobId, AgentRunJobStatus.Completed);

        IReadOnlyList<OrchestrationEvent> events = await eventStore.QueryAsync(
            new OrchestrationEventQuery(ThreadId: "thread-job-events", Take: 50));

        Assert.Contains(events, @event =>
            @event.EventType == OrchestrationEventType.JobQueued &&
            @event.Metadata?[AgentRunJobMetadataKeys.JobId] == job.JobId);
        Assert.Contains(events, @event =>
            @event.EventType == OrchestrationEventType.JobAcquired &&
            @event.Metadata?[AgentRunJobMetadataKeys.JobId] == job.JobId);
        Assert.Contains(events, @event =>
            @event.EventType == OrchestrationEventType.JobStarted &&
            @event.Metadata?[AgentRunJobMetadataKeys.JobId] == job.JobId);
        Assert.Contains(events, @event =>
            @event.EventType == OrchestrationEventType.JobCompleted &&
            @event.Metadata?[AgentRunJobMetadataKeys.JobId] == job.JobId &&
            @event.Metadata?[AgentRunJobMetadataKeys.JobStatus] == AgentRunJobStatus.Completed.ToString());
    }

    [Fact]
    public async Task DispatchQueuedAsync_ExecutesPersistedPayload()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-dispatch", "Dispatch", "Test agent.");
        AgentRunJobDescriptor job = new(
            "job-dispatch",
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            agent.AgentId,
            "session-dispatch",
            "thread-dispatch",
            DateTimeOffset.UtcNow);
        AgentRunRequest request = new(
            "session-dispatch",
            MultimodalMessageFactory.Text(MessageRole.User, "dispatch me"),
            "thread-dispatch");
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: request);
        Assert.True(await jobStore.CreateAsync(job, payload));
        AgentKernel kernel = await CreateKernelAsync(jobStore);

        IReadOnlyList<AgentRunJobDescriptor> dispatched = await kernel.DispatchQueuedJobsAsync(
            new AgentRunJobDispatchRequest(MaxCount: 5));
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobStore,
            job.JobId,
            AgentRunJobStatus.Completed);
        AgentRunResult? result = await kernel.GetJobResultAsync(job.JobId);

        Assert.Single(dispatched);
        Assert.Equal(job.JobId, dispatched[0].JobId);
        Assert.Equal("thread-dispatch", completed.ThreadId);
        Assert.NotNull(result);
        Assert.Equal("background complete", result.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task SubmitRunAsync_GeneratesThreadId_WhenRequestHasNoThread()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentKernel kernel = await CreateKernelAsync(jobStore);

        AgentRunJobDescriptor job = await kernel.SubmitRunAsync(
            AgentProfile.CreateBasic("agent-job-thread", "Job Thread", "Test agent."),
            new AgentRunRequest(
                "session-job-thread",
                MultimodalMessageFactory.Text(MessageRole.User, "new thread")));

        Assert.False(string.IsNullOrWhiteSpace(job.ThreadId));
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobStore,
            job.JobId,
            AgentRunJobStatus.Completed);
        Assert.Equal(job.ThreadId, completed.ThreadId);
    }

    [Fact]
    public async Task RequestCancelAsync_WritesControlSignalAndMarksJob()
    {
        InMemoryAgentRunJobStore jobStore = new();
        InMemoryAgentRunControlStore runControlStore = new();
        AgentRunJobDescriptor job = CreateRunningJob(
            "job-cancel",
            "thread-cancel",
            DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(await jobStore.CreateAsync(job, CreatePayload(job)));
        DefaultAgentRunJobRunner runner = new(
            new BlockingOrchestrator(),
            jobStore,
            runControlStore);

        AgentRunJobDescriptor updated = await runner.RequestCancelAsync(job.JobId, "stop it");
        AgentRunControlSignal? signal = await runControlStore.GetLatestAsync(job.ThreadId);

        Assert.Equal(AgentRunJobStatus.CancelRequested, updated.Status);
        Assert.NotNull(signal);
        Assert.Equal(AgentRunControlSignalKind.Cancel, signal.Kind);
        Assert.Equal("stop it", signal.Reason);
        Assert.Equal(job.JobId, signal.Metadata?[AgentRunControlMetadataKeys.JobId]);
        Assert.Equal(signal.SignalId, signal.Metadata?[AgentRunControlMetadataKeys.ControlSignalId]);
        Assert.Equal(AgentRunControlSignalKind.Cancel.ToString(), signal.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind]);
        Assert.Equal("stop it", signal.Metadata?[AgentRunControlMetadataKeys.Reason]);
        Assert.NotNull(signal.Metadata?[AgentRunControlMetadataKeys.RequestedAtUtc]);
    }

    [Fact]
    public async Task RequestSuspendAsync_WritesControlSignalAndMarksJob()
    {
        InMemoryAgentRunJobStore jobStore = new();
        InMemoryAgentRunControlStore runControlStore = new();
        AgentRunJobDescriptor job = CreateRunningJob(
            "job-suspend",
            "thread-suspend",
            DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(await jobStore.CreateAsync(job, CreatePayload(job)));
        DefaultAgentRunJobRunner runner = new(
            new BlockingOrchestrator(),
            jobStore,
            runControlStore);

        AgentRunJobDescriptor updated = await runner.RequestSuspendAsync(job.JobId, "pause it");
        AgentRunControlSignal? signal = await runControlStore.GetLatestAsync(job.ThreadId);

        Assert.Equal(AgentRunJobStatus.SuspendRequested, updated.Status);
        Assert.NotNull(signal);
        Assert.Equal(AgentRunControlSignalKind.Suspend, signal.Kind);
        Assert.Equal("pause it", signal.Reason);
        Assert.Equal(job.JobId, signal.Metadata?[AgentRunControlMetadataKeys.JobId]);
        Assert.Equal(signal.SignalId, signal.Metadata?[AgentRunControlMetadataKeys.ControlSignalId]);
        Assert.Equal(AgentRunControlSignalKind.Suspend.ToString(), signal.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind]);
        Assert.Equal("pause it", signal.Metadata?[AgentRunControlMetadataKeys.Reason]);
        Assert.NotNull(signal.Metadata?[AgentRunControlMetadataKeys.RequestedAtUtc]);
    }

    [Fact]
    public async Task TryRequestJobControlAsync_WritesSignalOnlyWhenPreflightPasses()
    {
        InMemoryAgentRuntimeStore runtimeStore = new();
        AgentRunJobDescriptor activeJob = CreateRunningJob(
            "job-control-safe-active",
            "thread-control-safe-active",
            DateTimeOffset.UtcNow.AddMinutes(5));
        AgentRunJobDescriptor queuedJob = CreateQueuedJob("job-control-safe-queued", "thread-control-safe-queued");
        AgentRunJobDescriptor expiredJob = CreateRunningJob(
            "job-control-safe-expired",
            "thread-control-safe-expired",
            DateTimeOffset.UtcNow.AddMinutes(-1));
        AgentRunJobDescriptor completedJob = CreateQueuedJob("job-control-safe-completed", "thread-control-safe-completed")
            with
            {
                Status = AgentRunJobStatus.Completed,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };
        AgentRunJobDescriptor waitingJob = CreateQueuedJob("job-control-safe-waiting", "thread-control-safe-waiting")
            with
            {
                Status = AgentRunJobStatus.WaitingForApproval,
                OwnerId = "waiting-owner",
                Attempt = 1
            };
        Assert.True(await runtimeStore.CreateAsync(activeJob, CreatePayload(activeJob)));
        Assert.True(await runtimeStore.CreateAsync(queuedJob, CreatePayload(queuedJob)));
        Assert.True(await runtimeStore.CreateAsync(expiredJob, CreatePayload(expiredJob)));
        Assert.True(await runtimeStore.CreateAsync(completedJob, CreatePayload(completedJob)));
        Assert.True(await runtimeStore.CreateAsync(waitingJob, CreatePayload(waitingJob)));
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(new SingleResponseModelClient("background complete"))
            .WithToolExecutor(new NoOpToolExecutor())
            .BuildAsync();

        AgentRunJobControlPreflightResult ready = await kernel.PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(
                activeJob.JobId,
                AgentRunControlSignalKind.Cancel));
        AgentRunJobControlPreflightResult terminal = await kernel.PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(
                completedJob.JobId,
                AgentRunControlSignalKind.Suspend));
        AgentRunJobControlPreflightResult queued = await kernel.PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(
                queuedJob.JobId,
                AgentRunControlSignalKind.Cancel));
        AgentRunJobControlPreflightResult expired = await kernel.PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(
                expiredJob.JobId,
                AgentRunControlSignalKind.Suspend));
        AgentRunJobControlPreflightResult waiting = await kernel.PreflightJobControlAsync(
            new AgentRunJobControlPreflightRequest(
                waitingJob.JobId,
                AgentRunControlSignalKind.Cancel));
        AgentRunJobControlRequestResult accepted = await kernel.TryRequestJobCancelAsync(activeJob.JobId, "stop job");
        AgentRunJobControlRequestResult queuedRejected = await kernel.TryRequestJobCancelAsync(queuedJob.JobId, "not running");
        AgentRunJobControlRequestResult expiredRejected = await kernel.TryRequestJobSuspendAsync(expiredJob.JobId, "lease expired");
        AgentRunJobControlRequestResult rejected = await kernel.TryRequestJobSuspendAsync(completedJob.JobId, "too late");
        AgentRunJobControlRequestResult waitingRejected = await kernel.TryRequestJobCancelAsync(waitingJob.JobId, "not executable");
        AgentRunControlSignal? activeSignal = await runtimeStore.GetLatestAsync(activeJob.ThreadId);
        AgentRunControlSignal? queuedSignal = await runtimeStore.GetLatestAsync(queuedJob.ThreadId);
        AgentRunControlSignal? expiredSignal = await runtimeStore.GetLatestAsync(expiredJob.ThreadId);
        AgentRunControlSignal? completedSignal = await runtimeStore.GetLatestAsync(completedJob.ThreadId);
        AgentRunControlSignal? waitingSignal = await runtimeStore.GetLatestAsync(waitingJob.ThreadId);

        Assert.True(ready.CanRequest);
        Assert.Equal(activeJob.JobId, ready.Job?.JobId);
        Assert.False(terminal.CanRequest);
        Assert.Contains(terminal.Issues, issue => issue.Code == AgentRunJobControlPreflightIssueCodes.JobAlreadyTerminal);
        Assert.False(queued.CanRequest);
        Assert.Contains(queued.Issues, issue => issue.Code == AgentRunJobControlPreflightIssueCodes.JobNotControllable);
        Assert.False(expired.CanRequest);
        Assert.Contains(expired.Issues, issue => issue.Code == AgentRunJobControlPreflightIssueCodes.JobNotControllable);
        Assert.False(waiting.CanRequest);
        Assert.Contains(waiting.Issues, issue => issue.Code == AgentRunJobControlPreflightIssueCodes.JobNotControllable);
        Assert.True(accepted.IsAccepted);
        Assert.Equal(AgentRunJobStatus.CancelRequested, accepted.Job?.Status);
        Assert.NotNull(activeSignal);
        Assert.Equal(AgentRunControlSignalKind.Cancel, activeSignal.Kind);
        Assert.Equal(activeJob.JobId, activeSignal.Metadata?[AgentRunControlMetadataKeys.JobId]);
        Assert.False(queuedRejected.IsAccepted);
        Assert.Null(queuedSignal);
        Assert.Equal(
            AgentRunJobStatus.Queued,
            (await ((IAgentRunJobStore)runtimeStore).GetAsync(queuedJob.JobId))?.Status);
        Assert.False(expiredRejected.IsAccepted);
        Assert.Null(expiredSignal);
        Assert.Equal(
            AgentRunJobStatus.Running,
            (await ((IAgentRunJobStore)runtimeStore).GetAsync(expiredJob.JobId))?.Status);
        Assert.False(rejected.IsAccepted);
        Assert.Null(rejected.Job);
        Assert.Null(completedSignal);
        Assert.False(waitingRejected.IsAccepted);
        Assert.Null(waitingSignal);

        DefaultAgentRunJobRunner directRunner = new(new BlockingOrchestrator(), runtimeStore, runtimeStore);
        await Assert.ThrowsAsync<InvalidOperationException>(() => directRunner.RequestCancelAsync(queuedJob.JobId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => directRunner.RequestSuspendAsync(expiredJob.JobId));
        Assert.Null(await runtimeStore.GetLatestAsync(queuedJob.ThreadId));
        Assert.Null(await runtimeStore.GetLatestAsync(expiredJob.ThreadId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => directRunner.RequestCancelAsync(waitingJob.JobId));
        Assert.Null(await runtimeStore.GetLatestAsync(waitingJob.ThreadId));
    }

    [Fact]
    public async Task TryAcquireAsync_PreventsOtherOwnerUntilLeaseExpires()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor job = CreateQueuedJob("job-lease", "thread-lease");
        Assert.True(await jobStore.CreateAsync(job, CreatePayload(job)));

        AgentRunJobDescriptor? firstAcquire = await jobStore.TryAcquireAsync(
            job.JobId,
            "runner-a",
            TimeSpan.FromMinutes(1),
            now);
        AgentRunJobDescriptor? blockedAcquire = await jobStore.TryAcquireAsync(
            job.JobId,
            "runner-b",
            TimeSpan.FromMinutes(1),
            now.AddSeconds(30));
        AgentRunJobDescriptor? expiredAcquire = await jobStore.TryAcquireAsync(
            job.JobId,
            "runner-b",
            TimeSpan.FromMinutes(1),
            now.AddMinutes(2));

        Assert.NotNull(firstAcquire);
        Assert.Equal("runner-a", firstAcquire.OwnerId);
        Assert.Equal(1, firstAcquire.Attempt);
        Assert.Null(blockedAcquire);
        Assert.NotNull(expiredAcquire);
        Assert.Equal("runner-b", expiredAcquire.OwnerId);
        Assert.Equal(2, expiredAcquire.Attempt);
    }

    [Fact]
    public async Task HeartbeatAsync_RenewsRunnerLease()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset acquiredAt = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor job = CreateQueuedJob("job-heartbeat", "thread-heartbeat");
        Assert.True(await jobStore.CreateAsync(job, CreatePayload(job)));
        AgentRunJobDescriptor? acquired = await jobStore.TryAcquireAsync(
            job.JobId,
            "runner-heartbeat",
            TimeSpan.FromMinutes(1),
            acquiredAt);
        DefaultAgentRunJobRunner runner = new(
            new BlockingOrchestrator(),
            jobStore,
            ownerId: "runner-heartbeat",
            leaseDuration: TimeSpan.FromMinutes(5));

        AgentRunJobDescriptor renewed = await runner.HeartbeatAsync(
            AgentRunJobLeaseIdentity.FromDescriptor(acquired!));

        Assert.NotNull(acquired);
        Assert.Equal("runner-heartbeat", renewed.OwnerId);
        Assert.True(renewed.LeaseUntilUtc > acquired.LeaseUntilUtc);
        Assert.True(renewed.HeartbeatAtUtc > acquired.HeartbeatAtUtc);
    }

    [Fact]
    public async Task RecoverAsync_MarksExpiredRunningJobsFailed()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor expired = CreateRunningJob(
            "job-expired-fail",
            "thread-expired-fail",
            now.AddMinutes(-1));
        Assert.True(await jobStore.CreateAsync(expired, CreatePayload(expired)));
        DefaultAgentRunJobRunner runner = new(new BlockingOrchestrator(), jobStore);

        IReadOnlyList<AgentRunJobDescriptor> recovered = await runner.RecoverAsync(
            new AgentRunJobRecoveryPolicy(
                AgentRunJobRecoveryAction.MarkFailed,
                now,
                "runner disappeared"));

        AgentRunJobDescriptor failed = Assert.Single(recovered);
        Assert.Equal(AgentRunJobStatus.Failed, failed.Status);
        Assert.Equal("runner disappeared", failed.Error);
        Assert.Null(failed.OwnerId);
        Assert.Null(failed.LeaseUntilUtc);
    }

    [Fact]
    public async Task RecoverAsync_RequeuesExpiredRunningJobs()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor expired = CreateRunningJob(
            "job-expired-requeue",
            "thread-expired-requeue",
            now.AddMinutes(-1));
        Assert.True(await jobStore.CreateAsync(expired, CreatePayload(expired)));
        DefaultAgentRunJobRunner runner = new(new BlockingOrchestrator(), jobStore);

        IReadOnlyList<AgentRunJobDescriptor> recovered = await runner.RecoverAsync(
            new AgentRunJobRecoveryPolicy(
                AgentRunJobRecoveryAction.Requeue,
                now,
                "lease expired"));

        AgentRunJobDescriptor requeued = Assert.Single(recovered);
        Assert.Equal(AgentRunJobStatus.Queued, requeued.Status);
        Assert.Equal("lease expired", requeued.Error);
        Assert.Null(requeued.OwnerId);
        Assert.Null(requeued.LeaseUntilUtc);
        Assert.Null(requeued.StartedAtUtc);
    }

    [Theory]
    [InlineData(AgentRunJobStatus.CancelRequested)]
    [InlineData(AgentRunJobStatus.SuspendRequested)]
    public async Task RecoverAsync_RequeuesExpiredControlRequestedJobs(AgentRunJobStatus requestedStatus)
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor expired = CreateRunningJob(
            $"job-expired-{requestedStatus}",
            $"thread-expired-{requestedStatus}",
            now.AddMinutes(-1)) with
        {
            Status = requestedStatus
        };
        Assert.True(await jobStore.CreateAsync(expired, CreatePayload(expired)));
        DefaultAgentRunJobRunner runner = new(new BlockingOrchestrator(), jobStore);

        IReadOnlyList<AgentRunJobDescriptor> recovered = await runner.RecoverAsync(
            new AgentRunJobRecoveryPolicy(
                AgentRunJobRecoveryAction.Requeue,
                now,
                "control lease expired"));

        AgentRunJobDescriptor requeued = Assert.Single(recovered);
        Assert.Equal(AgentRunJobStatus.Queued, requeued.Status);
        Assert.Equal("control lease expired", requeued.Error);
        Assert.Null(requeued.OwnerId);
        Assert.Null(requeued.LeaseUntilUtc);
        Assert.Null(requeued.HeartbeatAtUtc);
    }

    [Fact]
    public async Task DispatchQueuedAsync_SkipsJobBeforeNextAttempt()
    {
        InMemoryAgentRunJobStore jobStore = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentProfile agent = AgentProfile.CreateBasic("agent-scheduled", "Scheduled", "Test agent.");
        AgentRunJobDescriptor job = CreateQueuedJob("job-scheduled", "thread-scheduled") with
        {
            AgentId = agent.AgentId,
            NextAttemptAtUtc = now.AddMinutes(5)
        };
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: new AgentRunRequest(
                job.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "scheduled"),
                job.ThreadId));
        Assert.True(await jobStore.CreateAsync(job, payload));
        DefaultAgentRunJobRunner runner = new(new BlockingOrchestrator(), jobStore);

        IReadOnlyList<AgentRunJobDescriptor> dispatched = await runner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(MaxCount: 10, NowUtc: now));
        AgentRunJobDescriptor? stored = await jobStore.GetAsync(job.JobId);

        Assert.Empty(dispatched);
        Assert.Equal(AgentRunJobStatus.Queued, stored?.Status);
        Assert.Equal(0, stored?.Attempt);
        Assert.Equal(job.NextAttemptAtUtc, stored?.NextAttemptAtUtc);
    }

    [Fact]
    public async Task DispatchQueuedAsync_RequeuesFailedJobUntilMaxAttempts()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-retry", "Retry", "Test agent.");
        AgentRunJobDescriptor job = CreateQueuedJob("job-retry", "thread-retry") with
        {
            AgentId = agent.AgentId
        };
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: new AgentRunRequest(
                job.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "retry"),
                job.ThreadId));
        Assert.True(await jobStore.CreateAsync(job, payload));
        RetryPublicationRecorder publication = new();
        await using DefaultAgentRunJobRunner runner = new(
            new ThrowingOrchestrator("transient failure"),
            jobStore,
            ownerId: "runner-retry",
            orchestrationEventRecorder: publication,
            retryPolicy: new AgentRunJobRetryPolicy(
                MaxAttempts: 2,
                InitialDelay: TimeSpan.FromSeconds(30)));

        await runner.DispatchQueuedAsync(new AgentRunJobDispatchRequest(NowUtc: DateTimeOffset.UtcNow));
        await publication.Retry.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AgentRunJobDescriptor requeued = Assert.IsType<AgentRunJobDescriptor>(await jobStore.GetAsync(job.JobId));
        Assert.Equal(AgentRunJobStatus.Queued, requeued.Status);
        Assert.Equal(1, requeued.Attempt);

        Assert.Equal("transient failure", requeued.Error);
        Assert.NotNull(requeued.NextAttemptAtUtc);
        Assert.Null(requeued.OwnerId);
        Assert.Null(requeued.LeaseUntilUtc);

        await runner.DispatchQueuedAsync(new AgentRunJobDispatchRequest(NowUtc: requeued.NextAttemptAtUtc.Value.AddSeconds(1)));
        await publication.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AgentRunJobDescriptor failed = Assert.IsType<AgentRunJobDescriptor>(await jobStore.GetAsync(job.JobId));
        Assert.Equal(AgentRunJobStatus.Failed, failed.Status);
        Assert.Equal(2, failed.Attempt);

        Assert.Equal("transient failure", failed.Error);
        Assert.Null(failed.NextAttemptAtUtc);
        Assert.Equal("runner-retry", failed.OwnerId);
    }

    [Fact]
    public async Task SubmitRunAsync_Throws_WhenJobRunnerIsNotConfigured()
    {
        AgentKernel kernel = await CreateKernelAsync(runJobStore: null);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            kernel.SubmitRunAsync(
                AgentProfile.CreateBasic("agent-no-job", "No Job", "Test agent."),
                new AgentRunRequest(
                    "session-no-job",
                    MultimodalMessageFactory.Text(MessageRole.User, "background"))));

        Assert.Contains("job runner is not configured", exception.Message);
    }

    private static async Task<AgentKernel> CreateKernelAsync(InMemoryAgentRunJobStore? runJobStore)
    {
        AgentKernelBuilder builder = AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new SingleResponseModelClient("background complete"))
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore());

        if (runJobStore is not null)
        {
            builder.WithRunJobStore(runJobStore);
        }

        return await builder.BuildAsync();
    }

    private static AgentRunJobDescriptor CreateQueuedJob(string jobId, string threadId)
    {
        return new AgentRunJobDescriptor(
            jobId,
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            "agent-control",
            "session-control",
            threadId,
            DateTimeOffset.UtcNow);
    }

    private static AgentRunJobPayload CreatePayload(AgentRunJobDescriptor job)
    {
        AgentProfile agent = AgentProfile.CreateBasic(job.AgentId, "Job test", "Test agent.");
        return new AgentRunJobPayload(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: new AgentRunRequest(
                job.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "job test"),
                job.ThreadId));
    }

    private static AgentRunJobDescriptor CreateRunningJob(
        string jobId,
        string threadId,
        DateTimeOffset leaseUntilUtc)
    {
        return new AgentRunJobDescriptor(
            jobId,
            AgentRunJobKind.Run,
            AgentRunJobStatus.Running,
            "agent-control",
            "session-control",
            threadId,
            DateTimeOffset.UtcNow.AddMinutes(-2),
            DateTimeOffset.UtcNow.AddMinutes(-2),
            OwnerId: "expired-runner",
            LeaseUntilUtc: leaseUntilUtc,
            HeartbeatAtUtc: leaseUntilUtc.AddMinutes(-5),
            Attempt: 1);
    }


    private static async Task<AgentRunJobDescriptor> WaitForJobStatusAsync(
        IAgentRunJobStore jobStore,
        string jobId,
        AgentRunJobStatus expectedStatus)
    {
        return await WaitForJobAsync(jobStore, jobId, job => job.Status == expectedStatus);
    }

    private static async Task<AgentRunJobDescriptor> WaitForJobAsync(
        IAgentRunJobStore jobStore,
        string jobId,
        Func<AgentRunJobDescriptor, bool> predicate)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            AgentRunJobDescriptor? job = await jobStore.GetAsync(jobId);
            if (job is not null && predicate(job))
            {
                return job;
            }

            await Task.Delay(25, timeout.Token);
        }

        AgentRunJobDescriptor? latest = await jobStore.GetAsync(jobId);
        throw new TimeoutException(
            $"Job '{jobId}' did not reach the expected condition. Latest status: '{latest?.Status}', attempt: '{latest?.Attempt}'.");
    }

    // The runner emits these notifications after publishing the corresponding state.
    // A timer polling on the same scheduler can miss the last transition at its deadline.
    private sealed class RetryPublicationRecorder : IOrchestrationEventRecorder
    {
        public TaskCompletionSource Retry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RecordAsync(OrchestrationEvent item, CancellationToken cancellationToken = default)
        {
            if (item.EventType == OrchestrationEventType.JobRetryScheduled) Retry.TrySetResult();
            if (item.EventType == OrchestrationEventType.JobFailed) Failed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class SingleResponseModelClient : IModelClient
    {
        private readonly string _text;

        public SingleResponseModelClient(string text)
        {
            _text = text;
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, _text),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class NoOpToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class BlockingOrchestrator : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunResult> ResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class ThrowingOrchestrator : IAgentOrchestrator
    {
        private readonly string _message;

        public ThrowingOrchestrator(string message)
        {
            _message = message;
        }

        public Task<AgentRunResult> RunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(_message);
        }

        public Task<AgentRunResult> ResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(_message);
        }
    }

    private sealed class AlwaysThrowingEventRecorder : IOrchestrationEventRecorder
    {
        public Task RecordAsync(
            OrchestrationEvent @event,
            CancellationToken cancellationToken = default)
        {
            throw new IOException("observer unavailable");
        }
    }

    private sealed class SuccessfulOrchestrator : IAgentOrchestrator
    {
        private readonly string _text;

        public SuccessfulOrchestrator(string text)
        {
            _text = text;
        }

        public Task<AgentRunResult> RunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            SessionDescriptor session = new(request.SessionId, agent.AgentId, now);
            ConversationThread thread = new(
                request.ThreadId!,
                request.SessionId,
                agent.AgentId,
                ConversationThreadStatus.Completed,
                now,
                now);
            return Task.FromResult(new AgentRunResult(
                session,
                thread,
                MultimodalMessageFactory.Text(MessageRole.Assistant, _text),
                Array.Empty<ToolResult>(),
                null,
                null,
                true));
        }

        public Task<AgentRunResult> ResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
