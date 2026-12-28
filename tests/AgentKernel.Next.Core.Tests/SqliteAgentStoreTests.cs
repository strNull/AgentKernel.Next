using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core.Tests;

public sealed class SqliteAgentStoreTests
{
    [Fact]
    public async Task Store_PersistsKernelStateAcrossInstances()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        string root = CreateTempDirectory();

        try
        {
            string databasePath = Path.Combine(root, "agent-kernel.db");
            AgentProfile agent = CreateAgent();
            SqliteAgentStore firstStore = new(
                databasePath,
                loggerFactory.CreateLogger<SqliteAgentStore>());

            SessionDescriptor session = await firstStore.GetOrCreateSessionAsync("session-a", agent);
            ConversationThread thread = await firstStore.GetOrCreateAsync(session, "thread-a");
            MultimodalMessage userMessage = MultimodalMessageFactory.Text(MessageRole.User, "hello sqlite");
            await firstStore.AppendMessageAsync(thread.ThreadId, userMessage);

            ToolCall plannedToolCall = new("call-a", "desktop.shell", "{\"command\":\"dotnet build\"}");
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
                1,
                WorkflowCheckpointKind.AwaitingApproval,
                DateTimeOffset.UtcNow,
                assistantToolCall.MessageId,
                "approval-a");
            await firstStore.SaveCheckpointAsync(checkpoint);

            ApprovalRequest approval = new(
                "approval-a",
                session,
                thread,
                ApprovalSubjectKind.ToolCall,
                "Run build",
                "Approve shell execution.",
                DateTimeOffset.UtcNow,
                checkpoint,
                new ToolDefinition("desktop.shell", "Shell", "Execute shell commands.", ToolRiskLevel.High),
                plannedToolCall);
            await firstStore.SaveAsync(approval);
            ApprovalDecisionCommitResult decision = await firstStore.TryRecordDecisionAsync(approval, new ApprovalResolution(
                approval.ApprovalId,
                ApprovalDecisionKind.Approved,
                DateTimeOffset.UtcNow,
                UserMessage: MultimodalMessageFactory.Text(MessageRole.User, "approved"),
                Code: ApprovalResolutionCodes.Approved,
                Metadata: new Dictionary<string, string>
                {
                    [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.Approved
                }));
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, decision.Outcome);

