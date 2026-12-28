using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunJobLeaseMaintenanceTests
{
    private static readonly AgentRunJobLeaseMaintenancePolicy Policy = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(2));

    [Fact]
    public void DefaultPolicy_DerivesHeartbeatAndRetryCadenceFromLeaseDuration()
    {
        AgentRunJobLeaseMaintenancePolicy policy =
            AgentRunJobLeaseMaintenancePolicy.CreateDefault(TimeSpan.FromMinutes(6));

        Assert.Equal(TimeSpan.FromMinutes(6), policy.LeaseDuration);
        Assert.Equal(TimeSpan.FromMinutes(2), policy.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.TransientFailureRetryInterval);
    }

    [Fact]
    public async Task AutomaticHeartbeat_RenewsLeaseAndStopsBeforeFinalization()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 0, 0, 0, TimeSpan.Zero));
        DateTimeOffset startedAtUtc = time.GetUtcNow();
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "automatic");
        await orchestrator.Started.Task;
        Assert.Equal(TimeSpan.FromSeconds(10), await delays.CompleteNextAsync());
        await store.WaitForSuccessfulRenewalCountAsync(1);

        AgentRunJobDescriptor running = Assert.IsType<AgentRunJobDescriptor>(await store.GetAsync(submitted.JobId));
        Assert.Equal(time.GetUtcNow().Add(Policy.LeaseDuration), running.LeaseUntilUtc);
        Assert.Equal(time.GetUtcNow(), running.HeartbeatAtUtc);

        for (int expectedRenewalCount = 2; expectedRenewalCount <= 10; expectedRenewalCount++)
        {
            Assert.Equal(Policy.HeartbeatInterval, await delays.CompleteNextAsync());
            await store.WaitForSuccessfulRenewalCountAsync(expectedRenewalCount);
        }

        AgentRunJobLeaseIdentity[] renewedLeases = store.RenewedLeases.ToArray();
        Assert.Equal(10, renewedLeases.Length);
        Assert.All(renewedLeases, renewedLease => Assert.Equal(renewedLeases[0], renewedLease));
        Assert.True(time.GetUtcNow() > startedAtUtc.Add(Policy.LeaseDuration * 3));

        orchestrator.Complete("done");
        await store.Finalized.Task;
        await delays.WaitUntilIdleAsync();

        Assert.Equal(1, store.FinalizeCount);
        Assert.Equal(AgentRunJobStatus.Completed, (await store.GetAsync(submitted.JobId))?.Status);
    }

    [Fact]
    public async Task WorkflowFailure_IsNotMaskedByTransientHeartbeatFailure()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 0, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new()
        {
            OnRenew = (_, _, _, _) => throw new IOException("heartbeat unavailable")
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "workflow-failure");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await store.WaitForRenewalCountAsync(1);
        orchestrator.Fail(new InvalidOperationException("workflow failed"));
        await store.Finalized.Task;

        AgentRunJobDescriptor failed = Assert.IsType<AgentRunJobDescriptor>(await store.GetAsync(submitted.JobId));
        Assert.Equal(AgentRunJobStatus.Failed, failed.Status);
        Assert.Equal("workflow failed", failed.Error);
        Assert.Equal(1, store.FinalizeCount);
    }

    [Fact]
    public async Task TransientRenewalFailure_RetriesBeforeAuthoritativeDeadline()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 1, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        int attempt = 0;
        store.OnRenew = (lease, duration, nowUtc, cancellationToken) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
            {
                throw new IOException("temporary store outage");
            }

            return store.Inner.RenewLeaseAsync(lease, duration, nowUtc, cancellationToken);
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "transient");
        await orchestrator.Started.Task;
        Assert.Equal(Policy.HeartbeatInterval, await delays.CompleteNextAsync());
        await store.WaitForRenewalCountAsync(1);
        Assert.Equal(Policy.TransientFailureRetryInterval, await delays.CompleteNextAsync());
        await store.WaitForSuccessfulRenewalCountAsync(1);

        AgentRunJobDescriptor renewed = Assert.IsType<AgentRunJobDescriptor>(await store.GetAsync(submitted.JobId));
        Assert.Equal(time.GetUtcNow().Add(Policy.LeaseDuration), renewed.LeaseUntilUtc);

        orchestrator.Complete("recovered");
        await store.Finalized.Task;
        Assert.Equal(1, store.FinalizeCount);
    }

    [Fact]
    public async Task AuthoritativeRenewalRejection_CancelsExecutionAndNeverFinalizes()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 2, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        store.OnRenew = (lease, _, _, _) => Task.FromException<AgentRunJobDescriptor>(
            new AgentRunJobLeaseOwnershipLostException(lease, "lease moved to another owner"));
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "rejected");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await store.WaitForRenewalCountAsync(1);
        await ObserveCancellationAsync(orchestrator.ExecutionToken);
        await delays.WaitUntilIdleAsync();
        await YieldForBackgroundCompletionAsync();

        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
        Assert.Equal(AgentRunJobStatus.Running, (await store.GetAsync(submitted.JobId))?.Status);
    }

    [Fact]
    public async Task OwnershipLossThroughDefaultRuntime_DoesNotPersistUserCancellationState()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 2, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        store.OnRenew = (lease, _, _, _) => Task.FromException<AgentRunJobDescriptor>(
            new AgentRunJobLeaseOwnershipLostException(lease, "lease reassigned"));
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        BlockingModelClient modelClient = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(conversationStore)
            .WithThreadStateStore(threadStateStore)
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();
        DefaultAgentRunJobRunner runner = CreateRunner(kernel.Orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "real-runtime-loss");
        await modelClient.Started.Task;
        await delays.CompleteNextAsync();
        await ObserveCancellationAsync(modelClient.ExecutionToken);
        await delays.WaitUntilIdleAsync();
        await YieldForBackgroundCompletionAsync();

        ConversationThread thread = Assert.IsType<ConversationThread>(
            await threadStateStore.GetAsync(submitted.ThreadId));
        WorkflowCheckpoint? checkpoint = await threadStateStore.GetLatestCheckpointAsync(submitted.ThreadId);
        Assert.NotEqual(ConversationThreadStatus.Cancelled, thread.Status);
        Assert.True(checkpoint is null || checkpoint.Kind != WorkflowCheckpointKind.Cancelled);
        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));

        await runner.DisposeAsync();
        await kernel.DisposeAsync();
    }

    [Fact]
    public async Task RenewalThatDoesNotFinishBeforeDeadline_FailsClosedAndCancelsExecution()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 3, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        store.OnRenew = (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken);
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "deadline");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await store.WaitForRenewalCountAsync(1);
        Assert.Equal(TimeSpan.FromSeconds(20), await delays.CompleteNextAsync());
        await ObserveCancellationAsync(orchestrator.ExecutionToken);
        await delays.WaitUntilIdleAsync();
        await YieldForBackgroundCompletionAsync();

        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
    }

    [Fact]
    public async Task OwnershipLossWinsWhenWorkflowCompletesDuringInFlightRenewal()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 4, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        TaskCompletionSource<AgentRunJobDescriptor> renewal = NewCompletion<AgentRunJobDescriptor>();
        TaskCompletionSource renewalEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentRunJobLeaseIdentity? observedLease = null;
        store.OnRenew = (lease, _, _, _) =>
        {
            observedLease = lease;
            renewalEntered.TrySetResult();
            return renewal.Task;
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "completion-race");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await renewalEntered.Task;

        orchestrator.Complete("candidate-success");
        renewal.SetException(new AgentRunJobLeaseOwnershipLostException(observedLease!, "new owner won"));
        await ObserveCancellationAsync(orchestrator.ExecutionToken);
        await delays.WaitUntilIdleAsync();
        await YieldForBackgroundCompletionAsync();

        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
    }

    [Fact]
    public async Task RenewalObservedAtPriorDeadline_DoesNotRestoreAuthority()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 5, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        TaskCompletionSource<AgentRunJobDescriptor> renewal = NewCompletion<AgentRunJobDescriptor>();
        TaskCompletionSource renewalEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnRenew = (_, _, _, _) =>
        {
            renewalEntered.TrySetResult();
            return renewal.Task;
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "deadline-race");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await renewalEntered.Task;
        time.Advance(TimeSpan.FromSeconds(20));
        AgentRunJobDescriptor running = Assert.IsType<AgentRunJobDescriptor>(await store.GetAsync(submitted.JobId));
        renewal.SetResult(running with
        {
            HeartbeatAtUtc = time.GetUtcNow(),
            LeaseUntilUtc = time.GetUtcNow().Add(Policy.LeaseDuration)
        });

        await ObserveCancellationAsync(orchestrator.ExecutionToken);
        await delays.WaitUntilIdleAsync();
        await YieldForBackgroundCompletionAsync();

        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
    }

    [Fact]
    public async Task SuccessfulRenewal_ReplacesDeadlineWhenStoreReturnsShorterLease()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 5, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        int renewalAttempt = 0;
        store.OnRenew = async (lease, _, nowUtc, cancellationToken) =>
        {
            if (Interlocked.Increment(ref renewalAttempt) == 1)
            {
                AgentRunJobDescriptor running = Assert.IsType<AgentRunJobDescriptor>(await store.Inner.GetAsync(
                    lease.JobId,
                    cancellationToken));
                return running with
                {
                    HeartbeatAtUtc = nowUtc,
                    LeaseUntilUtc = nowUtc.AddSeconds(15)
                };
            }

            return await WaitForCancellationAsync(cancellationToken);
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        await SubmitAsync(runner, "shorter-deadline");
        await orchestrator.Started.Task;
        await delays.CompleteNextAsync();
        await store.WaitForRenewalCountAsync(1);
        Assert.Equal(Policy.HeartbeatInterval, await delays.CompleteNextAsync());
        await store.WaitForRenewalCountAsync(2);
        Assert.Equal(TimeSpan.FromSeconds(5), await delays.CompleteNextAsync());
        await ObserveCancellationAsync(orchestrator.ExecutionToken);

        Assert.Equal(0, store.FinalizeCount);
    }

    [Fact]
    public async Task BuilderCreatedKernel_DisposesOwnedDefaultRunnerWithoutPersistingCancellation()
    {
        InMemoryAgentRunJobStore jobStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        BlockingModelClient modelClient = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(threadStateStore)
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .WithRunJobStore(jobStore)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic("agent-kernel-shutdown", "Shutdown", "Shutdown test.");
        AgentRunRequest request = new(
            "session-kernel-shutdown",
            MultimodalMessageFactory.Text(MessageRole.User, "block"),
            "thread-kernel-shutdown",
            Options: new AgentRunOptions(RunId: "job-kernel-shutdown"));

        AgentRunJobDescriptor submitted = await kernel.SubmitRunAsync(agent, request);
        await modelClient.Started.Task;
        await kernel.DisposeAsync();

        ConversationThread thread = Assert.IsType<ConversationThread>(
            await threadStateStore.GetAsync(submitted.ThreadId));
        Assert.NotEqual(ConversationThreadStatus.Cancelled, thread.Status);
        Assert.Null(await threadStateStore.GetLatestCheckpointAsync(submitted.ThreadId));
        Assert.Null(await jobStore.GetResultAsync(submitted.JobId));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => kernel.SubmitRunAsync(agent, request));
    }

    [Fact]
    public async Task KernelDoesNotDisposeHostSuppliedRunner()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 6, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner hostRunner = CreateRunner(orchestrator, store, time, delays);
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new BlockingModelClient())
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .WithRunJobRunner(hostRunner)
            .BuildAsync();

        await kernel.DisposeAsync();
        AgentRunJobDescriptor submitted = await SubmitAsync(hostRunner, "host-owned-runner");
        await orchestrator.Started.Task;

        Assert.Equal(AgentRunJobStatus.Running, (await store.GetAsync(submitted.JobId))?.Status);
        await hostRunner.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_StopsHeartbeatAndExecutionAndRejectsNewJobs()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 6, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "shutdown");
        await orchestrator.Started.Task;
        await runner.DisposeAsync();

        await delays.WaitUntilIdleAsync();
        Assert.True(orchestrator.ExecutionToken.IsCancellationRequested);
        Assert.Equal(0, store.FinalizeCount);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => SubmitAsync(runner, "after-shutdown"));
    }

    [Fact]
    public async Task DisposeAsync_WaitsForBlockedCreateAndLeavesAcceptedSubmissionDurablyQueued()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 7, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        TaskCompletionSource createEntered = NewCompletion();
        TaskCompletionSource releaseCreate = NewCompletion();
        CancellationToken createToken = default;
        store.OnCreate = async (job, payload, cancellationToken) =>
        {
            createToken = cancellationToken;
            createEntered.TrySetResult();
            await releaseCreate.Task;
            return await store.Inner.CreateAsync(job, payload);
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        Task<AgentRunJobDescriptor> submission = SubmitAsync(runner, "blocked-create");
        await createEntered.Task;
        Task disposal = runner.DisposeAsync().AsTask();
        await ObserveCancellationAsync(createToken);
        Assert.False(disposal.IsCompleted);

        releaseCreate.TrySetResult();
        AgentRunJobDescriptor submitted = await submission;
        await disposal;

        Assert.False(orchestrator.Started.Task.IsCompleted);
        Assert.Equal(AgentRunJobStatus.Queued, (await store.GetAsync(submitted.JobId))?.Status);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
    }

    [Fact]
    public async Task DisposeAsync_CancelsAndAwaitsBlockedAcquisition()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 7, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        TaskCompletionSource acquireEntered = NewCompletion();
        TaskCompletionSource acquireCancellationObserved = NewCompletion();
        TaskCompletionSource releaseAcquire = NewCompletion();
        store.OnAcquire = async (_, _, _, _, cancellationToken) =>
        {
            acquireEntered.TrySetResult();
            using CancellationTokenRegistration registration = cancellationToken.Register(
                () => acquireCancellationObserved.TrySetResult());
            await acquireCancellationObserved.Task;
            await releaseAcquire.Task;
            return null;
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays);

        AgentRunJobDescriptor submitted = await SubmitAsync(runner, "blocked-acquire");
        await acquireEntered.Task;
        Task disposal = runner.DisposeAsync().AsTask();
        await acquireCancellationObserved.Task;
        Assert.False(disposal.IsCompleted);

        releaseAcquire.TrySetResult();
        await disposal;

        Assert.False(orchestrator.Started.Task.IsCompleted);
        Assert.Equal(AgentRunJobStatus.Queued, (await store.GetAsync(submitted.JobId))?.Status);
        Assert.Null(await store.GetResultAsync(submitted.JobId));
    }

    [Fact]
    public async Task DisposeAsync_RejectsEveryMutatingRunnerEntryPoint()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 8, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        DefaultAgentRunJobRunner runner = CreateRunner(new ControlledOrchestrator(), store, time, delays);
        await runner.DisposeAsync();
        AgentRunJobLeaseIdentity lease = new("job-after-dispose", 1, "round8-runner");

        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.HeartbeatAsync(lease));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.RecoverAsync(new AgentRunJobRecoveryPolicy(
            AgentRunJobRecoveryAction.LeaveUnchanged)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.DispatchQueuedAsync(new AgentRunJobDispatchRequest(
            MaxCount: 0)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.RequestCancelAsync("job-after-dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.RequestSuspendAsync("job-after-dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => SubmitAsync(runner, "after-dispose-all"));
    }

    [Fact]
    public async Task DispatchShutdownRace_DoesNotReportJobDispatchedWhenExecutionWasNotStarted()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 8, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        RecordingEventRecorder eventRecorder = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-dispatch-race", "Dispatch", "Dispatch race test.");
        AgentRunRequest request = new(
            "session-dispatch-race",
            MultimodalMessageFactory.Text(MessageRole.User, "dispatch"),
            "thread-dispatch-race",
            Options: new AgentRunOptions(RunId: "job-dispatch-race"));
        AgentRunJobDescriptor queued = new(
            "job-dispatch-race",
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            agent.AgentId,
            request.SessionId,
            request.ThreadId!,
            time.GetUtcNow());
        AgentRunJobPayload payload = new(queued.JobId, queued.Kind, agent, RunRequest: request);
        Assert.True(await store.Inner.CreateAsync(queued, payload));
        TaskCompletionSource payloadReadEntered = NewCompletion();
        TaskCompletionSource releasePayloadRead = NewCompletion();
        store.OnGetPayload = async (_, _) =>
        {
            payloadReadEntered.TrySetResult();
            await releasePayloadRead.Task;
            return payload;
        };
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(
            orchestrator,
            store,
            time,
            delays,
            eventRecorder);

        Task<IReadOnlyList<AgentRunJobDescriptor>> dispatch = runner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(MaxCount: 1, NowUtc: time.GetUtcNow()));
        await payloadReadEntered.Task;
        Task disposal = runner.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        releasePayloadRead.TrySetResult();

        Assert.Empty(await dispatch);
        await disposal;
        Assert.False(orchestrator.Started.Task.IsCompleted);
        Assert.DoesNotContain(
            eventRecorder.Events,
            @event => @event.EventType == OrchestrationEventType.JobDispatched);
        Assert.Equal(AgentRunJobStatus.Queued, (await store.GetAsync(queued.JobId))?.Status);
    }

    [Fact]
    public async Task Dispatch_StartBarrierPublishesDispatchedBeforeFastExecutionEvents()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 9, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        (AgentRunJobDescriptor queued, _) = await SeedQueuedRunAsync(store, time, "barrier-order");
        DispatchBarrierEventRecorder eventRecorder = new(blockDispatch: true);
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays, eventRecorder);

        Task<IReadOnlyList<AgentRunJobDescriptor>> dispatch = runner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(MaxCount: 1, NowUtc: time.GetUtcNow()));
        await eventRecorder.DispatchEntered.Task;
        Assert.False(orchestrator.Started.Task.IsCompleted);

        eventRecorder.ReleaseDispatch.TrySetResult();
        Assert.Single(await dispatch);
        await orchestrator.Started.Task;
        orchestrator.Complete("fast");
        await store.Finalized.Task;
        await runner.DisposeAsync();

        OrchestrationEventType[] orderedEvents = eventRecorder.Events
            .Where(@event => string.Equals(
                @event.Metadata?[AgentRunJobMetadataKeys.JobId],
                queued.JobId,
                StringComparison.Ordinal))
            .Select(@event => @event.EventType)
            .ToArray();
        int dispatchedIndex = Array.IndexOf(orderedEvents, OrchestrationEventType.JobDispatched);
        int acquiredIndex = Array.IndexOf(orderedEvents, OrchestrationEventType.JobAcquired);
        int startedIndex = Array.IndexOf(orderedEvents, OrchestrationEventType.JobStarted);
        Assert.True(dispatchedIndex >= 0);
        Assert.True(acquiredIndex > dispatchedIndex);
        Assert.True(startedIndex > acquiredIndex);
    }

    [Fact]
    public async Task Dispatch_EventFailureDoesNotSuppressAcceptedExecutionOrLeak()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 9, 30, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        (AgentRunJobDescriptor queued, _) = await SeedQueuedRunAsync(store, time, "barrier-failure");
        DispatchBarrierEventRecorder eventRecorder = new(throwOnDispatch: true);
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays, eventRecorder);

        IReadOnlyList<AgentRunJobDescriptor> dispatched = await runner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(MaxCount: 1, NowUtc: time.GetUtcNow()));
        Assert.Single(dispatched);
        await orchestrator.Started.Task;
        orchestrator.Complete("observer-independent");
        await store.Finalized.Task;
        await runner.DisposeAsync();

        Assert.Equal(AgentRunJobStatus.Completed, (await store.GetAsync(queued.JobId))?.Status);
        Assert.NotNull(await store.GetResultAsync(queued.JobId));
        Assert.DoesNotContain(
            eventRecorder.Events,
            @event => @event.EventType == OrchestrationEventType.JobDispatched);
    }

    [Fact]
    public async Task Dispatch_ShutdownWhileStartBarrierHeldCleansUpWithoutExecuting()
    {
        ManualTimeProvider time = new(new DateTimeOffset(2026, 9, 8, 10, 0, 0, TimeSpan.Zero));
        ControlledDelay delays = new(time);
        ScriptedJobStore store = new();
        (AgentRunJobDescriptor queued, _) = await SeedQueuedRunAsync(store, time, "barrier-shutdown");
        DispatchBarrierEventRecorder eventRecorder = new(blockDispatch: true);
        ControlledOrchestrator orchestrator = new();
        DefaultAgentRunJobRunner runner = CreateRunner(orchestrator, store, time, delays, eventRecorder);

        Task<IReadOnlyList<AgentRunJobDescriptor>> dispatch = runner.DispatchQueuedAsync(
            new AgentRunJobDispatchRequest(MaxCount: 1, NowUtc: time.GetUtcNow()));
        await eventRecorder.DispatchEntered.Task;
        Task disposal = runner.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        Assert.False(orchestrator.Started.Task.IsCompleted);

        eventRecorder.ReleaseDispatch.TrySetResult();
        Assert.Empty(await dispatch);
        await disposal;

        Assert.False(orchestrator.Started.Task.IsCompleted);
        Assert.Equal(AgentRunJobStatus.Queued, (await store.GetAsync(queued.JobId))?.Status);
    }

    private static DefaultAgentRunJobRunner CreateRunner(
        IAgentOrchestrator orchestrator,
        IAgentRunJobStore store,
        TimeProvider timeProvider,
        ControlledDelay delays,
        IOrchestrationEventRecorder? eventRecorder = null)
    {
        return new DefaultAgentRunJobRunner(
            orchestrator,
            store,
            runControlStore: null,
            logger: null,
            ownerId: "round8-runner",
            retryPolicy: null,
            eventRecorder,
            Policy,
            timeProvider,
            delays.DelayAsync);
    }

    private static Task<AgentRunJobDescriptor> SubmitAsync(
        DefaultAgentRunJobRunner runner,
        string suffix)
    {
        return runner.SubmitRunAsync(
            AgentProfile.CreateBasic($"agent-{suffix}", "Lease", "Lease maintenance test."),
            new AgentRunRequest(
                $"session-{suffix}",
                MultimodalMessageFactory.Text(MessageRole.User, suffix),
                $"thread-{suffix}",
                Options: new AgentRunOptions(RunId: $"job-{suffix}")));
    }

    private static async Task<(AgentRunJobDescriptor Job, AgentRunJobPayload Payload)> SeedQueuedRunAsync(
        ScriptedJobStore store,
        ManualTimeProvider time,
        string suffix)
    {
        AgentProfile agent = AgentProfile.CreateBasic($"agent-{suffix}", "Dispatch", "Dispatch barrier test.");
        AgentRunRequest request = new(
            $"session-{suffix}",
            MultimodalMessageFactory.Text(MessageRole.User, suffix),
            $"thread-{suffix}",
            Options: new AgentRunOptions(RunId: $"job-{suffix}"));
        AgentRunJobDescriptor job = new(
            $"job-{suffix}",
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            agent.AgentId,
            request.SessionId,
            request.ThreadId!,
            time.GetUtcNow());
        AgentRunJobPayload payload = new(job.JobId, job.Kind, agent, RunRequest: request);
        Assert.True(await store.Inner.CreateAsync(job, payload));
        return (job, payload);
    }

    private static async Task<AgentRunJobDescriptor> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<AgentRunJobDescriptor> completion = NewCompletion<AgentRunJobDescriptor>();
        using CancellationTokenRegistration registration = cancellationToken.Register(
            () => completion.TrySetCanceled(cancellationToken));
        return await completion.Task;
    }

    private static async Task ObserveCancellationAsync(CancellationToken token)
    {
        TaskCompletionSource observed = NewCompletion();
        using CancellationTokenRegistration registration = token.Register(() => observed.TrySetResult());
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(token.IsCancellationRequested);
    }

    private static async Task YieldForBackgroundCompletionAsync()
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            await Task.Yield();
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration)
        {
            _utcNow = _utcNow.Add(duration);
        }
    }

    private sealed class ControlledDelay
    {
        private readonly ManualTimeProvider _timeProvider;
        private readonly ConcurrentQueue<DelayRequest> _requests = new();
        private readonly SemaphoreSlim _available = new(0);

        public ControlledDelay(ManualTimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public int ActiveCount => _requests.Count(request => !request.Completion.Task.IsCompleted);

        public async Task WaitUntilIdleAsync()
        {
            Task[] outstanding = _requests.Select(request => request.Completion.Task).ToArray();
            try
            {
                await Task.WhenAll(outstanding).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) when (outstanding.Any(task => task.IsCanceled))
            {
                // Cancellation is how the runner retires a scheduled heartbeat.
            }
            Assert.Equal(0, ActiveCount);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            _requests.Enqueue(new DelayRequest(delay, completion));
            _available.Release();
            return completion.Task;
        }

        public async Task<TimeSpan> CompleteNextAsync()
        {
            while (true)
            {
                if (!await _available.WaitAsync(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("No deterministic delay was scheduled.");
                }

                if (!_requests.TryDequeue(out DelayRequest? request) || request.Completion.Task.IsCompleted)
                {
                    continue;
                }

                _timeProvider.Advance(request.Duration);
                request.Completion.SetResult();
                return request.Duration;
            }
        }

        private sealed record DelayRequest(TimeSpan Duration, TaskCompletionSource Completion);
    }

    private sealed class ScriptedJobStore : IAgentRunJobStore
    {
        public delegate Task<AgentRunJobDescriptor> RenewLeaseDelegate(
            AgentRunJobLeaseIdentity lease,
            TimeSpan leaseDuration,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken);

        public Func<AgentRunJobDescriptor, AgentRunJobPayload, CancellationToken, Task<bool>>? OnCreate { get; set; }

        public Func<string, CancellationToken, Task<AgentRunJobPayload?>>? OnGetPayload { get; set; }

        public Func<string, string, TimeSpan, DateTimeOffset, CancellationToken, Task<AgentRunJobDescriptor?>>?
            OnAcquire
        { get; set; }

        private readonly SemaphoreSlim _attempted = new(0);
        private readonly SemaphoreSlim _succeeded = new(0);
        private int _renewalCount;
        private int _successfulRenewalCount;
        private int _finalizeCount;

        public InMemoryAgentRunJobStore Inner { get; } = new();

        public ConcurrentQueue<AgentRunJobLeaseIdentity> RenewedLeases { get; } = new();

        public RenewLeaseDelegate? OnRenew { get; set; }

        public TaskCompletionSource Finalized { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RenewalCount => Volatile.Read(ref _renewalCount);

        public int SuccessfulRenewalCount => Volatile.Read(ref _successfulRenewalCount);

        public int FinalizeCount => Volatile.Read(ref _finalizeCount);

        public Task<bool> CreateAsync(AgentRunJobDescriptor job, AgentRunJobPayload payload, CancellationToken cancellationToken = default) =>
            OnCreate is null
                ? Inner.CreateAsync(job, payload, cancellationToken)
                : OnCreate(job, payload, cancellationToken);

        public Task<AgentRunJobDescriptor?> GetAsync(string jobId, CancellationToken cancellationToken = default) =>
            Inner.GetAsync(jobId, cancellationToken);

        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(AgentRunJobQuery query, CancellationToken cancellationToken = default) =>
            Inner.QueryAsync(query, cancellationToken);

        public Task<AgentRunJobPayload?> GetPayloadAsync(string jobId, CancellationToken cancellationToken = default) =>
            OnGetPayload is null
                ? Inner.GetPayloadAsync(jobId, cancellationToken)
                : OnGetPayload(jobId, cancellationToken);

        public Task<AgentRunJobDescriptor?> TryAcquireAsync(string jobId, string ownerId, TimeSpan leaseDuration, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) =>
            OnAcquire is null
                ? Inner.TryAcquireAsync(jobId, ownerId, leaseDuration, nowUtc, cancellationToken)
                : OnAcquire(jobId, ownerId, leaseDuration, nowUtc, cancellationToken);

        public async Task<AgentRunJobDescriptor> RenewLeaseAsync(AgentRunJobLeaseIdentity lease, TimeSpan leaseDuration, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _renewalCount);
            RenewedLeases.Enqueue(lease);
            _attempted.Release();
            AgentRunJobDescriptor renewed = await (OnRenew is null
                ? Inner.RenewLeaseAsync(lease, leaseDuration, nowUtc, cancellationToken)
                : OnRenew(lease, leaseDuration, nowUtc, cancellationToken));
            Interlocked.Increment(ref _successfulRenewalCount);
            _succeeded.Release();
            return renewed;
        }

        public async Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor finalJob, AgentRunResult? result, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _finalizeCount);
            AgentRunJobDescriptor? finalized = await Inner.TryFinalizeAttemptAsync(
                lease, finalJob, result, nowUtc, cancellationToken);
            Finalized.TrySetResult();
            return finalized;
        }

        public Task<AgentRunJobDescriptor?> TryRecoverAsync(AgentRunJobDescriptor observedExpiredJob, AgentRunJobDescriptor recoveredJob, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) =>
            Inner.TryRecoverAsync(observedExpiredJob, recoveredJob, nowUtc, cancellationToken);

        public Task<AgentRunJobDescriptor?> TryRequestControlAsync(AgentRunJobDescriptor observedJob, AgentRunJobDescriptor requestedJob, CancellationToken cancellationToken = default) =>
            Inner.TryRequestControlAsync(observedJob, requestedJob, cancellationToken);

        public Task<AgentRunResult?> GetResultAsync(string jobId, CancellationToken cancellationToken = default) =>
            Inner.GetResultAsync(jobId, cancellationToken);

        public Task WaitForRenewalCountAsync(int count) =>
            WaitForCountAsync(_attempted, () => RenewalCount, count);

        public Task WaitForSuccessfulRenewalCountAsync(int count) =>
            WaitForCountAsync(_succeeded, () => SuccessfulRenewalCount, count);

        private static async Task WaitForCountAsync(SemaphoreSlim signal, Func<int> read, int expected)
        {
            // Use the same real-time deadlock guard as ControlledDelay. Advancing the
            // manual clock is still entirely controlled by the test.
            using CancellationTokenSource guard = new(TimeSpan.FromSeconds(5));
            try
            {
                while (read() < expected) await signal.WaitAsync(guard.Token);
            }
            catch (OperationCanceledException) when (guard.IsCancellationRequested)
            {
                throw new TimeoutException($"Renewals observed: {read()}; expected at least {expected}.");
            }
        }
    }

    private sealed class RecordingEventRecorder : IOrchestrationEventRecorder
    {
        public ConcurrentQueue<OrchestrationEvent> Events { get; } = new();

        public Task RecordAsync(
            OrchestrationEvent @event,
            CancellationToken cancellationToken = default)
        {
            Events.Enqueue(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class DispatchBarrierEventRecorder : IOrchestrationEventRecorder
    {
        private readonly bool _blockDispatch;
        private readonly bool _throwOnDispatch;

        public DispatchBarrierEventRecorder(
            bool blockDispatch = false,
            bool throwOnDispatch = false)
        {
            _blockDispatch = blockDispatch;
            _throwOnDispatch = throwOnDispatch;
        }

        public ConcurrentQueue<OrchestrationEvent> Events { get; } = new();

        public TaskCompletionSource DispatchEntered { get; } = NewCompletion();

        public TaskCompletionSource ReleaseDispatch { get; } = NewCompletion();

        public async Task RecordAsync(
            OrchestrationEvent @event,
            CancellationToken cancellationToken = default)
        {
            if (@event.EventType == OrchestrationEventType.JobDispatched)
            {
                DispatchEntered.TrySetResult();
                if (_blockDispatch)
                {
                    await ReleaseDispatch.Task;
                }

                if (_throwOnDispatch)
                {
                    throw new IOException("dispatch observation unavailable");
                }
            }

            Events.Enqueue(@event);
        }
    }

    private sealed class ControlledOrchestrator : IAgentOrchestrator
    {
        private readonly TaskCompletionSource<AgentRunResult> _completion = NewCompletion<AgentRunResult>();
        private AgentProfile? _agent;
        private AgentRunRequest? _request;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ExecutionToken { get; private set; }

        public async Task<AgentRunResult> RunAsync(AgentProfile agent, AgentRunRequest request, IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default)
        {
            _agent = agent;
            _request = request;
            ExecutionToken = cancellationToken;
            Started.TrySetResult();
            return await _completion.Task.WaitAsync(cancellationToken);
        }

        public Task<AgentRunResult> ResumeApprovalAsync(AgentProfile agent, ApprovalResumeRequest request, IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Complete(string text)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            _completion.TrySetResult(new AgentRunResult(
                new SessionDescriptor(_request!.SessionId, _agent!.AgentId, now),
                new ConversationThread(
                    _request.ThreadId!,
                    _request.SessionId,
                    _agent.AgentId,
                    ConversationThreadStatus.Completed,
                    now,
                    now),
                MultimodalMessageFactory.Text(MessageRole.Assistant, text),
                Array.Empty<ToolResult>(),
                null,
                null,
                true));
        }

        public void Fail(Exception exception)
        {
            _completion.TrySetException(exception);
        }
    }

    private sealed class BlockingModelClient : IModelClient
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ExecutionToken { get; private set; }

        public async Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            ExecutionToken = cancellationToken;
            Started.TrySetResult();
            TaskCompletionSource<ModelCompletionResponse> completion =
                NewCompletion<ModelCompletionResponse>();
            return await completion.Task.WaitAsync(cancellationToken);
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
}
