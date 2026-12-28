using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core.Tests;

public sealed class FileSystemAgentStoreTests
{
    [Fact]
    public async Task Store_PersistsMessagesThreadsCheckpointsAndApprovals()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        string root = CreateTempDirectory();
        try
        {
            AgentProfile agent = CreateAgent();
            FileSystemAgentStore firstStore = new(
                root,
                loggerFactory.CreateLogger<FileSystemAgentStore>());

            SessionDescriptor session = await firstStore.GetOrCreateSessionAsync("session-a", agent);
            ConversationThread thread = await firstStore.GetOrCreateAsync(session, "thread-a");
            MultimodalMessage message = MultimodalMessageFactory.Text(MessageRole.User, "hello");
            await firstStore.AppendMessageAsync(thread.ThreadId, message);
            ToolCall plannedToolCall = new("call-a", "filesystem.delete", "{\"path\":\"C:/temp/a.txt\"}");
            MultimodalMessage assistantToolCall = MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                string.Empty,
                toolCalls: new[] { plannedToolCall });
            await firstStore.AppendMessageAsync(thread.ThreadId, assistantToolCall);

            WorkflowCheckpoint checkpoint = new(
                "checkpoint-a",
                thread.ThreadId,
                session.SessionId,
                agent.AgentId,
                0,
                WorkflowCheckpointKind.AwaitingApproval,
                DateTimeOffset.UtcNow,
                message.MessageId,
                "approval-a");

            await firstStore.SaveCheckpointAsync(checkpoint);

            ApprovalRequest approval = new(
                "approval-a",
                session,
                thread,
                ApprovalSubjectKind.ToolCall,
                "Delete File",
                "Confirm delete.",
                DateTimeOffset.UtcNow,
                checkpoint,
                new ToolDefinition("filesystem.delete", "Delete", "Delete path.", ToolRiskLevel.High),
                plannedToolCall);