            DateTimeOffset auditStartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            await firstStore.RecordAsync(new ToolExecutionRecord(
                "record-a",
                session.SessionId,
                thread.ThreadId,
                agent.AgentId,
                "desktop.shell",
                plannedToolCall.ToolId,
                plannedToolCall.CallId,
                plannedToolCall.ArgumentsJson,
                approval.ApprovalId,
                  auditStartedAtUtc,
                  auditStartedAtUtc.AddSeconds(2),
                  true,
                  "build succeeded",
                  Code: ToolExecutionResultCodes.Succeeded));
            await firstStore.RecordAsync(new MemoryAccessRecord(
                "memory-record-a",
                MemoryAccessKind.Ingest,
                "support",
                true,
                DateTimeOffset.UtcNow,
                agent.AgentId,
                session.SessionId,
                thread.ThreadId,
                "memory:support",
                CapabilityPermission.Modify,
                DocumentCount: 2,
                ResultCount: 2,
                Reason: "allowed"));
            DateTimeOffset modelInvocationStartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-30);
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
                        new ModelInputTokenEstimate(31, "test-estimator")
                        {
                            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
                            Confidence = ModelInputTokenEstimateConfidence.High
                        })
                    {
                        EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
                    }
                },
                new ModelInputTokenEstimate(31, "test-estimator")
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
                31,
                100,
                inputSnapshot.FullEstimate);
            await firstStore.RecordAsync(new ModelInvocationRecord(
                "model-record-a",
                session.SessionId,
                thread.ThreadId,
                agent.AgentId,
                "test-provider",
                "test-model",
                ModelInvocationKind.Streaming,
                1,
                1,
                modelInvocationStartedAtUtc,
                modelInvocationStartedAtUtc.AddMilliseconds(500),
                true,
                false,
                StreamEventCount: 3)
            {
                InvocationId = "invocation-a",
                ProviderReportedUsage = new ModelProviderReportedTokenUsage(
                    InputTokens: 34,
                    CacheWriteInputTokens: 7,
                    OutputTokens: 9,
                    TotalTokens: 43),
                InputSnapshot = inputSnapshot,
                ActiveContext = activeContext
            });

            await firstStore.RecordAsync(new OrchestrationEvent(
                OrchestrationEventType.ToolExecuted,
                session.SessionId,
                "Tool executed.",
                DateTimeOffset.UtcNow,
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
                    [OrchestrationEventMetadataKeys.ToolId] = plannedToolCall.ToolId
                }));

            AgentArtifact artifact = await firstStore.SaveAsync(
                new AgentArtifactWriteRequest(
                    "log",
                    "build.log",
                    "text/plain",
                    SessionId: session.SessionId,
                    ThreadId: thread.ThreadId,
                    AgentId: agent.AgentId,
                    SourceToolId: plannedToolCall.ToolId,
                    SourceCallId: plannedToolCall.CallId),
                new MemoryStream(new byte[] { 1, 2, 3, 4 }));

            AgentRunControlSignal signal = new(
                "signal-a",
                thread.ThreadId,
                AgentRunControlSignalKind.Suspend,
                DateTimeOffset.UtcNow,
                session.SessionId,
                agent.AgentId,
                "test pause");
            await firstStore.SignalAsync(signal);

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
                DateTimeOffset.UtcNow.AddSeconds(-10),
                Attempt: 0);
            IAgentRunJobStore firstJobStore = firstStore;
            AgentRunJobPayload jobPayload = new(
                job.JobId,
                job.Kind,
                agent,
                RunRequest: new AgentRunRequest(
                    session.SessionId,
                    MultimodalMessageFactory.Text(MessageRole.User, "run persisted sqlite job"),
                    thread.ThreadId));
            Assert.True(await firstJobStore.CreateAsync(job, jobPayload));
            DateTimeOffset acquiredAt = DateTimeOffset.UtcNow;
            AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(
                await firstJobStore.TryAcquireAsync(
                    job.JobId,
                    "runner-a",
                    TimeSpan.FromMinutes(5),
                    acquiredAt));
            AgentRunResult storedResult = new(
                session,
                completedThread,
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolResult>(),
                null,
                checkpoint,
                true);
            AgentRunJobDescriptor? published = await firstJobStore.TryFinalizeAttemptAsync(
                AgentRunJobLeaseIdentity.FromDescriptor(acquired),
                acquired with
                {
                    Status = AgentRunJobStatus.Completed,
                    CompletedAtUtc = acquiredAt.AddSeconds(1)
                },
                storedResult,
                acquiredAt.AddSeconds(1));
            Assert.NotNull(published);

            SqliteAgentStore secondStore = new(
                databasePath,
                loggerFactory.CreateLogger<SqliteAgentStore>());
            AgentPlan plan = AgentPlan.CreateSingleStep(
                thread.ThreadId,
                agent.AgentId,
                "persist sqlite plan",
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

            IReadOnlyList<SessionDescriptor> restoredSessions = await secondStore.QuerySessionsAsync(
                new SessionQuery(AgentId: agent.AgentId));
            SessionDescriptor? restoredSessionById = await secondStore.GetSessionAsync(session.SessionId);
            IReadOnlyList<MultimodalMessage> messages = await secondStore.GetMessagesAsync(thread.ThreadId, 10);
            IReadOnlyList<ConversationThread> restoredThreads = await secondStore.QueryAsync(
                new ConversationThreadQuery(SessionId: session.SessionId, AgentId: agent.AgentId));
            WorkflowCheckpoint? restoredCheckpoint = await secondStore.GetLatestCheckpointAsync(thread.ThreadId);
            ApprovalRequest? restoredApproval = await ((IApprovalStore)secondStore).GetAsync(approval.ApprovalId);
            ApprovalResolution? restoredResolution = await secondStore.GetResolutionAsync(approval.ApprovalId);
            IReadOnlyList<ApprovalRequest> approvedApprovals = await secondStore.QueryAsync(
                new ApprovalQuery(ThreadId: thread.ThreadId, State: ApprovalState.Approved));
            ToolExecutionRecord? restoredAudit = await ((IToolExecutionAuditStore)secondStore).GetAsync("record-a");
              IReadOnlyList<ToolExecutionRecord> auditQuery = await secondStore.QueryAsync(
                  new ToolExecutionAuditQuery(ThreadId: thread.ThreadId, CapabilityId: "desktop.shell"));
              IReadOnlyList<ToolExecutionRecord> codeAuditQuery = await secondStore.QueryAsync(
                  new ToolExecutionAuditQuery(Code: ToolExecutionResultCodes.Succeeded));
            IReadOnlyList<MemoryAccessRecord> memoryAccessRecords = await secondStore.QueryAsync(
                new MemoryAccessAuditQuery(Collection: "support", AgentId: agent.AgentId));
            MemoryAccessRecord? memoryAccessById = await ((IMemoryAccessAuditStore)secondStore).GetAsync("memory-record-a");
            IReadOnlyList<ModelInvocationRecord> modelInvocationRecords = await secondStore.QueryAsync(
                new ModelInvocationAuditQuery(ThreadId: thread.ThreadId, Kind: ModelInvocationKind.Streaming));
            ModelInvocationRecord? modelInvocationById = await ((IModelInvocationAuditStore)secondStore).GetAsync("model-record-a");
            IReadOnlyList<OrchestrationEvent> events = await secondStore.QueryAsync(
                new OrchestrationEventQuery(ThreadId: thread.ThreadId, EventType: OrchestrationEventType.ToolExecuted));
            OrchestrationEvent? eventById = await ((IOrchestrationEventStore)secondStore).GetAsync(Assert.Single(events).EventId);
            AgentArtifact? restoredArtifact = await ((IAgentArtifactStore)secondStore).GetAsync(artifact.ArtifactId);
            await using Stream artifactContent = await secondStore.OpenReadAsync(artifact.ArtifactId);
            using MemoryStream artifactBuffer = new();
            await artifactContent.CopyToAsync(artifactBuffer);
            AgentRunControlSignal? restoredSignal = await secondStore.GetLatestAsync(thread.ThreadId);
            IAgentRunJobStore secondJobStore = secondStore;
            AgentRunJobDescriptor? restoredJob = await secondJobStore.GetAsync(job.JobId);
            AgentRunJobPayload? restoredPayload = await secondJobStore.GetPayloadAsync(job.JobId);
            AgentRunResult? restoredResult = await secondJobStore.GetResultAsync(job.JobId);
            AgentPlan? restoredPlan = await secondStore.GetPlanAsync(plan.PlanId);
            AgentPlan queriedPlan = Assert.Single(await secondStore.QueryPlansAsync(new AgentPlanQuery(
                SessionId: session.SessionId,
                ThreadId: thread.ThreadId,
                AgentId: agent.AgentId)));
            PlanCheckpoint? restoredPlanCheckpoint = await secondStore.GetLatestPlanCheckpointAsync(plan.PlanId);

            Assert.Equal(session.SessionId, Assert.Single(restoredSessions).SessionId);
            Assert.Equal(session.SessionId, restoredSessionById?.SessionId);
            Assert.Equal(2, messages.Count);
            Assert.Equal(thread.ThreadId, Assert.Single(restoredThreads).ThreadId);
            Assert.Equal("hello sqlite", messages[0].GetPrimaryText());
            Assert.Equal(plannedToolCall.CallId, Assert.Single(messages[1].ToolCalls ?? Array.Empty<ToolCall>()).CallId);
            Assert.Equal(checkpoint.CheckpointId, restoredCheckpoint?.CheckpointId);
            Assert.Equal(approval.ApprovalId, restoredApproval?.ApprovalId);
            Assert.Equal(ApprovalDecisionKind.Approved, restoredResolution?.Decision);
            Assert.Equal("approved", restoredResolution?.UserMessage?.GetPrimaryText());
            Assert.Equal(ApprovalResolutionCodes.Approved, restoredResolution?.Code);
            Assert.Equal(ApprovalResolutionCodes.Approved, restoredResolution?.Metadata?[ApprovalMetadataKeys.ApprovalResolutionCode]);
            Assert.Single(approvedApprovals);
            Assert.Equal(approval.ApprovalId, approvedApprovals[0].ApprovalId);
            Assert.Equal("record-a", restoredAudit?.RecordId);
              Assert.Equal(ToolExecutionResultCodes.Succeeded, restoredAudit?.Code);
              Assert.Single(auditQuery);
              Assert.Single(codeAuditQuery);
            MemoryAccessRecord memoryAccessRecord = Assert.Single(memoryAccessRecords);
            Assert.Equal("memory-record-a", memoryAccessRecord.RecordId);
            Assert.Equal(CapabilityPermission.Modify, memoryAccessRecord.RequiredPermission);
            Assert.Equal(memoryAccessRecord.RecordId, memoryAccessById?.RecordId);
            ModelInvocationRecord modelInvocationRecord = Assert.Single(modelInvocationRecords);
            Assert.Equal("model-record-a", modelInvocationRecord.RecordId);
            Assert.Equal("test-provider", modelInvocationRecord.ProviderName);
            Assert.Equal(3, modelInvocationRecord.StreamEventCount);
            Assert.Equal("invocation-a", modelInvocationRecord.InvocationId);
            Assert.Equal(34L, modelInvocationRecord.ProviderReportedUsage?.InputTokens);
            Assert.Equal(7L, modelInvocationRecord.ProviderReportedUsage?.CacheWriteInputTokens);
            Assert.Equal(9L, modelInvocationRecord.ProviderReportedUsage?.OutputTokens);
            Assert.Equal(43L, modelInvocationRecord.ProviderReportedUsage?.TotalTokens);
            Assert.Equal("input-revision-a", modelInvocationRecord.InputSnapshot?.Revision);
            Assert.Equal("fingerprint-a", Assert.Single(modelInvocationRecord.InputSnapshot!.Components).Fingerprint);
            Assert.Equal(
                ModelInputComponentEstimateRole.AppendMarginal,
                Assert.Single(modelInvocationRecord.InputSnapshot.Components).EstimateRole);
            Assert.Equal(
                ModelInputTokenEstimateEnforcement.Enforceable,
                Assert.Single(modelInvocationRecord.InputSnapshot.Components).Estimate?.Enforcement);
            Assert.Equal(
                ModelInputTokenEstimateConfidence.High,
                modelInvocationRecord.InputSnapshot.FullEstimate?.Confidence);
            Assert.Equal(
                "provider-config-a",
                modelInvocationRecord.InputSnapshot.ProviderConfigurationFingerprint);
            Assert.Equal(ModelActiveContextBasis.EstimateOnly, modelInvocationRecord.ActiveContext?.Basis);
            Assert.Equal(31L, modelInvocationRecord.ActiveContext?.EffectiveInputTokens);
            Assert.Equal(modelInvocationRecord.RecordId, modelInvocationById?.RecordId);
            Assert.Single(events);
            Assert.Equal(plannedToolCall.ToolId, events[0].Metadata?[OrchestrationEventMetadataKeys.ToolId]);
            Assert.Equal(events[0].EventId, eventById?.EventId);
            Assert.Equal(artifact.ArtifactId, restoredArtifact?.ArtifactId);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, artifactBuffer.ToArray());
            Assert.Equal(signal.SignalId, restoredSignal?.SignalId);
            Assert.Equal(job.JobId, restoredJob?.JobId);
            Assert.Equal(agent.AgentId, restoredPayload?.Agent.AgentId);
            Assert.Equal("run persisted sqlite job", restoredPayload?.RunRequest?.UserMessage.GetPrimaryText());
            Assert.True(restoredResult?.IsCompleted);
            Assert.Equal("done", restoredResult?.AssistantMessage?.GetPrimaryText());
            Assert.Equal(plan.PlanId, restoredPlan?.PlanId);
            Assert.Equal(plan.PlanId, queriedPlan.PlanId);
            Assert.Equal(AgentPlanStatus.Completed, restoredPlanCheckpoint?.Status);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task TryAcquireAsync_RespectsLeaseAndOwner()
    {
        string root = CreateTempDirectory();

        try
        {
            string databasePath = Path.Combine(root, "agent-kernel.db");
            AgentProfile agent = CreateAgent();
            SqliteAgentStore store = new(databasePath);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentRunJobDescriptor job = new(
                "job-lease",
                AgentRunJobKind.Run,
                AgentRunJobStatus.Queued,
                agent.AgentId,
                "session-a",
                "thread-a",
                now);

            IAgentRunJobStore jobStore = store;
            AgentRunJobPayload payload = new(
                job.JobId,
                job.Kind,
                agent,
                RunRequest: new AgentRunRequest(
                    job.SessionId,
                    MultimodalMessageFactory.Text(MessageRole.User, "lease"),
                    job.ThreadId));
            Assert.True(await jobStore.CreateAsync(job, payload));

            AgentRunJobDescriptor? firstAcquire = await jobStore.TryAcquireAsync(
                job.JobId,
                "runner-a",
                TimeSpan.FromMinutes(1),
                now,
                CancellationToken.None);
            AgentRunJobDescriptor? blockedAcquire = await jobStore.TryAcquireAsync(
                job.JobId,
                "runner-b",
                TimeSpan.FromMinutes(1),
                now.AddSeconds(10),
                CancellationToken.None);
            AgentRunJobDescriptor? reacquiredAfterLease = await jobStore.TryAcquireAsync(
                job.JobId,
                "runner-b",
                TimeSpan.FromMinutes(1),
                now.AddMinutes(2),
                CancellationToken.None);

            Assert.Equal("runner-a", firstAcquire?.OwnerId);
            Assert.Equal(1, firstAcquire?.Attempt);
            Assert.Null(blockedAcquire);
            Assert.Equal("runner-b", reacquiredAfterLease?.OwnerId);
            Assert.Equal(2, reacquiredAfterLease?.Attempt);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static AgentProfile CreateAgent()
    {
        return new AgentProfile(
            "agent-sqlite-test",
            "SQLite Test",
            "Test agent.",
            new AgentExecutionPolicy());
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
