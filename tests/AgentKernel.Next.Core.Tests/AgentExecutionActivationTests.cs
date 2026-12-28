using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionActivationTests
{
    private static readonly AgentExecutionScope Scope =
        new("activation-session", "activation-agent");

    [Fact]
    public async Task Reserved_Ready_Activated_PersistsReceiptAndRetriesIdempotently()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync();
        await fixture.SealAndReserveAsync();

        ExecutionAdmissionTransitionResult ready = await fixture.MarkReadyAsync();
        ExecutionAdmissionActivationRequest activation = await fixture.CreateActivationRequestAsync();
        ExecutionAdmissionTransitionResult activated =
            await fixture.Coordinator.TryActivateAsync(activation);
        ExecutionAdmissionTransitionResult retry =
            await fixture.Coordinator.TryActivateAsync(activation);
        ExecutionAdmissionTransitionResult mismatched =
            await fixture.Coordinator.TryActivateAsync(activation with
            {
                ActivationId = "other-activation",
                PayloadIdentity = "sha256:OTHER"
            });
        ExecutionAdmissionTransitionResult wrongRetryVersion =
            await fixture.Coordinator.TryActivateAsync(activation with
            {
                ExpectedExecutionVersion = activation.ExpectedExecutionVersion + 10
            });

        Assert.Equal(ExecutionAdmissionDisposition.Ready, ready.Disposition);
        Assert.Equal(ExecutionAdmissionPhase.Ready, ready.Claim?.Phase);
        Assert.NotNull(ready.Claim?.ReadyReceipt);
        Assert.Equal(ExecutionAdmissionDisposition.Activated, activated.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.Activated, retry.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.Conflict, mismatched.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.Conflict, wrongRetryVersion.Disposition);
        Assert.Equal(ExecutionAdmissionPhase.Activated, activated.Claim?.Phase);
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        Assert.Equal(fixture.RunId, receipt.RunId);
        Assert.Equal(fixture.Generation, receipt.AdmissionGeneration);
        Assert.Equal("sha256:PAYLOAD", receipt.PayloadIdentity);
        Assert.Equal(5, receipt.ExecutionVersion);
        Assert.Equal(receipt, retry.Claim?.ActivationReceipt);
    }

    [Fact]
    public async Task ConcurrentActivationContenders_HaveExactlyOneWinner()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync();
        await fixture.SealAndReserveAsync();
        await fixture.MarkReadyAsync();
        ExecutionAdmissionActivationRequest first = await fixture.CreateActivationRequestAsync();
        ExecutionAdmissionActivationRequest second = first with
        {
            ActivationId = "activation-b",
            PayloadIdentity = "sha256:PAYLOAD-B"
        };

        ExecutionAdmissionTransitionResult[] results = await Task.WhenAll(
            fixture.Coordinator.TryActivateAsync(first),
            fixture.Coordinator.TryActivateAsync(second));

        Assert.Single(results, result =>
            result.Disposition == ExecutionAdmissionDisposition.Activated);
        Assert.Single(results, result =>
            result.Disposition == ExecutionAdmissionDisposition.Conflict);
        AgentExecutionSnapshot current = await fixture.GetExecutionAsync();
        Assert.Equal(ExecutionAdmissionPhase.Activated, current.Admission?.Phase);
        Assert.Contains(current.Admission?.ActivationReceipt?.ActivationId,
            new[] { first.ActivationId, second.ActivationId });
    }

    [Fact]
    public async Task ActivatedEntry_IsOneTimeAndGenericPhaseCannotBypassBoundary()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync(suffix: "entry-cas");
        await fixture.SealAndReserveAsync();
        await fixture.MarkReadyAsync();
        ExecutionAdmissionTransitionResult activated =
            await fixture.Coordinator.TryActivateAsync(
                await fixture.CreateActivationRequestAsync());
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);

        ExecutionAdmissionWriteResult entered =
            await fixture.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                receipt.ExecutionVersion,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                receipt.ActivationId,
                receipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Direct,
                "direct-entry"));
        ExecutionAdmissionWriteResult replay =
            await fixture.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                receipt.ExecutionVersion,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                receipt.ActivationId,
                receipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Direct,
                "direct-entry"));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Executions.UpdateAdmissionPhaseAsync(new(
                Scope,
                fixture.ExecutionId,
                Assert.IsType<long>(entered.Snapshot?.Record.Version),
                fixture.AdmissionId,
                ExecutionAdmissionPhase.Activated,
                ExecutionAdmissionPhase.NeedsReconciliation)));

        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, entered.Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Idempotent, replay.Outcome);
        AgentExecutionSnapshot unchanged = await fixture.GetExecutionAsync();
        Assert.Equal(ExecutionAdmissionPhase.Activated, unchanged.Admission?.Phase);
        Assert.Equal(fixture.Generation, unchanged.Admission?.ExecutionVersion);
    }

    [Fact]
    public async Task Activation_RejectsStaleVersionGenerationAndMismatchedRun()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync();
        await fixture.SealAndReserveAsync();
        await fixture.MarkReadyAsync();
        ExecutionAdmissionActivationRequest request = await fixture.CreateActivationRequestAsync();

        ExecutionAdmissionTransitionResult staleVersion =
            await fixture.Coordinator.TryActivateAsync(request with
            {
                ExpectedExecutionVersion = request.ExpectedExecutionVersion - 1
            });
        ExecutionAdmissionTransitionResult staleGeneration =
            await fixture.Coordinator.TryActivateAsync(request with
            {
                AdmissionGeneration = request.AdmissionGeneration - 1
            });
        ExecutionAdmissionTransitionResult wrongRun =
            await fixture.Coordinator.TryActivateAsync(request with { RunId = "other-run" });

        Assert.Equal(ExecutionAdmissionDisposition.Conflict, staleVersion.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.Conflict, staleGeneration.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.Conflict, wrongRun.Disposition);
        Assert.Equal(ExecutionAdmissionPhase.Ready,
            (await fixture.GetExecutionAsync()).Admission?.Phase);
    }

    [Fact]
    public async Task UnknownToolEffect_BlocksReadyAndActivation()
    {
        ActivationFixture beforeReady = await ActivationFixture.CreateAsync();
        string linkedTool = await beforeReady.AddUnknownToolAsync("tool-before-ready");
        await beforeReady.SealAndReserveAsync(toolIds: [linkedTool]);

        ExecutionAdmissionTransitionResult ready =
            await beforeReady.MarkReadyAsync();

        ActivationFixture beforeActivation = await ActivationFixture.CreateAsync(
            suffix: "activation-block");
        await beforeActivation.SealAndReserveAsync();
        await beforeActivation.MarkReadyAsync();
        await beforeActivation.AddUnknownToolAsync("tool-before-activation");
        ExecutionAdmissionTransitionResult activated =
            await beforeActivation.Coordinator.TryActivateAsync(
                await beforeActivation.CreateActivationRequestAsync());

        Assert.Equal(ExecutionAdmissionDisposition.NeedReconciliation, ready.Disposition);
        Assert.Equal(ExecutionAdmissionDisposition.NeedReconciliation, activated.Disposition);
        Assert.Equal(ExecutionAdmissionPhase.Reserved,
            (await beforeReady.GetExecutionAsync()).Admission?.Phase);
        Assert.Equal(ExecutionAdmissionPhase.Ready,
            (await beforeActivation.GetExecutionAsync()).Admission?.Phase);
    }

    [Fact]
    public async Task PendingApprovalAndActiveJob_BlockOrdinaryActivation()
    {
        ActivationFixture approvalFixture = await ActivationFixture.CreateAsync(
            suffix: "pending-approval");
        await approvalFixture.SealAndReserveAsync();
        await approvalFixture.MarkReadyAsync();
        await approvalFixture.AddPendingApprovalAsync("approval-pending");

        ExecutionAdmissionTransitionResult approvalBlocked =
            await approvalFixture.Coordinator.TryActivateAsync(
                await approvalFixture.CreateActivationRequestAsync());

        ActivationFixture jobFixture = await ActivationFixture.CreateAsync(
            suffix: "active-job");
        await jobFixture.SealAndReserveAsync();
        await jobFixture.MarkReadyAsync();
        await jobFixture.AddActiveJobAsync("conflicting-job");
        ExecutionAdmissionTransitionResult jobBlocked =
            await jobFixture.Coordinator.TryActivateAsync(
                await jobFixture.CreateActivationRequestAsync());

        Assert.NotEqual(ExecutionAdmissionDisposition.Activated,
            approvalBlocked.Disposition);
        Assert.Contains(approvalBlocked.Issues,
            issue => issue.Code == "approval.pending");
        Assert.Equal(ExecutionAdmissionDisposition.Conflict, jobBlocked.Disposition);
        Assert.Contains(jobBlocked.Issues,
            issue => issue.Code == "job.active_delivery");
    }

    [Fact]
    public async Task RecoveryClassification_DistinguishesSafeRetryAndUnknownEffect()
    {
        ActivationFixture reserved = await ActivationFixture.CreateAsync(suffix: "recovery-a");
        await reserved.SealAndReserveAsync();
        Assert.Equal(ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            (await reserved.ClassifyRecoveryAsync()).Disposition);

        ActivationFixture ready = await ActivationFixture.CreateAsync(suffix: "recovery-b");
        await ready.SealAndReserveAsync();
        await ready.MarkReadyAsync();
        Assert.Equal(ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            (await ready.ClassifyRecoveryAsync()).Disposition);

        ActivationFixture activated = await ActivationFixture.CreateAsync(suffix: "recovery-c");
        await activated.SealAndReserveAsync();
        await activated.MarkReadyAsync();
        ExecutionAdmissionTransitionResult activation =
            await activated.Coordinator.TryActivateAsync(
                await activated.CreateActivationRequestAsync());
        ExecutionActivationReceipt activationReceipt =
            Assert.IsType<ExecutionActivationReceipt>(
                activation.Claim?.ActivationReceipt);
        ExecutionAdmissionTransitionResult beforeJob =
            await activated.ClassifyRecoveryAsync("sha256:PAYLOAD");
        Assert.True(
            beforeJob.Disposition == ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            string.Join(",", beforeJob.Issues.Select(issue => issue.Code)));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await activated.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                activated.ExecutionId,
                activationReceipt.ExecutionVersion,
                activated.AdmissionId,
                activated.Generation,
                activated.RunId,
                activationReceipt.ActivationId,
                activationReceipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Job,
                activated.RunId))).Outcome);
        Assert.Equal(ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            (await activated.ClassifyRecoveryAsync("sha256:PAYLOAD")).Disposition);
        await activated.AddQueuedJobAsync(activated.RunId);
        Assert.Equal(ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            (await activated.ClassifyRecoveryAsync("sha256:PAYLOAD")).Disposition);
        await activated.AddUnknownToolAsync("unknown-after-activation");
        Assert.Equal(ExecutionAdmissionDisposition.NeedReconciliation,
            (await activated.ClassifyRecoveryAsync("sha256:PAYLOAD")).Disposition);
    }

    [Fact]
    public async Task RecoveryClassification_AllowsDistinctQueuedJobDelivery()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync(
            suffix: "recovery-distinct-delivery");
        await fixture.SealAndReserveAsync();
        await fixture.MarkReadyAsync();
        ExecutionAdmissionTransitionResult activated =
            await fixture.Coordinator.TryActivateAsync(
                await fixture.CreateActivationRequestAsync());
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        const string deliveryJobId = "approval-continuation-delivery-job";
        Assert.NotEqual(deliveryJobId, fixture.RunId);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await fixture.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                receipt.ExecutionVersion,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                receipt.ActivationId,
                receipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Job,
                deliveryJobId))).Outcome);
        await fixture.AddQueuedJobAsync(deliveryJobId);

        ExecutionAdmissionTransitionResult recovery =
            await fixture.ClassifyRecoveryAsync(receipt.PayloadIdentity);

        Assert.Equal(
            ExecutionAdmissionDisposition.ResumeSameAdmissionPossible,
            recovery.Disposition);
    }

    [Fact]
    public async Task RecoveryClassification_FailsClosedWhenReferencedOriginalJobIsMissing()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync(
            suffix: "recovery-missing-original");
        await fixture.SealAndReserveAsync(jobIds: [fixture.RunId]);
        ExecutionAdmissionWriteResult ready =
            await fixture.Executions.TryMarkAdmissionReadyAsync(new(
                Scope,
                fixture.ExecutionId,
                3,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                fixture.ThreadId));
        ExecutionAdmissionWriteResult activated =
            await fixture.Executions.TryActivateAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                4,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                ExecutionAdmissionPhase.Ready,
                "missing-original-activation",
                "sha256:MISSING-ORIGINAL",
                fixture.ThreadId));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        const string deliveryJobId = "distinct-live-delivery";
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await fixture.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                receipt.ExecutionVersion,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                receipt.ActivationId,
                receipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Job,
                deliveryJobId))).Outcome);
        await fixture.AddQueuedJobAsync(deliveryJobId);

        ExecutionAdmissionTransitionResult recovery =
            await fixture.ClassifyRecoveryAsync(receipt.PayloadIdentity);

        Assert.Equal(ExecutionAdmissionDisposition.Unknown, recovery.Disposition);
        Assert.Contains(recovery.Issues,
            issue => issue.Code == "job.referenced_state_missing");
    }

    [Fact]
    public async Task RecoveryClassification_FailsClosedForUnreferencedOriginalJob()
    {
        ActivationFixture fixture = await ActivationFixture.CreateAsync(
            suffix: "recovery-unreferenced-original");
        await fixture.SealAndReserveAsync();
        await fixture.MarkReadyAsync();
        ExecutionAdmissionTransitionResult activated =
            await fixture.Coordinator.TryActivateAsync(
                await fixture.CreateActivationRequestAsync());
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        const string deliveryJobId = "distinct-associated-delivery";
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated,
            (await fixture.Executions.TryEnterActivatedAdmissionAsync(new(
                Scope,
                fixture.ExecutionId,
                receipt.ExecutionVersion,
                fixture.AdmissionId,
                fixture.Generation,
                fixture.RunId,
                receipt.ActivationId,
                receipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Job,
                deliveryJobId))).Outcome);
        await fixture.AddQueuedJobAsync(fixture.RunId);
        await fixture.AddQueuedJobAsync(deliveryJobId);

        ExecutionAdmissionTransitionResult recovery =
            await fixture.ClassifyRecoveryAsync(receipt.PayloadIdentity);

        Assert.Equal(ExecutionAdmissionDisposition.Unknown, recovery.Disposition);
        Assert.Contains(recovery.Issues,
            issue => issue.Code == "job.association_missing");
    }

    [Fact]
    public async Task Sqlite_ReopenPreservesReadyAndActivationReceipts()
    {
        string root = CreateTempDirectory();
        try
        {
            string path = Path.Combine(root, "activation.db");
            await AssertReceiptPersistsAcrossReopenAsync(
                new SqliteAgentStore(path), new SqliteAgentStore(path));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task FileSystem_ReopenPreservesReadyAndActivationReceipts()
    {
        string root = CreateTempDirectory();
        try
        {
            await AssertReceiptPersistsAcrossReopenAsync(
                new FileSystemAgentStore(root), new FileSystemAgentStore(root));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task DirectRunGate_AllowsLegacyAndCurrentActivatedFence_ButRejectsBypass()
    {
        InMemoryAgentRuntimeStore store = new();
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        IAgentExecutionAdmissionStore executions = store;
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Activation gate", "Activation gate test agent.");

        AgentRunResult legacy = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "legacy"),
                "legacy-thread"));
        Assert.True(legacy.IsCompleted);
        Assert.Equal(1, model.CallCount);

        const string blockedThread = "blocked-direct-thread";
        const string blockedRun = "blocked-direct-run";
        AgentRunRequest bypass = new(
            Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "must not run"),
            blockedThread,
            Options: new AgentRunOptions(blockedRun)
            {
                ExecutionAdmission = InvalidFence(
                    ExecutionActivationKind.Run, blockedThread, blockedRun)
            });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(agent, bypass));
        Assert.Equal(1, model.CallCount);
        Assert.Null(await store.GetAsync(blockedThread));

        const string executionId = "direct-gate-execution";
        const string threadId = "direct-gate-thread";
        const string runId = "direct-gate-run";
        const string admissionId = "direct-gate-admission";
        SessionDescriptor session = await store.GetOrCreateSessionAsync(
            Scope.SessionId, agent);
        await store.GetOrCreateAsync(session, threadId);
        WorkflowCheckpoint checkpoint = new(
            "direct-gate-checkpoint",
            threadId,
            Scope.SessionId,
            Scope.AgentId,
            1,
            WorkflowCheckpointKind.ToolExecuted,
            DateTimeOffset.UtcNow);
        await store.SaveCheckpointAsync(checkpoint);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await executions.CreateAsync(new(
                Scope, executionId, "direct-gate-goal", threadId))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await executions.UpdateCasAsync(new(
                Scope,
                executionId,
                1,
                AgentExecutionLifecycleState.Active,
                new([runId], checkpoint.CheckpointId, [], [], [], [], true)))).Outcome);
        ExecutionAdmissionWriteResult reserved = await executions.TryReserveAdmissionAsync(new(
            Scope, executionId, 2, admissionId, runId));
        long generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        ExecutionAdmissionTransitionResult ready =
            await kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(
                Scope, executionId, 3, admissionId, generation, runId, threadId));
        Assert.Equal(ExecutionAdmissionDisposition.Ready, ready.Disposition);
        AgentRunRequest admittedRequest = new(
            Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "admitted"),
            threadId,
            Options: new AgentRunOptions(runId));
        string payloadIdentity =
            AgentExecutionActivationPayloadIdentity.ForRun(agent, admittedRequest);
        ExecutionAdmissionTransitionResult activated =
            await kernel.TryActivateAgentExecutionAdmissionAsync(new(
                Scope,
                executionId,
                4,
                admissionId,
                generation,
                runId,
                ExecutionAdmissionPhase.Ready,
                "direct-gate-activation",
                payloadIdentity,
                threadId));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        AgentRunRequest fencedRequest = admittedRequest with
        {
            Options = admittedRequest.Options! with
            {
                ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt)
            }
        };

        AgentProfile mutatedAgent = agent with
        {
            SystemPrompt = "A materially different activation profile."
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(mutatedAgent, fencedRequest));
        Assert.Equal(1, model.CallCount);

        AgentRunResult admitted = await kernel.RunAsync(agent, fencedRequest);

        Assert.True(admitted.IsCompleted);
        Assert.Equal(2, model.CallCount);
        Assert.Equal(0, tools.CallCount);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(agent, fencedRequest));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.SubmitRunAsync(agent, fencedRequest));
        Assert.Equal(2, model.CallCount);

        AgentRunRequest staleFenceRequest = fencedRequest with
        {
            Options = fencedRequest.Options! with
            {
                ExecutionAdmission = fencedRequest.Options.ExecutionAdmission! with
                {
                    ExecutionVersion = receipt.ExecutionVersion - 1
                }
            }
        };
        AgentRunRequest borrowedReceiptRequest = fencedRequest with
        {
            UserMessage = MultimodalMessageFactory.Text(
                MessageRole.User, "different payload")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(agent, staleFenceRequest));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(agent, borrowedReceiptRequest));
        Assert.Equal(2, model.CallCount);
    }

    [Fact]
    public async Task JobAndWorkerGates_RejectMissingCurrentActivationBeforeModelOrTool()
    {
        InMemoryAgentRuntimeStore store = new();
        IAgentRunJobStore jobs = store;
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Job gate", "Job gate test agent.");
        const string threadId = "job-gate-thread";
        const string runId = "job-gate-run";
        AgentRunRequest request = new(
            Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "must not run"),
            threadId,
            Options: new AgentRunOptions(runId)
            {
                ExecutionAdmission = InvalidFence(
                    ExecutionActivationKind.Run, threadId, runId)
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.SubmitRunAsync(agent, request));
        Assert.Empty(await jobs.QueryAsync(new(
            SessionId: Scope.SessionId,
            ThreadId: threadId,
            AgentId: Scope.AgentId)));

        const string workerJobId = "worker-gate-job";
        AgentRunJobDescriptor queued = new(
            workerJobId,
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            Scope.AgentId,
            Scope.SessionId,
            threadId,
            DateTimeOffset.UtcNow);
        Assert.True(await jobs.CreateAsync(
            queued,
            new AgentRunJobPayload(
                workerJobId,
                AgentRunJobKind.Run,
                agent,
                RunRequest: request)));

        IReadOnlyList<AgentRunJobDescriptor> dispatched =
            await kernel.DispatchQueuedJobsAsync(new(
                new AgentRunJobQuery(
                    SessionId: Scope.SessionId,
                    ThreadId: threadId,
                    AgentId: Scope.AgentId)));
        Assert.Single(dispatched);
        AgentRunJobDescriptor failed = await WaitForJobStatusAsync(
            jobs, workerJobId, AgentRunJobStatus.Failed);

        Assert.Equal(1, failed.Attempt);
        Assert.Equal(0, model.CallCount);
        Assert.Equal(0, tools.CallCount);
    }

    [Fact]
    public async Task ConcurrentDirectEntry_AllowsExactlyOneModelInvocation()
    {
        InMemoryAgentRuntimeStore store = new();
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Concurrent entry", "Concurrent entry test agent.");
        AgentRunRequest request = await PrepareActivatedRunAsync(
            store, kernel, agent, "concurrent-direct-entry");

        async Task<bool> TryRunAsync()
        {
            try
            {
                await kernel.RunAsync(agent, request);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        bool[] outcomes = await Task.WhenAll(TryRunAsync(), TryRunAsync());

        Assert.Single(outcomes, outcome => outcome);
        Assert.Single(outcomes, outcome => !outcome);
        Assert.Equal(1, model.CallCount);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(
                Scope, "execution-concurrent-direct-entry"));
        Assert.Equal(ExecutionActivationDeliveryKind.Direct,
            snapshot.Admission?.EntryReceipt?.DeliveryKind);
    }

    [Fact]
    public async Task JobBackedRun_RequiresBothActivatedFenceAndCurrentLease()
    {
        InMemoryAgentRuntimeStore store = new();
        IAgentRunJobStore jobs = store;
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Admitted Job", "Admitted Job test agent.");
        AgentRunRequest request = await PrepareActivatedRunAsync(
            store, kernel, agent, "admitted-job");

        AgentRunJobDescriptor submitted = await kernel.SubmitRunAsync(agent, request);
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobs, submitted.JobId, AgentRunJobStatus.Completed);

        Assert.Equal(request.Options?.RunId, submitted.JobId);
        Assert.Equal(1, completed.Attempt);
        Assert.Equal(1, model.CallCount);
        Assert.Equal(0, tools.CallCount);
        AgentRunJobDescriptor retry = await kernel.SubmitRunAsync(agent, request);
        Assert.Equal(submitted.JobId, retry.JobId);
        Assert.Equal(AgentRunJobStatus.Completed, retry.Status);
        Assert.Equal(1, model.CallCount);
    }

    [Fact]
    public async Task JobBackedApprovalResume_UsesDistinctStableDeliveryJobAndRetriesIdempotently()
    {
        InMemoryAgentRuntimeStore store = new();
        IAgentExecutionAdmissionStore executions = store;
        IAgentRunJobStore jobs = store;
        ToolDefinition tool = new(
            "activation.job.approval",
            "Job approval tool",
            "Requires confirmation.",
            ToolRiskLevel.High,
            RequiresConfirmation: true);
        ToolCall call = new("job-approval-call", tool.ToolId, "{}");
        QueueModelClient model = new(
        [
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant, string.Empty, toolCalls: [call]),
                [call]),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant, "continued after rejection"),
                [])
        ]);
        CountingToolExecutor toolExecutor = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithToolCatalog(new StaticToolCatalog([tool]))
            .WithModelClient(model)
            .WithToolExecutor(toolExecutor)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Job approval", "Job approval admission test agent.");
        const string logicalRunId = "job-approval-logical-run";
        const string threadId = "job-approval-thread";
        AgentRunJobDescriptor original = await kernel.SubmitRunAsync(
            agent,
            new AgentRunRequest(
                Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "request approval"),
                threadId,
                Options: new AgentRunOptions(logicalRunId)));
        AgentRunJobDescriptor waiting = await WaitForJobStatusAsync(
            jobs, original.JobId, AgentRunJobStatus.WaitingForApproval);
        AgentRunResult pending = Assert.IsType<AgentRunResult>(
            await jobs.GetResultAsync(original.JobId));
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(pending.Checkpoint);

        const string executionId = "job-approval-execution";
        const string admissionId = "job-approval-admission";
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await executions.CreateAsync(new(
                Scope, executionId, "job-approval-goal", threadId))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await executions.UpdateCasAsync(new(
                Scope,
                executionId,
                1,
                AgentExecutionLifecycleState.WaitingForApproval,
                new(
                    [logicalRunId],
                    checkpoint.CheckpointId,
                    [original.JobId],
                    [approval.ApprovalId],
                    [],
                    [],
                    true)))).Outcome);
        ExecutionAdmissionWriteResult reserved =
            await executions.TryReserveAdmissionAsync(new(
                Scope, executionId, 2, admissionId, logicalRunId));
        long generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionDisposition.Ready,
            (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(
                Scope,
                executionId,
                3,
                admissionId,
                generation,
                logicalRunId,
                threadId,
                ExecutionActivationKind.ApprovalResume,
                approval.ApprovalId))).Disposition);
        ApprovalResumeRequest resume = new(
            Scope.SessionId,
            threadId,
            approval.ApprovalId,
            ApprovalDecisionKind.Rejected);
        ExecutionAdmissionTransitionResult activated =
            await kernel.TryActivateAgentExecutionAdmissionAsync(new(
                Scope,
                executionId,
                4,
                admissionId,
                generation,
                logicalRunId,
                ExecutionAdmissionPhase.Ready,
                "job-approval-activation",
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, resume),
                threadId,
                ExecutionActivationKind.ApprovalResume,
                approval.ApprovalId));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        resume = resume with
        {
            ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt)
        };

        AgentRunJobDescriptor continuation =
            await kernel.SubmitResumeApprovalAsync(agent, resume);
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobs, continuation.JobId, AgentRunJobStatus.Completed);
        AgentRunJobDescriptor retry =
            await kernel.SubmitResumeApprovalAsync(agent, resume);

        Assert.Equal(logicalRunId, receipt.RunId);
        Assert.NotEqual(logicalRunId, continuation.JobId);
        Assert.Equal(continuation.JobId, retry.JobId);
        Assert.Equal(AgentRunJobStatus.Completed, retry.Status);
        Assert.Equal(AgentRunJobStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(1, completed.Attempt);
        Assert.Equal(2, model.CallCount);
        Assert.Equal(0, toolExecutor.CallCount);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await executions.GetAsync(Scope, executionId));
        Assert.Equal(continuation.JobId,
            snapshot.Admission?.EntryReceipt?.DeliveryId);
        Assert.Equal(ExecutionActivationDeliveryKind.Job,
            snapshot.Admission?.EntryReceipt?.DeliveryKind);
    }

    [Fact]
    public async Task ApprovalResumeGate_RejectsBypassBeforeApprovalOrToolAuthority()
    {
        InMemoryAgentRuntimeStore store = new();
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Approval gate", "Approval gate test agent.");
        const string threadId = "approval-gate-thread";
        const string runId = "approval-gate-run";
        const string approvalId = "approval-gate-id";
        ApprovalResumeRequest request = new(
            Scope.SessionId,
            threadId,
            approvalId,
            ApprovalDecisionKind.Approved)
        {
            ExecutionAdmission = InvalidFence(
                ExecutionActivationKind.ApprovalResume,
                threadId,
                runId,
                approvalId)
        };

        InvalidOperationException exception =
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => kernel.ResumeApprovalAsync(agent, request));

        Assert.Contains("activation fence", exception.Message);
        Assert.Null(await ((IApprovalStore)store).GetAsync(approvalId));
        Assert.Equal(0, model.CallCount);
        Assert.Equal(0, tools.CallCount);
    }

    [Fact]
    public async Task CustomJobRunner_FailsClosedForOptedInExecution()
    {
        InMemoryAgentRuntimeStore store = new();
        RecordingCustomJobRunner customRunner = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(new CountingModelClient())
            .WithToolExecutor(new CountingToolExecutor())
            .WithRunJobRunner(customRunner)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Custom runner", "Custom runner gate test agent.");
        const string threadId = "custom-runner-thread";
        const string runId = "custom-runner-run";
        AgentRunRequest request = new(
            Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "must not submit"),
            threadId,
            Options: new AgentRunOptions(runId)
            {
                ExecutionAdmission = InvalidFence(
                    ExecutionActivationKind.Run, threadId, runId)
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.SubmitRunAsync(agent, request));

        Assert.Equal(0, customRunner.SubmitCount);
    }

    [Fact]
    public async Task RejectedApprovalResume_UsesAdmissionButNeverExecutesOriginalTool()
    {
        InMemoryAgentRuntimeStore store = new();
        CountingModelClient model = new();
        CountingToolExecutor tools = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolExecutor(tools)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            Scope.AgentId, "Rejected continuation", "Rejected continuation test agent.");
        ApprovalResumeRequest request = await PrepareActivatedApprovalResumeAsync(
            store, kernel, agent, "rejected-admission", ApprovalDecisionKind.Rejected);

        AgentRunResult result = await kernel.ResumeApprovalAsync(agent, request);

        Assert.True(result.IsCompleted);
        Assert.Equal(1, model.CallCount);
        Assert.Equal(0, tools.CallCount);
        ApprovalResolution resolution = Assert.IsType<ApprovalResolution>(
            await ((IApprovalStore)store).GetResolutionAsync(request.ApprovalId));
        Assert.Equal(ApprovalDecisionKind.Rejected, resolution.Decision);
        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await ((IAgentExecutionStore)store).GetAsync(
                Scope, "execution-rejected-admission"));
        Assert.Equal(ExecutionActivationDeliveryKind.Direct,
            snapshot.Admission?.EntryReceipt?.DeliveryKind);
    }

    private static async Task AssertReceiptPersistsAcrossReopenAsync(
        IAgentExecutionAdmissionStore first,
        IAgentExecutionAdmissionStore reopened)
    {
        const string executionId = "persisted-activation";
        const string threadId = "persisted-thread";
        const string runId = "persisted-run";
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await first.CreateAsync(new(
                Scope, executionId, "persisted-goal", threadId))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await first.UpdateCasAsync(new(
                Scope, executionId, 1, AgentExecutionLifecycleState.Active,
                new([runId], "persisted-checkpoint", [], [], [], [], true)))).Outcome);
        ExecutionAdmissionWriteResult reserved = await first.TryReserveAdmissionAsync(new(
            Scope, executionId, 2, "persisted-admission", runId));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        long generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        ExecutionAdmissionWriteResult ready = await first.TryMarkAdmissionReadyAsync(new(
            Scope, executionId, 3, "persisted-admission", generation, runId, threadId));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, ready.Outcome);
        ExecutionAdmissionWriteResult activated = await first.TryActivateAdmissionAsync(new(
            Scope, executionId, 4, "persisted-admission", generation, runId,
            ExecutionAdmissionPhase.Ready, "persisted-activation-id",
            "sha256:PERSISTED", threadId));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, activated.Outcome);
        ExecutionActivationReceipt activationReceipt =
            Assert.IsType<ExecutionActivationReceipt>(activated.Claim?.ActivationReceipt);
        ExecutionAdmissionWriteResult entered =
            await first.TryEnterActivatedAdmissionAsync(new(
                Scope,
                executionId,
                activationReceipt.ExecutionVersion,
                "persisted-admission",
                generation,
                runId,
                activationReceipt.ActivationId,
                activationReceipt.PayloadIdentity,
                ExecutionActivationDeliveryKind.Job,
                runId));
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, entered.Outcome);

        AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
            await reopened.GetAsync(Scope, executionId));
        Assert.Equal(6, snapshot.Record.Version);
        Assert.Equal(ExecutionAdmissionPhase.Activated, snapshot.Admission?.Phase);
        Assert.Equal("persisted-activation-id",
            snapshot.Admission?.ActivationReceipt?.ActivationId);
        Assert.Equal("sha256:PERSISTED",
            snapshot.Admission?.ActivationReceipt?.PayloadIdentity);
        Assert.NotNull(snapshot.Admission?.ReadyReceipt);
        Assert.Equal(ExecutionActivationDeliveryKind.Job,
            snapshot.Admission?.EntryReceipt?.DeliveryKind);
        Assert.Equal(runId, snapshot.Admission?.EntryReceipt?.DeliveryId);
    }

    private static AgentExecutionActivationFence InvalidFence(
        ExecutionActivationKind kind,
        string threadId,
        string runId,
        string? approvalId = null) => new(
            "missing-execution",
            "missing-admission",
            1,
            1,
            runId,
            "missing-activation",
            "sha256:MISSING",
            threadId,
            kind,
            approvalId);

    private static async Task<AgentRunRequest> PrepareActivatedRunAsync(
        InMemoryAgentRuntimeStore store,
        AgentKernel kernel,
        AgentProfile agent,
        string suffix)
    {
        IAgentExecutionAdmissionStore executions = store;
        string executionId = $"execution-{suffix}";
        string threadId = $"thread-{suffix}";
        string runId = $"run-{suffix}";
        string admissionId = $"admission-{suffix}";
        SessionDescriptor session = await store.GetOrCreateSessionAsync(
            Scope.SessionId, agent);
        await store.GetOrCreateAsync(session, threadId);
        WorkflowCheckpoint checkpoint = new(
            $"checkpoint-{suffix}",
            threadId,
            Scope.SessionId,
            Scope.AgentId,
            1,
            WorkflowCheckpointKind.ToolExecuted,
            DateTimeOffset.UtcNow);
        await store.SaveCheckpointAsync(checkpoint);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await executions.CreateAsync(new(
                Scope, executionId, $"goal-{suffix}", threadId))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await executions.UpdateCasAsync(new(
                Scope,
                executionId,
                1,
                AgentExecutionLifecycleState.Active,
                new([runId], checkpoint.CheckpointId, [], [], [], [], true)))).Outcome);
        ExecutionAdmissionWriteResult reserved =
            await executions.TryReserveAdmissionAsync(new(
                Scope, executionId, 2, admissionId, runId));
        long generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionDisposition.Ready,
            (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(
                Scope, executionId, 3, admissionId, generation, runId, threadId))).Disposition);
        AgentRunRequest request = new(
            Scope.SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, $"payload-{suffix}"),
            threadId,
            Options: new AgentRunOptions(runId));
        ExecutionAdmissionTransitionResult activated =
            await kernel.TryActivateAgentExecutionAdmissionAsync(new(
                Scope,
                executionId,
                4,
                admissionId,
                generation,
                runId,
                ExecutionAdmissionPhase.Ready,
                $"activation-{suffix}",
                AgentExecutionActivationPayloadIdentity.ForRun(agent, request),
                threadId));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        return request with
        {
            Options = request.Options! with
            {
                ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt)
            }
        };
    }

    private static async Task<ApprovalResumeRequest> PrepareActivatedApprovalResumeAsync(
        InMemoryAgentRuntimeStore store,
        AgentKernel kernel,
        AgentProfile agent,
        string suffix,
        ApprovalDecisionKind decision)
    {
        IAgentExecutionAdmissionStore executions = store;
        IApprovalStore approvals = store;
        string executionId = $"execution-{suffix}";
        string threadId = $"thread-{suffix}";
        string runId = $"run-{suffix}";
        string admissionId = $"admission-{suffix}";
        string approvalId = $"approval-{suffix}";
        SessionDescriptor session = await store.GetOrCreateSessionAsync(
            Scope.SessionId, agent);
        ConversationThread thread = await store.GetOrCreateAsync(session, threadId);
        ToolDefinition tool = new(
            "activation.approval.tool",
            "Activation approval tool",
            "Tool used to prove a rejected continuation never executes.",
            ToolRiskLevel.High);
        ToolCall toolCall = new(
            $"call-{suffix}",
            tool.ToolId,
            "{}");
        MultimodalMessage assistant = MultimodalMessageFactory.Text(
            MessageRole.Assistant,
            string.Empty,
            toolCalls: [toolCall]);
        await store.AppendMessageAsync(
            threadId,
            MultimodalMessageFactory.Text(MessageRole.User, "Use the approval test tool."));
        await store.AppendMessageAsync(threadId, assistant);
        Dictionary<string, string> batchMetadata = new(StringComparer.Ordinal)
        {
            [OrchestrationEventMetadataKeys.RunId] = runId,
            [OrchestrationEventMetadataKeys.SessionId] = Scope.SessionId,
            [OrchestrationEventMetadataKeys.ThreadId] = threadId,
            [OrchestrationEventMetadataKeys.AgentId] = Scope.AgentId,
            [OrchestrationEventMetadataKeys.ToolId] = tool.ToolId,
            [OrchestrationEventMetadataKeys.CallId] = toolCall.CallId,
            [OrchestrationEventMetadataKeys.ApprovalId] = approvalId,
            [OrchestrationEventMetadataKeys.CheckpointId] = $"checkpoint-{suffix}"
        };
        WorkflowCheckpoint checkpoint = new(
            $"checkpoint-{suffix}",
            threadId,
            Scope.SessionId,
            Scope.AgentId,
            1,
            WorkflowCheckpointKind.AwaitingApproval,
            DateTimeOffset.UtcNow,
            LastAssistantMessageId: assistant.MessageId,
            ApprovalId: approvalId,
            Metadata: batchMetadata);
        await store.SaveCheckpointAsync(checkpoint);
        await approvals.SaveAsync(new(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Approve test tool",
            "Admission and Approval authority remain independent.",
            DateTimeOffset.UtcNow,
            checkpoint,
            tool,
            toolCall,
            batchMetadata));
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await executions.CreateAsync(new(
                Scope, executionId, $"goal-{suffix}", threadId))).Outcome);
        Assert.Equal(AgentExecutionWriteOutcome.Updated,
            (await executions.UpdateCasAsync(new(
                Scope,
                executionId,
                1,
                AgentExecutionLifecycleState.WaitingForApproval,
                new([runId], checkpoint.CheckpointId, [], [approvalId], [], [], true)))).Outcome);
        ExecutionAdmissionWriteResult reserved =
            await executions.TryReserveAdmissionAsync(new(
                Scope, executionId, 2, admissionId, runId));
        long generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        Assert.Equal(ExecutionAdmissionDisposition.Ready,
            (await kernel.TryMarkAgentExecutionAdmissionReadyAsync(new(
                Scope,
                executionId,
                3,
                admissionId,
                generation,
                runId,
                threadId,
                ExecutionActivationKind.ApprovalResume,
                approvalId))).Disposition);
        ApprovalResumeRequest request = new(
            Scope.SessionId,
            threadId,
            approvalId,
            decision);
        ExecutionAdmissionTransitionResult activated =
            await kernel.TryActivateAgentExecutionAdmissionAsync(new(
                Scope,
                executionId,
                4,
                admissionId,
                generation,
                runId,
                ExecutionAdmissionPhase.Ready,
                $"activation-{suffix}",
                AgentExecutionActivationPayloadIdentity.ForApprovalResume(agent, request),
                threadId,
                ExecutionActivationKind.ApprovalResume,
                approvalId));
        ExecutionActivationReceipt receipt = Assert.IsType<ExecutionActivationReceipt>(
            activated.Claim?.ActivationReceipt);
        return request with
        {
            ExecutionAdmission = AgentExecutionActivationFence.FromReceipt(receipt)
        };
    }

    private static async Task<AgentRunJobDescriptor> WaitForJobStatusAsync(
        IAgentRunJobStore jobs,
        string jobId,
        AgentRunJobStatus status)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            AgentRunJobDescriptor? current = await jobs.GetAsync(jobId);
            if (current?.Status == status) return current;
            await Task.Delay(20, timeout.Token);
        }

        throw new TimeoutException(
            $"Job '{jobId}' did not reach status '{status}'.");
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agent-execution-activation-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class ActivationFixture
    {
        private readonly string _suffix;

        private ActivationFixture(string suffix)
        {
            _suffix = suffix;
            ExecutionId = $"execution-{suffix}";
            ThreadId = $"thread-{suffix}";
            RunId = $"run-{suffix}";
            AdmissionId = $"admission-{suffix}";
        }

        public string ExecutionId { get; }
        public string ThreadId { get; }
        public string RunId { get; }
        public string AdmissionId { get; }
        public long Generation { get; private set; }
        public InMemoryAgentExecutionStore Executions { get; } = new();
        public InMemoryThreadStateStore Threads { get; } = new();
        public InMemoryAgentRunJobStore Jobs { get; } = new();
        public InMemoryApprovalStore Approvals { get; } = new();
        public InMemoryToolExecutionStateStore Tools { get; } = new();
        public AgentExecutionAdmissionCoordinator Coordinator { get; private set; } = null!;
        public SessionDescriptor Session { get; private set; } = null!;
        public ConversationThread Thread { get; private set; } = null!;
        public WorkflowCheckpoint Checkpoint { get; private set; } = null!;

        public static async Task<ActivationFixture> CreateAsync(string suffix = "happy")
        {
            ActivationFixture fixture = new(suffix);
            AgentProfile agent = AgentProfile.CreateBasic(
                Scope.AgentId, "Activation", "Activation test agent.");
            fixture.Session = new(
                Scope.SessionId, Scope.AgentId, DateTimeOffset.UtcNow);
            fixture.Thread = await fixture.Threads.GetOrCreateAsync(
                fixture.Session, fixture.ThreadId);
            fixture.Checkpoint = new(
                $"checkpoint-{suffix}",
                fixture.ThreadId,
                Scope.SessionId,
                Scope.AgentId,
                1,
                WorkflowCheckpointKind.ToolExecuted,
                DateTimeOffset.UtcNow);
            await fixture.Threads.SaveCheckpointAsync(fixture.Checkpoint);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await fixture.Executions.CreateAsync(new(
                    Scope,
                    fixture.ExecutionId,
                    $"goal-{suffix}",
                    fixture.ThreadId))).Outcome);
            fixture.Coordinator = new(
                fixture.Executions,
                fixture.Threads,
                fixture.Jobs,
                fixture.Approvals,
                fixture.Tools);
            return fixture;
        }

        public async Task SealAndReserveAsync(
            IReadOnlyList<string>? jobIds = null,
            IReadOnlyList<string>? approvalIds = null,
            IReadOnlyList<string>? toolIds = null)
        {
            AgentExecutionReferences references = new(
                [RunId],
                Checkpoint.CheckpointId,
                jobIds ?? [],
                approvalIds ?? [],
                toolIds ?? [],
                [],
                true);
            AgentExecutionWriteResult sealedExecution = await Executions.UpdateCasAsync(new(
                Scope,
                ExecutionId,
                1,
                AgentExecutionLifecycleState.Active,
                references));
            Assert.Equal(AgentExecutionWriteOutcome.Updated, sealedExecution.Outcome);
            ExecutionAdmissionWriteResult reserved = await Executions.TryReserveAdmissionAsync(new(
                Scope,
                ExecutionId,
                2,
                AdmissionId,
                RunId));
            Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
            Generation = Assert.IsType<long>(reserved.Claim?.ExecutionVersion);
        }

        public async Task<ExecutionAdmissionTransitionResult> MarkReadyAsync(
            ExecutionActivationKind kind = ExecutionActivationKind.Run,
            string? approvalId = null)
        {
            AgentExecutionSnapshot current = await GetExecutionAsync();
            return await Coordinator.TryMarkReadyAsync(new(
                Scope,
                ExecutionId,
                current.Record.Version,
                AdmissionId,
                Generation,
                RunId,
                ThreadId,
                kind,
                approvalId));
        }

        public async Task<ExecutionAdmissionActivationRequest> CreateActivationRequestAsync(
            string payloadIdentity = "sha256:PAYLOAD",
            ExecutionActivationKind kind = ExecutionActivationKind.Run,
            string? approvalId = null)
        {
            AgentExecutionSnapshot current = await GetExecutionAsync();
            return new(
                Scope,
                ExecutionId,
                current.Record.Version,
                AdmissionId,
                Generation,
                RunId,
                ExecutionAdmissionPhase.Ready,
                $"activation-{_suffix}",
                payloadIdentity,
                ThreadId,
                kind,
                approvalId);
        }

        public async Task<ExecutionAdmissionTransitionResult> ClassifyRecoveryAsync(
            string? payloadIdentity = null) =>
            await Coordinator.ClassifyRecoveryAsync(new(
                Scope,
                ExecutionId,
                AdmissionId,
                Generation,
                RunId,
                payloadIdentity));

        public async Task<AgentExecutionSnapshot> GetExecutionAsync() =>
            Assert.IsType<AgentExecutionSnapshot>(
                await Executions.GetAsync(Scope, ExecutionId));

        public async Task<string> AddUnknownToolAsync(string executionId)
        {
            ToolExecutionPreparation preparation = new(
                executionId,
                ToolExecutionSourceKind.Direct,
                Scope.SessionId,
                ThreadId,
                Scope.AgentId,
                RunId,
                1,
                0,
                "activation.test.tool",
                $"call-{executionId}",
                "{}",
                DateTimeOffset.UtcNow);
            Assert.Equal(ToolExecutionPrepareOutcome.Created,
                (await Tools.TryPrepareAsync(preparation)).Outcome);
            Assert.Equal(ToolExecutionStartOutcome.Started,
                (await Tools.TryStartAsync(new(
                    executionId,
                    $"claim-{executionId}",
                    DateTimeOffset.UtcNow))).Outcome);
            Assert.Equal(ToolExecutionCompleteOutcome.Completed,
                (await Tools.TryCompleteAsync(new(
                    executionId,
                    $"claim-{executionId}",
                    DateTimeOffset.UtcNow,
                    ToolEffectKnowledge.Unknown,
                    new ToolResult(
                        preparation.CallId,
                        preparation.ToolId,
                        false,
                        string.Empty,
                        "Effect unknown")))).Outcome);
            return executionId;
        }

        public async Task AddPendingApprovalAsync(string approvalId)
        {
            WorkflowCheckpoint approvalCheckpoint = new(
                $"checkpoint-{approvalId}",
                ThreadId,
                Scope.SessionId,
                Scope.AgentId,
                1,
                WorkflowCheckpointKind.AwaitingApproval,
                DateTimeOffset.UtcNow,
                ApprovalId: approvalId);
            await Threads.SaveCheckpointAsync(approvalCheckpoint);
            await Approvals.SaveAsync(new(
                approvalId,
                Session,
                Thread,
                ApprovalSubjectKind.ToolCall,
                "Approve activation test",
                "Approval authority must remain independent.",
                DateTimeOffset.UtcNow,
                approvalCheckpoint,
                new ToolDefinition(
                    "activation.test.tool",
                    "Activation test",
                    "Test action.",
                    ToolRiskLevel.High),
                new ToolCall($"call-{approvalId}", "activation.test.tool", "{}")));
        }

        public async Task AddQueuedJobAsync(string jobId)
        {
            AgentRunJobDescriptor job = new(
                jobId,
                AgentRunJobKind.Run,
                AgentRunJobStatus.Queued,
                Scope.AgentId,
                Scope.SessionId,
                ThreadId,
                DateTimeOffset.UtcNow);
            AgentRunJobPayload payload = new(
                jobId,
                job.Kind,
                AgentProfile.CreateBasic(
                    Scope.AgentId, "Activation", "Activation test agent."),
                RunRequest: new AgentRunRequest(
                    Scope.SessionId,
                    MultimodalMessageFactory.Text(MessageRole.User, "test"),
                    ThreadId,
                    Options: new AgentRunOptions(RunId)));
            Assert.True(await Jobs.CreateAsync(job, payload));
        }

        public async Task AddActiveJobAsync(string jobId)
        {
            await AddQueuedJobAsync(jobId);
            Assert.NotNull(await Jobs.TryAcquireAsync(
                jobId,
                "conflicting-owner",
                TimeSpan.FromMinutes(5),
                DateTimeOffset.UtcNow));
        }
    }

    private sealed class CountingModelClient : IModelClient
    {
        public int CallCount { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "completed"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses) =>
            _responses = new Queue<ModelCompletionResponse>(responses);

        public int CallCount { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        public int CallCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "ok"));
        }
    }

    private sealed class RecordingCustomJobRunner : IAgentRunJobRunner
    {
        public int SubmitCount { get; private set; }

        public Task<AgentRunJobDescriptor> SubmitRunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IAgentStreamSink? streamSink = null,
            CancellationToken cancellationToken = default)
        {
            SubmitCount++;
            throw new InvalidOperationException("Custom runner should not receive opted-in work.");
        }

        public Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IAgentStreamSink? streamSink = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Custom runner should not receive opted-in work.");

        public Task<AgentRunJobDescriptor?> GetJobAsync(
            string jobId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentRunJobDescriptor?>(null);

        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
            AgentRunJobQuery query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>([]);

        public Task<AgentRunResult?> GetResultAsync(
            string jobId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentRunResult?>(null);

        public Task<AgentRunJobDescriptor> RequestCancelAsync(
            string jobId,
            string? reason = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AgentRunJobDescriptor> RequestSuspendAsync(
            string jobId,
            string? reason = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AgentRunJobDescriptor> HeartbeatAsync(
            AgentRunJobLeaseIdentity lease,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverAsync(
            AgentRunJobRecoveryPolicy policy,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>([]);

        public Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedAsync(
            AgentRunJobDispatchRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>([]);
    }
}