            await firstStore.SaveAsync(approval);
            ApprovalDecisionCommitResult decision = await firstStore.TryRecordDecisionAsync(approval, new ApprovalResolution(
                "approval-a",
                ApprovalDecisionKind.Approved,
                DateTimeOffset.UtcNow,
                Code: ApprovalResolutionCodes.Approved,
                Metadata: new Dictionary<string, string>
                {
                    [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.Approved
                }));
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, decision.Outcome);
            DateTimeOffset firstAuditStartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2);
            DateTimeOffset secondAuditStartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            await firstStore.RecordAsync(new ToolExecutionRecord(
                "record-a",
                session.SessionId,
                thread.ThreadId,
                agent.AgentId,
                "desktop.filesystem",
                plannedToolCall.ToolId,
                plannedToolCall.CallId,
                plannedToolCall.ArgumentsJson,
                approval.ApprovalId,
                firstAuditStartedAtUtc,
                firstAuditStartedAtUtc.AddSeconds(1),
                true,
                "deleted",
                Code: ToolExecutionResultCodes.Succeeded));
            await firstStore.RecordAsync(new ToolExecutionRecord(
                "record-b",
                session.SessionId,
                thread.ThreadId,
                agent.AgentId,
                "desktop.filesystem",
                "filesystem.read",
                "call-b",
                "{\"path\":\"C:/temp/a.txt\"}",
                null,
                secondAuditStartedAtUtc,
                secondAuditStartedAtUtc.AddSeconds(1),
                false,
                string.Empty,
                "failed",
                FailureKind: ToolExecutionFailureKind.NotFound,
                Code: ToolExecutionResultCodes.NotFound));
            DateTimeOffset modelInvocationStartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-45);
            ModelInputSnapshot inputSnapshot = new(
                "test-provider",
                "test-model",
                "projection-v1",
                "input-revision-a",
                new[]
                {
                    new ModelInputComponentSnapshot(
                        "message:0",
                        ModelInputComponentKind.Message,
                        "fingerprint-a",
                        new ModelInputTokenEstimate(18, "test-estimator")
                        {
                            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
                            Confidence = ModelInputTokenEstimateConfidence.High
                        })
                    {
                        EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
                    }
                },
                new ModelInputTokenEstimate(18, "test-estimator")
                {
                    Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
                    Confidence = ModelInputTokenEstimateConfidence.High
                },
                "message-a")
            {
                ProviderConfigurationFingerprint = "provider-config-a"
            };
            ModelActiveContextSnapshot activeContext = new(
                ModelActiveContextBasis.EstimateOnly,
                inputSnapshot.Revision,
                18,
                100,
                inputSnapshot.FullEstimate);
            await firstStore.RecordAsync(new ModelInvocationRecord(
                "model-record-a",
                session.SessionId,
                thread.ThreadId,
                agent.AgentId,
                "test-provider",
                "test-model",
                ModelInvocationKind.Completion,
                1,
                1,
                modelInvocationStartedAtUtc,
                modelInvocationStartedAtUtc.AddMilliseconds(250),
                true,
                false,
                StopReason: "stop")
            {
                InvocationId = "invocation-a",
                ProviderReportedUsage = new ModelProviderReportedTokenUsage(
                    InputTokens: 21,
                    CachedInputTokens: 8,
                    OutputTokens: 5,
                    ReasoningTokens: 2,
                    TotalTokens: 26),
                InputSnapshot = inputSnapshot,
                ActiveContext = activeContext
            });
            DateTimeOffset firstEventAtUtc = DateTimeOffset.UtcNow.AddSeconds(-20);
            DateTimeOffset secondEventAtUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
            await firstStore.RecordAsync(new OrchestrationEvent(
                OrchestrationEventType.Started,
                session.SessionId,
                "Started.",
                firstEventAtUtc,
                new Dictionary<string, string> { [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId }));
            await firstStore.RecordAsync(new OrchestrationEvent(
                OrchestrationEventType.ToolExecuted,
                session.SessionId,
                "Tool executed.",
                secondEventAtUtc,
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
                    [OrchestrationEventMetadataKeys.ToolId] = plannedToolCall.ToolId
                }));
            AgentArtifact savedArtifact = await firstStore.SaveAsync(
                new AgentArtifactWriteRequest(
                    "log",
                    "build.log",
                    "text/plain",
                    SessionId: session.SessionId,
                    ThreadId: thread.ThreadId,
                    AgentId: agent.AgentId,
                    SourceToolId: "filesystem.delete",
                    SourceCallId: plannedToolCall.CallId),
                new MemoryStream(new byte[] { 1, 2, 3 }));
            MultimodalMessage artifactMessage = MultimodalMessageFactory.Artifact(
                MessageRole.Assistant,
                savedArtifact.ToRef(),
                "tool output");
            await firstStore.AppendMessageAsync(thread.ThreadId, artifactMessage);

            FileSystemAgentStore secondStore = new(
                root,
                loggerFactory.CreateLogger<FileSystemAgentStore>());
            IReadOnlyList<SessionDescriptor> restoredSessions = await secondStore.QuerySessionsAsync(
                new SessionQuery(AgentId: agent.AgentId));
            SessionDescriptor? restoredSessionById = await secondStore.GetSessionAsync(session.SessionId);
            IReadOnlyList<MultimodalMessage> restoredMessages = await secondStore.GetMessagesAsync(thread.ThreadId, 10);
            IReadOnlyList<ConversationThread> restoredThreads = await secondStore.QueryAsync(
                new ConversationThreadQuery(SessionId: session.SessionId, AgentId: agent.AgentId));
            WorkflowCheckpoint? restoredCheckpoint = await secondStore.GetLatestCheckpointAsync(thread.ThreadId);
            ApprovalRequest? restoredApproval = await ((IApprovalStore)secondStore).GetAsync("approval-a");
            ApprovalResolution? restoredResolution = await secondStore.GetResolutionAsync("approval-a");
            IReadOnlyList<ApprovalRequest> approvedApprovals = await secondStore.QueryAsync(
                new ApprovalQuery(ThreadId: thread.ThreadId, State: ApprovalState.Approved));
            IToolExecutionAuditStore auditStore = secondStore;
            ToolExecutionRecord? restoredAudit = await auditStore.GetAsync("record-a");
            IReadOnlyList<ToolExecutionRecord> threadAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(ThreadId: thread.ThreadId, Take: 10));
            IReadOnlyList<ToolExecutionRecord> successfulAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(ThreadId: thread.ThreadId, Success: true));
            IReadOnlyList<ToolExecutionRecord> failedReadAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(ToolId: "filesystem.read", Success: false));
            IReadOnlyList<ToolExecutionRecord> capabilityAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(CapabilityId: "desktop.filesystem", Take: 10));
            IReadOnlyList<ToolExecutionRecord> notFoundAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(FailureKind: ToolExecutionFailureKind.NotFound));
            IReadOnlyList<ToolExecutionRecord> notFoundCodeAudits = await auditStore.QueryAsync(
                new ToolExecutionAuditQuery(Code: ToolExecutionResultCodes.NotFound));
            DateTimeOffset memoryAccessAtUtc = DateTimeOffset.UtcNow.AddSeconds(-5);
            await firstStore.RecordAsync(new MemoryAccessRecord(
                "memory-record-a",
                MemoryAccessKind.Retrieve,
                "support",
                true,
                memoryAccessAtUtc,
                agent.AgentId,
                session.SessionId,
                thread.ThreadId,
                "memory:support",
                CapabilityPermission.Read,
                ResultCount: 2,
                Reason: "allowed"));
            IOrchestrationEventStore eventStore = secondStore;
            IReadOnlyList<OrchestrationEvent> threadEvents = await eventStore.QueryAsync(
                new OrchestrationEventQuery(ThreadId: thread.ThreadId, Take: 10));
            IReadOnlyList<OrchestrationEvent> toolEvents = await eventStore.QueryAsync(
                new OrchestrationEventQuery(ThreadId: thread.ThreadId, EventType: OrchestrationEventType.ToolExecuted));
            OrchestrationEvent? restoredEventById = await eventStore.GetAsync(Assert.Single(toolEvents).EventId);
            IAgentArtifactStore artifactStore = secondStore;
            AgentArtifact? restoredArtifact = await artifactStore.GetAsync(savedArtifact.ArtifactId);
            IReadOnlyList<AgentArtifact> threadArtifacts = await artifactStore.QueryAsync(
                new AgentArtifactQuery(ThreadId: thread.ThreadId, Kind: "log"));
            await using Stream restoredArtifactContent = await artifactStore.OpenReadAsync(savedArtifact.ArtifactId);
            using MemoryStream artifactBuffer = new();
            await restoredArtifactContent.CopyToAsync(artifactBuffer);
            ConversationThread completedThread = thread with
            {
                Status = ConversationThreadStatus.Completed,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            AgentRunJobDescriptor job = new(
                "job-a",
                AgentRunJobKind.Run,
                AgentRunJobStatus.Queued,
                agent.AgentId,
                session.SessionId,
                thread.ThreadId,
                DateTimeOffset.UtcNow.AddSeconds(-5),
                Attempt: 0);
            AgentRunResult runResult = new(
                session,
                completedThread,
                MultimodalMessageFactory.Text(MessageRole.Assistant, "job complete"),
                Array.Empty<ToolResult>(),
                null,
                null,
                true);
            IAgentRunJobStore firstJobStore = firstStore;
            AgentRunJobPayload jobPayload = new(
                job.JobId,
                job.Kind,
                agent,
                RunRequest: new AgentRunRequest(
                    session.SessionId,
                    MultimodalMessageFactory.Text(MessageRole.User, "run persisted job"),
                    thread.ThreadId));
            Assert.True(await firstJobStore.CreateAsync(job, jobPayload));
            DateTimeOffset acquiredAt = DateTimeOffset.UtcNow;
            AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(
                await firstJobStore.TryAcquireAsync(
                    job.JobId,
                    "runner-store",
                    TimeSpan.FromMinutes(5),
                    acquiredAt));
            AgentRunJobDescriptor? published = await firstJobStore.TryFinalizeAttemptAsync(
                AgentRunJobLeaseIdentity.FromDescriptor(acquired),
                acquired with
                {
                    Status = AgentRunJobStatus.Completed,
                    CompletedAtUtc = acquiredAt.AddSeconds(1)
                },
                runResult,
                acquiredAt.AddSeconds(1));
            Assert.NotNull(published);
            IAgentRunJobStore secondJobStore = secondStore;
            AgentRunJobDescriptor? restoredJob = await secondJobStore.GetAsync(job.JobId);
            AgentRunJobPayload? restoredPayload = await secondJobStore.GetPayloadAsync(job.JobId);
            IReadOnlyList<AgentRunJobDescriptor> restoredJobs = await secondJobStore.QueryAsync(
                new AgentRunJobQuery(ThreadId: thread.ThreadId, Status: AgentRunJobStatus.Completed));
            AgentRunResult? restoredRunResult = await secondJobStore.GetResultAsync(job.JobId);
            IMemoryAccessAuditStore memoryAccessAuditStore = secondStore;
            IReadOnlyList<MemoryAccessRecord> restoredMemoryAccessRecords = await memoryAccessAuditStore.QueryAsync(
                new MemoryAccessAuditQuery(Collection: "support", AgentId: agent.AgentId));
            MemoryAccessRecord? restoredMemoryAccessById = await memoryAccessAuditStore.GetAsync("memory-record-a");
            IModelInvocationAuditStore modelInvocationAuditStore = secondStore;
            IReadOnlyList<ModelInvocationRecord> restoredModelInvocations = await modelInvocationAuditStore.QueryAsync(
                new ModelInvocationAuditQuery(ThreadId: thread.ThreadId, ProviderName: "test-provider"));
            ModelInvocationRecord? restoredModelInvocationById = await modelInvocationAuditStore.GetAsync("model-record-a");
            AgentPlan plan = AgentPlan.CreateSingleStep(
                thread.ThreadId,
                agent.AgentId,
                "persist plan",
                metadata: new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.SessionId] = session.SessionId
                });
            await firstStore.SavePlanAsync(plan);
            await firstStore.SavePlanCheckpointAsync(new PlanCheckpoint(
                "plan-checkpoint-a",
                plan.PlanId,
                thread.ThreadId,
                agent.AgentId,
                AgentPlanStatus.Completed,
                DateTimeOffset.UtcNow));
            AgentPlan? restoredPlan = await secondStore.GetPlanAsync(plan.PlanId);
            IReadOnlyList<AgentPlan> restoredPlans = await secondStore.QueryPlansAsync(new AgentPlanQuery(
                SessionId: session.SessionId,
                ThreadId: thread.ThreadId,
                AgentId: agent.AgentId));
            PlanCheckpoint? restoredPlanCheckpoint = await secondStore.GetLatestPlanCheckpointAsync(plan.PlanId);

            Assert.Equal(session.SessionId, Assert.Single(restoredSessions).SessionId);
            Assert.Equal(session.SessionId, restoredSessionById?.SessionId);
            Assert.Equal(3, restoredMessages.Count);
            Assert.Equal(thread.ThreadId, Assert.Single(restoredThreads).ThreadId);
            Assert.Equal("hello", restoredMessages[0].GetPrimaryText());
            ToolCall restoredToolCall = Assert.Single(restoredMessages[1].ToolCalls ?? Array.Empty<ToolCall>());
            Assert.Equal("call-a", restoredToolCall.CallId);
            Assert.Equal("filesystem.delete", restoredToolCall.ToolId);
            ArtifactMessagePart restoredArtifactPart = Assert.IsType<ArtifactMessagePart>(Assert.Single(restoredMessages[2].Parts));
            Assert.Equal(savedArtifact.ArtifactId, restoredArtifactPart.Artifact.ArtifactId);
            Assert.Equal("checkpoint-a", restoredCheckpoint?.CheckpointId);
            Assert.Equal("approval-a", restoredApproval?.ApprovalId);
            Assert.Equal(ApprovalDecisionKind.Approved, restoredResolution?.Decision);
            Assert.Equal(ApprovalResolutionCodes.Approved, restoredResolution?.Code);
            Assert.Equal(ApprovalResolutionCodes.Approved, restoredResolution?.Metadata?[ApprovalMetadataKeys.ApprovalResolutionCode]);
            Assert.Single(approvedApprovals);
            Assert.Equal("approval-a", approvedApprovals[0].ApprovalId);
            Assert.Equal("record-a", restoredAudit?.RecordId);
            Assert.Equal("filesystem.delete", restoredAudit?.ToolId);
            Assert.Collection(
                threadAudits,
                audit => Assert.Equal("record-b", audit.RecordId),
                audit => Assert.Equal("record-a", audit.RecordId));
            Assert.Single(successfulAudits);
            Assert.Equal("record-a", successfulAudits[0].RecordId);
            Assert.Single(failedReadAudits);
            Assert.Equal("record-b", failedReadAudits[0].RecordId);
            Assert.Equal(2, capabilityAudits.Count);
            Assert.Single(notFoundAudits);
            Assert.Equal("record-b", notFoundAudits[0].RecordId);
            Assert.Single(notFoundCodeAudits);
            Assert.Equal("record-b", notFoundCodeAudits[0].RecordId);
            Assert.Collection(
                threadEvents,
                @event => Assert.Equal(OrchestrationEventType.ToolExecuted, @event.EventType),
                @event => Assert.Equal(OrchestrationEventType.Started, @event.EventType));
            OrchestrationEvent toolEvent = Assert.Single(toolEvents);
            Assert.Equal("filesystem.delete", toolEvent.Metadata?[OrchestrationEventMetadataKeys.ToolId]);
            Assert.Equal(toolEvent.EventId, restoredEventById?.EventId);
            Assert.Equal(savedArtifact.ArtifactId, restoredArtifact?.ArtifactId);
            Assert.Single(threadArtifacts);
            Assert.Equal(new byte[] { 1, 2, 3 }, artifactBuffer.ToArray());
            Assert.Equal(job.JobId, restoredJob?.JobId);
            Assert.Equal("runner-store", restoredJob?.OwnerId);
            Assert.Equal(1, restoredJob?.Attempt);
            Assert.Null(restoredJob?.LeaseUntilUtc);
            Assert.NotNull(restoredJob?.HeartbeatAtUtc);
            Assert.Equal(job.JobId, restoredPayload?.JobId);
            Assert.Equal(agent.AgentId, restoredPayload?.Agent.AgentId);
            Assert.Equal("run persisted job", restoredPayload?.RunRequest?.UserMessage.GetPrimaryText());
            Assert.Single(restoredJobs);
            Assert.Equal(job.JobId, restoredJobs[0].JobId);
            Assert.True(restoredRunResult?.IsCompleted);
            Assert.Equal("job complete", restoredRunResult?.AssistantMessage?.GetPrimaryText());
            MemoryAccessRecord restoredMemoryAccess = Assert.Single(restoredMemoryAccessRecords);
            Assert.Equal("memory-record-a", restoredMemoryAccess.RecordId);
            Assert.Equal(MemoryAccessKind.Retrieve, restoredMemoryAccess.AccessKind);
            Assert.Equal(2, restoredMemoryAccess.ResultCount);
            Assert.Equal(restoredMemoryAccess.RecordId, restoredMemoryAccessById?.RecordId);
            ModelInvocationRecord restoredModelInvocation = Assert.Single(restoredModelInvocations);
            Assert.Equal("model-record-a", restoredModelInvocation.RecordId);
            Assert.Equal(ModelInvocationKind.Completion, restoredModelInvocation.Kind);
            Assert.True(restoredModelInvocation.Success);
            Assert.Equal("invocation-a", restoredModelInvocation.InvocationId);
            Assert.Equal(21L, restoredModelInvocation.ProviderReportedUsage?.InputTokens);
            Assert.Equal(8L, restoredModelInvocation.ProviderReportedUsage?.CachedInputTokens);
            Assert.Equal(2L, restoredModelInvocation.ProviderReportedUsage?.ReasoningTokens);
            Assert.Equal(26L, restoredModelInvocation.ProviderReportedUsage?.TotalTokens);
            Assert.Equal("input-revision-a", restoredModelInvocation.InputSnapshot?.Revision);
            Assert.Equal("fingerprint-a", Assert.Single(restoredModelInvocation.InputSnapshot!.Components).Fingerprint);
            Assert.Equal(
                ModelInputComponentEstimateRole.AppendMarginal,
                Assert.Single(restoredModelInvocation.InputSnapshot.Components).EstimateRole);
            Assert.Equal(
                ModelInputTokenEstimateEnforcement.Enforceable,
                Assert.Single(restoredModelInvocation.InputSnapshot.Components).Estimate?.Enforcement);
            Assert.Equal(
                ModelInputTokenEstimateConfidence.High,
                restoredModelInvocation.InputSnapshot.FullEstimate?.Confidence);
            Assert.Equal(
                "provider-config-a",
                restoredModelInvocation.InputSnapshot.ProviderConfigurationFingerprint);
            Assert.Equal(ModelActiveContextBasis.EstimateOnly, restoredModelInvocation.ActiveContext?.Basis);
            Assert.Equal(18L, restoredModelInvocation.ActiveContext?.EffectiveInputTokens);
            Assert.Equal(restoredModelInvocation.RecordId, restoredModelInvocationById?.RecordId);
            Assert.Equal(plan.PlanId, restoredPlan?.PlanId);
            Assert.Equal(plan.PlanId, Assert.Single(restoredPlans).PlanId);
            Assert.Equal(AgentPlanStatus.Completed, restoredPlanCheckpoint?.Status);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task ModelInvocationRecordAsync_PreCancelledTokenDoesNotLeakGate()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore store = new(root);
            using CancellationTokenSource cancelled = new();
            cancelled.Cancel();
            ModelInvocationRecord cancelledRecord = CreateModelInvocationRecord("cancelled-record");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.RecordAsync(cancelledRecord, cancelled.Token));

            ModelInvocationRecord laterRecord = CreateModelInvocationRecord("later-record");
            await store.RecordAsync(laterRecord);
            IModelInvocationAuditStore auditStore = store;
            ModelInvocationRecord? restored = await auditStore.GetAsync(laterRecord.RecordId);

            Assert.NotNull(restored);
            Assert.Equal(laterRecord.RecordId, restored.RecordId);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static AgentProfile CreateAgent()
    {
        return new AgentProfile(
            "agent-store-test",
            "Store Test",
            "Test agent.",
            new AgentExecutionPolicy());
    }

    private static ModelInvocationRecord CreateModelInvocationRecord(string recordId)
    {
        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-20);
        return new ModelInvocationRecord(
            recordId,
            "session-store-test",
            "thread-store-test",
            "agent-store-test",
            "test-provider",
            "test-model",
            ModelInvocationKind.Completion,
            1,
            1,
            startedAtUtc,
            DateTimeOffset.UtcNow,
            true,
            false,
            StopReason: "stop");
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agentkernel-next-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
