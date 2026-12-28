using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ContextRuntimeIntegrationTests
{
    [Fact]
    public void ContextContinuationMetadata_RoundTripsPlanAndCompletedToolResults()
    {
        ContextRequest request = new(
            "request-context-snapshot",
            "run-context-snapshot",
            "session-context-snapshot",
            "thread-context-snapshot",
            "agent-context-snapshot",
            "Find the applicable rule.",
            DesiredEvidenceKinds: new[] { "rule" });
        ToolCall toolCall = new(
            "call-context-snapshot",
            "context.lookup",
            "{}");
        ContextAcquisitionPlan plan = new(
            request,
            new[] { new ContextProviderToolCall("test-provider", toolCall) });
        ToolResult completedResult = new(
            toolCall.CallId,
            toolCall.ToolId,
            true,
            "completed context output");

        IReadOnlyDictionary<string, string> metadata =
            ContextContinuationMetadata.Serialize(
                new ContextContinuationSnapshot(plan, new[] { completedResult }));
        ContextContinuationSnapshot restored = Assert.IsType<ContextContinuationSnapshot>(
            ContextContinuationMetadata.Restore(metadata));

        Assert.Equal(request.RequestId, restored.Plan.Request.RequestId);
        Assert.Equal(request.RunId, restored.Plan.Request.RunId);
        Assert.Equal(request.SessionId, restored.Plan.Request.SessionId);
        Assert.Equal(request.ThreadId, restored.Plan.Request.ThreadId);
        Assert.Equal(request.AgentId, restored.Plan.Request.AgentId);
        Assert.Equal(request.Query, restored.Plan.Request.Query);
        Assert.Equal(
            request.DesiredEvidenceKinds,
            restored.Plan.Request.DesiredEvidenceKinds);
        ContextProviderToolCall restoredCall = Assert.Single(restored.Plan.ProviderToolCalls);
        Assert.Equal(toolCall.CallId, restoredCall.ToolCall.CallId);
        ToolResult restoredResult = Assert.Single(restored.CompletedToolResults);
        Assert.Equal(completedResult.CallId, restoredResult.CallId);
        Assert.Equal(completedResult.Output, restoredResult.Output);
    }

    [Fact]
    public async Task RunAsync_ResolvedProviderEvidenceEntersModelContext()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-1", "hash-1", "Applicable rule text.")
        });
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor, provider);

        AgentRunResult result = await RunAsync(kernel, "thread-resolved", includeContextRequest: true);

        Assert.True(result.IsCompleted);
        Assert.Equal(ContextResolutionStatus.Resolved, result.ContextResolution?.Status);
        Assert.Single(toolExecutor.Calls);
        ModelCompletionRequest modelRequest = Assert.Single(modelClient.Requests);
        MultimodalMessage contextMessage = Assert.Single(
            modelRequest.Messages, message => message.Name == "kernel.context");
        Assert.Contains("Applicable rule text.", contextMessage.GetPrimaryText(), StringComparison.Ordinal);
        Assert.DoesNotContain(modelRequest.Messages, message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task RunAsync_ContextProviderToolWithoutGrantIsDeniedBeforeExecution()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-denied", "hash-denied", "Denied context")
        });
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor, provider);
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-context-default-deny",
            "Context Default Deny",
            "Test agent.");

        AgentRunResult result = await RunAsync(
            kernel,
            agent,
            "thread-context-default-deny",
            "run-context-default-deny",
            new[] { "rule" });

        Assert.Equal(ContextResolutionStatus.Insufficient, result.ContextResolution?.Status);
        Assert.IsType<ExternalInputRequest>(result.PendingExternalInput);
        Assert.Empty(toolExecutor.Calls);
        Assert.Empty(modelClient.Requests);
        ToolResult denied = Assert.Single(result.ToolResults);
        Assert.False(denied.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, denied.FailureKind);
    }

    [Fact]
    public async Task RunAsync_ConflictingEvidenceEntersStructuredExternalInput()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-1", "hash-1", "Rule A"),
            CreateEvidence(request, "evidence-2", "hash-2", "Rule B")
        });
        CapturingModelClient modelClient = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, new RecordingToolExecutor(), provider);

        AgentRunResult result = await RunAsync(kernel, "thread-conflict", includeContextRequest: true);

        Assert.Equal(ContextResolutionStatus.Conflict, result.ContextResolution?.Status);
        ExternalInputRequest pending = Assert.IsType<ExternalInputRequest>(
            result.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, result.Thread.Status);
        Assert.Equal(ExternalInputKind.Structured, pending.Requirement.Kind);
        Assert.Contains("selectedEvidenceId", pending.Requirement.JsonSchema, StringComparison.Ordinal);
        Assert.Contains("evidence-1", pending.Requirement.JsonSchema, StringComparison.Ordinal);
        Assert.Contains("evidence-2", pending.Requirement.JsonSchema, StringComparison.Ordinal);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task RunAsync_ExpiredEvidenceEntersExternalInputWithoutModelCall()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-expired", "hash-expired", "Old rule") with
            {
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
            }
        });
        CapturingModelClient modelClient = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, new RecordingToolExecutor(), provider);

        AgentRunResult result = await RunAsync(kernel, "thread-expired", includeContextRequest: true);

        Assert.Equal(ContextResolutionStatus.Insufficient, result.ContextResolution?.Status);
        Assert.IsType<ExternalInputRequest>(result.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, result.Thread.Status);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task RunAsync_NoMatchingProviderEntersExistingExternalInput()
    {
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor);

        AgentRunResult result = await RunAsync(kernel, "thread-no-provider", includeContextRequest: true);

        Assert.Equal(ContextResolutionStatus.Insufficient, result.ContextResolution?.Status);
        Assert.Empty(toolExecutor.Calls);
        ExternalInputRequest pending = Assert.IsType<ExternalInputRequest>(
            result.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, result.Thread.Status);
        Assert.True(pending.Metadata?.ContainsKey(ContextContinuationMetadata.PlanKey));
        Assert.True(pending.Metadata?.ContainsKey(
            ContextContinuationMetadata.ExternalInputContinuationKey));
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task ResumeExternalInputAsync_InsufficientSuppliedEvidenceResolvesAndContinues()
    {
        string runId = "run-context-insufficient-resume";
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(
            runtimeStore,
            modelClient,
            toolExecutor);
        AgentProfile agent = CreateAgent("agent-context-insufficient-resume");
        AgentRunResult paused = await RunAsync(
            kernel,
            agent,
            "thread-context-insufficient-resume",
            runId,
            new[] { "rule" });
        ExternalInputRequest pending = Assert.IsType<ExternalInputRequest>(
            paused.PendingExternalInput);
        MultimodalMessage supplied = MultimodalMessageFactory.Text(
            MessageRole.User,
            "Late arrival starts after 09:00.");

        AgentRunResult resumed = await kernel.ResumeExternalInputAsync(
            agent,
            new ExternalInputResumeRequest(
                paused.Session.SessionId,
                paused.Thread.ThreadId,
                pending.RequestId,
                supplied,
                "resume-context-insufficient"));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(ContextResolutionStatus.Resolved, resumed.ContextResolution?.Status);
        Assert.Equal(paused.Thread.ThreadId, resumed.Thread.ThreadId);
        Assert.Equal(
            runId,
            resumed.Checkpoint?.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Empty(toolExecutor.Calls);
        MultimodalMessage contextMessage = Assert.Single(
            Assert.Single(modelClient.Requests).Messages,
            message => message.Name == "kernel.context");
        Assert.Contains("Late arrival starts after 09:00.", contextMessage.GetPrimaryText());
        IReadOnlyList<MultimodalMessage> history = await runtimeStore.GetMessagesAsync(
            paused.Thread.ThreadId,
            20);
        Assert.DoesNotContain(history, message => message.MessageId == supplied.MessageId);
        Assert.DoesNotContain(history, message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task ResumeExternalInputAsync_ConflictSelectionUsesOnlySelectedEvidence()
    {
        string runId = "run-context-conflict-resume";
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-a", "hash-a", "Rule A"),
            CreateEvidence(request, "evidence-b", "hash-b", "Rule B")
        });
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(
            runtimeStore,
            modelClient,
            toolExecutor,
            provider);
        AgentProfile agent = CreateAgent("agent-context-conflict-resume");
        AgentRunResult paused = await RunAsync(
            kernel,
            agent,
            "thread-context-conflict-resume",
            runId,
            new[] { "rule" });
        ExternalInputRequest pending = Assert.IsType<ExternalInputRequest>(
            paused.PendingExternalInput);
        MultimodalMessage selection = StructuredUserInput(
            """{"selectedEvidenceId":"evidence-b"}""");

        AgentRunResult resumed = await kernel.ResumeExternalInputAsync(
            agent,
            new ExternalInputResumeRequest(
                paused.Session.SessionId,
                paused.Thread.ThreadId,
                pending.RequestId,
                selection,
                "resume-context-conflict"));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(paused.Thread.ThreadId, resumed.Thread.ThreadId);
        Assert.Equal(
            runId,
            resumed.Checkpoint?.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Single(toolExecutor.Calls);
        MultimodalMessage contextMessage = Assert.Single(
            Assert.Single(modelClient.Requests).Messages,
            message => message.Name == "kernel.context");
        Assert.Contains("Rule B", contextMessage.GetPrimaryText());
        Assert.DoesNotContain("Rule A", contextMessage.GetPrimaryText());
    }

    [Fact]
    public async Task ResumeExternalInputAsync_InvalidConflictCandidateIsRejectedBeforeConsumption()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-a", "hash-a", "Rule A"),
            CreateEvidence(request, "evidence-b", "hash-b", "Rule B")
        });
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(
            runtimeStore,
            modelClient,
            toolExecutor,
            provider);
        AgentProfile agent = CreateAgent("agent-context-invalid-selection");
        AgentRunResult paused = await RunAsync(
            kernel,
            agent,
            "thread-context-invalid-selection",
            "run-context-invalid-selection",
            new[] { "rule" });
        ExternalInputRequest pending = Assert.IsType<ExternalInputRequest>(
            paused.PendingExternalInput);
        MultimodalMessage invalidSelection = StructuredUserInput(
            """{"selectedEvidenceId":"missing-evidence"}""");
        ExternalInputResumeRequest resumeRequest = new(
            paused.Session.SessionId,
            paused.Thread.ThreadId,
            pending.RequestId,
            invalidSelection,
            "resume-context-invalid-selection");

        ExternalInputResumePreflightResult preflight =
            await kernel.PreflightResumeExternalInputAsync(agent, resumeRequest);

        Assert.False(preflight.CanResume);
        Assert.Contains(
            preflight.Issues,
            issue => issue.Code == ExternalInputResumePreflightIssueCodes.InputRejected);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.ResumeExternalInputAsync(agent, resumeRequest));
        Assert.Null(await runtimeStore.GetResolutionAsync(pending.RequestId));
        ConversationThread waitingThread = Assert.IsType<ConversationThread>(
            await runtimeStore.GetAsync(paused.Thread.ThreadId));
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, waitingThread.Status);
        IReadOnlyList<MultimodalMessage> history = await runtimeStore.GetMessagesAsync(
            paused.Thread.ThreadId,
            20);
        Assert.DoesNotContain(history, message => message.MessageId == invalidSelection.MessageId);
        Assert.DoesNotContain(history, message => message.Role == MessageRole.Tool);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task ResumeExternalInputAsync_SuppliedEvidenceCanRemainInsufficientAndWaitAgain()
    {
        string runId = "run-context-still-insufficient";
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(
            runtimeStore,
            modelClient,
            toolExecutor);
        AgentProfile agent = CreateAgent("agent-context-still-insufficient", maxIterations: 5);
        AgentRunResult paused = await RunAsync(
            kernel,
            agent,
            "thread-context-still-insufficient",
            runId,
            new[] { "rule", "policy" });
        ExternalInputRequest firstRequest = Assert.IsType<ExternalInputRequest>(
            paused.PendingExternalInput);

        AgentRunResult waitingAgain = await kernel.ResumeExternalInputAsync(
            agent,
            new ExternalInputResumeRequest(
                paused.Session.SessionId,
                paused.Thread.ThreadId,
                firstRequest.RequestId,
                MultimodalMessageFactory.Text(MessageRole.User, "Supplied rule context."),
                "resume-context-still-insufficient"));

        ExternalInputRequest secondRequest = Assert.IsType<ExternalInputRequest>(
            waitingAgain.PendingExternalInput);
        Assert.NotEqual(firstRequest.RequestId, secondRequest.RequestId);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, waitingAgain.Thread.Status);
        Assert.Equal(ContextResolutionStatus.Insufficient, waitingAgain.ContextResolution?.Status);
        Assert.Equal(
            runId,
            secondRequest.RunId);
        Assert.Equal(paused.Thread.ThreadId, secondRequest.ThreadId);
        Assert.Empty(toolExecutor.Calls);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task ContextApprovalCanBeFollowedByExternalInputAndResume()
    {
        string runId = "run-context-approval-external";
        RecordingContextProvider provider = new(_ => Array.Empty<ContextEvidence>());
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(new[] { provider }))
            .AddCapabilityPack(CreateContextToolPack(ToolRiskLevel.High), toolExecutor)
            .BuildAsync();
        AgentProfile agent = CreateAgent("agent-context-approval-external", maxIterations: 6);
        AgentRunResult approvalPending = await RunAsync(
            kernel,
            agent,
            "thread-context-approval-external",
            runId,
            new[] { "rule" });
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(approvalPending.PendingApproval);

        AgentRunResult inputPending = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                approvalPending.Session.SessionId,
                approvalPending.Thread.ThreadId,
                approval.ApprovalId,
                ApprovalDecisionKind.Approved));
        ExternalInputRequest externalInput = Assert.IsType<ExternalInputRequest>(
            inputPending.PendingExternalInput);

        AgentRunResult completed = await kernel.ResumeExternalInputAsync(
            agent,
            new ExternalInputResumeRequest(
                inputPending.Session.SessionId,
                inputPending.Thread.ThreadId,
                externalInput.RequestId,
                MultimodalMessageFactory.Text(MessageRole.User, "Rule supplied after approval."),
                "resume-context-after-approval"));

        Assert.True(completed.IsCompleted);
        Assert.Equal(ContextResolutionStatus.Resolved, completed.ContextResolution?.Status);
        Assert.Equal(runId, completed.Checkpoint?.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        Assert.Equal(approvalPending.Thread.ThreadId, completed.Thread.ThreadId);
        Assert.Single(toolExecutor.Calls);
        Assert.Contains(
            Assert.Single(modelClient.Requests).Messages,
            message => message.Name == "kernel.context" &&
                       message.GetPrimaryText().Contains(
                           "Rule supplied after approval.",
                           StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WithoutContextRequestKeepsExistingModelFlow()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-unused", "hash-unused", "Unused")
        });
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await CreateKernelAsync(modelClient, toolExecutor, provider);

        AgentRunResult result = await RunAsync(kernel, "thread-no-request", includeContextRequest: false);

        Assert.True(result.IsCompleted);
        Assert.Null(result.ContextResolution);
        Assert.Equal(0, provider.BuildCallCount);
        Assert.Empty(toolExecutor.Calls);
        ModelCompletionRequest request = Assert.Single(modelClient.Requests);
        Assert.Equal(0, request.Iteration);
        Assert.DoesNotContain(request.Messages, message => message.Name == "kernel.context");
    }

    [Fact]
    public async Task ResumeApprovalAsync_ContextAcquisitionContinuesWithResolvedEvidence()
    {
        RecordingContextProvider provider = new(request => new[]
        {
            CreateEvidence(request, "evidence-approved", "hash-approved", "Approved context")
        });
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(new[] { provider }))
            .AddCapabilityPack(CreateContextToolPack(ToolRiskLevel.High), toolExecutor)
            .BuildAsync();
        AgentProfile agent = CreateAgent("agent-context-approval");
        const string threadId = "thread-context-approval";
        AgentRunRequest request = new(
            "session-context-approval",
            MultimodalMessageFactory.Text(MessageRole.User, "answer with approved context"),
            threadId)
        {
            ContextRequest = new ContextRequest(
                "request-context-approval",
                "run-placeholder",
                "session-placeholder",
                "thread-placeholder",
                "agent-placeholder",
                "Find the approved context.",
                DesiredEvidenceKinds: new[] { "rule" },
                Scope: new ContextScope("thread", threadId))
        };

        AgentRunResult pending = await kernel.RunAsync(agent, request);

        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        Assert.Empty(modelClient.Requests);
        AgentRunResult resumed = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                pending.Session.SessionId,
                pending.Thread.ThreadId,
                approval.ApprovalId,
                ApprovalDecisionKind.Approved));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(ContextResolutionStatus.Resolved, resumed.ContextResolution?.Status);
        Assert.Single(toolExecutor.Calls);
        Assert.Contains(
            Assert.Single(modelClient.Requests).Messages,
            message => message.Name == "kernel.context" &&
                       message.GetPrimaryText().Contains("Approved context", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResumeExternalInputAsync_ContextContinuationKeepsRunAndThreadIdentity()
    {
        ContextExternalInputScenario scenario = await RunContextExternalInputScenarioAsync(
            "identity");

        AgentRunResult resumed = await ResumeContextExternalInputAsync(scenario);

        Assert.True(resumed.IsCompleted);
        Assert.Equal(scenario.Paused.Session.SessionId, resumed.Session.SessionId);
        Assert.Equal(scenario.Paused.Thread.ThreadId, resumed.Thread.ThreadId);
        Assert.Equal(
            scenario.RunId,
            resumed.Checkpoint?.Metadata?[OrchestrationEventMetadataKeys.RunId]);
        ModelCompletionRequest modelRequest = Assert.Single(scenario.ModelClient.Requests);
        Assert.Equal(1, modelRequest.Iteration);
        Assert.Equal(WorkflowCheckpointKind.ExternalInputReceived, modelRequest.Checkpoint?.Kind);
    }

    [Fact]
    public async Task ResumeExternalInputAsync_CompletedContextCallIsNotReexecuted()
    {
        ContextExternalInputScenario scenario = await RunContextExternalInputScenarioAsync(
            "no-repeat");

        AgentRunResult resumed = await ResumeContextExternalInputAsync(scenario);

        Assert.True(resumed.IsCompleted);
        Assert.Equal(1, scenario.Provider.BuildCallCount);
        Assert.Equal(1, scenario.Provider.ConvertResultCount);
        Assert.Empty(scenario.ToolExecutor.Calls);
        Assert.Equal(ContextResolutionStatus.Resolved, resumed.ContextResolution?.Status);
        Assert.Contains(
            Assert.Single(scenario.ModelClient.Requests).Messages,
            message => message.Name == "kernel.context" &&
                       message.GetPrimaryText().Contains(
                           "Context supplied after resume.",
                           StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResumeExternalInputAsync_ContextContinuationDoesNotAppendResolutionToHistory()
    {
        ContextExternalInputScenario scenario = await RunContextExternalInputScenarioAsync(
            "history");

        await ResumeContextExternalInputAsync(scenario);

        IReadOnlyList<MultimodalMessage> messages =
            await scenario.RuntimeStore.GetMessagesAsync(
                scenario.Paused.Thread.ThreadId,
                20);
        Assert.DoesNotContain(messages, message =>
            message.MessageId == scenario.SuppliedInput.MessageId);
        Assert.DoesNotContain(messages, message => message.Role == MessageRole.Tool);
    }

    private static async Task<ContextExternalInputScenario> RunContextExternalInputScenarioAsync(
        string suffix)
    {
        string runId = $"run-context-external-{suffix}";
        InMemoryAgentRuntimeStore runtimeStore = new();
        CapturingModelClient modelClient = new();
        RecordingToolExecutor toolExecutor = new();
        ExternalInputContextProvider provider = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(new[] { provider }))
            .AddCapabilityPack(CreateContextToolPack(), toolExecutor)
            .BuildAsync();
        AgentProfile agent = new(
            "agent-context-external",
            "Context External Input Agent",
            "Test context continuation across external input.",
            new AgentExecutionPolicy(MaxToolIterations: 4));
        string threadId = $"thread-context-external-{suffix}";
        AgentRunRequest request = new(
            $"session-context-external-{suffix}",
            MultimodalMessageFactory.Text(MessageRole.User, "answer after context input"),
            threadId,
            Options: new AgentRunOptions(RunId: runId))
        {
            ContextRequest = new ContextRequest(
                $"request-context-external-{suffix}",
                "run-placeholder",
                "session-placeholder",
                "thread-placeholder",
                "agent-placeholder",
                "Find the externally supplied context.",
                DesiredEvidenceKinds: new[] { "rule" },
                Scope: new ContextScope("thread", threadId))
        };

        AgentRunResult paused = await kernel.RunAsync(agent, request);
        ExternalInputRequest pending =
            Assert.IsType<ExternalInputRequest>(paused.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, paused.Thread.Status);
        Assert.True(pending.Metadata?.ContainsKey(ContextContinuationMetadata.PlanKey));
        Assert.True(pending.Metadata?.ContainsKey(ContextContinuationMetadata.ResultsKey));
        MultimodalMessage suppliedInput =
            MultimodalMessageFactory.Text(MessageRole.User, "Use the supplied context.");

        return new ContextExternalInputScenario(
            runId,
            kernel,
            runtimeStore,
            modelClient,
            toolExecutor,
            provider,
            agent,
            paused,
            pending,
            suppliedInput);
    }

    private static Task<AgentRunResult> ResumeContextExternalInputAsync(
        ContextExternalInputScenario scenario)
    {
        return scenario.Kernel.ResumeExternalInputAsync(
            scenario.Agent,
            new ExternalInputResumeRequest(
                scenario.Paused.Session.SessionId,
                scenario.Paused.Thread.ThreadId,
                scenario.Pending.RequestId,
                scenario.SuppliedInput,
                $"resume-{scenario.RunId}"));
    }

    private static async Task<AgentKernel> CreateKernelAsync(
        IModelClient modelClient,
        IToolExecutor toolExecutor,
        params IContextProvider[] providers)
    {
        return await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(providers))
            .AddCapabilityPack(CreateContextToolPack(), toolExecutor)
            .BuildAsync();
    }

    private static async Task<AgentKernel> CreateKernelAsync(
        InMemoryAgentRuntimeStore runtimeStore,
        IModelClient modelClient,
        IToolExecutor toolExecutor,
        params IContextProvider[] providers)
    {
        return await AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(providers))
            .AddCapabilityPack(CreateContextToolPack(), toolExecutor)
            .BuildAsync();
    }

    private static Task<AgentRunResult> RunAsync(
        AgentKernel kernel,
        string threadId,
        bool includeContextRequest)
    {
        AgentRunRequest request = new(
            $"session-{threadId}",
            MultimodalMessageFactory.Text(MessageRole.User, "answer with applicable context"),
            threadId);
        if (includeContextRequest)
        {
            request = request with
            {
                ContextRequest = new ContextRequest(
                    $"request-{threadId}",
                    "host-run-placeholder",
                    "host-session-placeholder",
                    "host-thread-placeholder",
                    "host-agent-placeholder",
                    "Find the applicable rule.",
                    DesiredEvidenceKinds: new[] { "rule" },
                    Scope: new ContextScope("thread", threadId))
            };
        }

        return kernel.RunAsync(
            CreateAgent("agent-context"),
            request);
    }

    private static Task<AgentRunResult> RunAsync(
        AgentKernel kernel,
        AgentProfile agent,
        string threadId,
        string runId,
        IReadOnlyList<string> desiredEvidenceKinds)
    {
        return kernel.RunAsync(
            agent,
            new AgentRunRequest(
                $"session-{threadId}",
                MultimodalMessageFactory.Text(MessageRole.User, "answer with applicable context"),
                threadId,
                Options: new AgentRunOptions(RunId: runId))
            {
                ContextRequest = new ContextRequest(
                    $"request-{threadId}",
                    "host-run-placeholder",
                    "host-session-placeholder",
                    "host-thread-placeholder",
                    "host-agent-placeholder",
                    "Find the applicable rule.",
                    DesiredEvidenceKinds: desiredEvidenceKinds,
                    Scope: new ContextScope("thread", threadId))
            });
    }

    private static AgentProfile CreateAgent(string agentId, int maxIterations = 4)
    {
        return AgentProfile.CreateWithCapabilities(
            agentId,
            "Context Agent",
            "Test context intelligence.",
            new[]
            {
                new AgentCapabilityGrant("context.read", CapabilityPermission.Execute)
            },
            new AgentExecutionPolicy(MaxToolIterations: maxIterations));
    }

    private static MultimodalMessage StructuredUserInput(string json)
    {
        return new MultimodalMessage(
            Guid.NewGuid().ToString("N"),
            MessageRole.User,
            new MessagePart[]
            {
                new StructuredDataMessagePart("application/json", json)
            },
            DateTimeOffset.UtcNow);
    }

    private static CapabilityPackDefinition CreateContextToolPack(
        ToolRiskLevel riskLevel = ToolRiskLevel.Low)
    {
        return new CapabilityPackDefinition(
            "context-test",
            "Context Test Pack",
            "Provides a tool-backed test context source.",
            new[]
            {
                new CapabilityDefinition(
                    "context.read",
                    "Read Context",
                    "Read context evidence.",
                    riskLevel)
            },
            new[]
            {
                new ToolDefinition(
                    "context.lookup",
                    "Lookup Context",
                    "Acquire context evidence.",
                    riskLevel,
                    CapabilityId: "context.read")
            });
    }

    private static ContextEvidence CreateEvidence(
        ContextRequest request,
        string evidenceId,
        string contentHash,
        string text)
    {
        return new ContextEvidence(
            evidenceId,
            "rule",
            "test-provider",
            request.Scope,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            0.8,
            new[]
            {
                new ContextEvidenceProvenance(
                    ProviderId: "test-provider",
                    ToolId: "context.lookup",
                    ToolCallId: $"call-{request.RequestId}",
                    ContentHash: contentHash)
            },
            new MessagePart[] { new TextMessagePart(text) });
    }

    private sealed class RecordingContextProvider : IContextProvider
    {
        private readonly Func<ContextRequest, IReadOnlyList<ContextEvidence>> _evidenceFactory;

        public RecordingContextProvider(
            Func<ContextRequest, IReadOnlyList<ContextEvidence>> evidenceFactory)
        {
            _evidenceFactory = evidenceFactory;
        }

        public string ProviderId => "test-provider";

        public IReadOnlyList<string> SupportedEvidenceKinds => new[] { "rule" };

        public int BuildCallCount { get; private set; }

        public ToolCall BuildToolCall(ContextRequest request)
        {
            BuildCallCount++;
            return new ToolCall(
                $"call-{request.RequestId}",
                "context.lookup",
                "{}",
                "Acquire requested context evidence.");
        }

        public IReadOnlyList<ContextEvidence> ConvertToolResult(
            ContextRequest request,
            ToolCall toolCall,
            ToolResult toolResult)
        {
            return toolResult.Success
                ? _evidenceFactory(request)
                : Array.Empty<ContextEvidence>();
        }
    }

    private sealed class ExternalInputContextProvider : IContextProvider
    {
        public string ProviderId => "external-input-context-provider";

        public IReadOnlyList<string> SupportedEvidenceKinds => new[] { "rule" };

        public int BuildCallCount { get; private set; }

        public int ConvertResultCount { get; private set; }

        public ToolCall BuildToolCall(ContextRequest request)
        {
            BuildCallCount++;
            return new ToolCall(
                $"call-{request.RequestId}",
                "kernel.request_external_input",
                """{"prompt":"Provide the missing context.","inputKind":"text"}""");
        }

        public IReadOnlyList<ContextEvidence> ConvertToolResult(
            ContextRequest request,
            ToolCall toolCall,
            ToolResult toolResult)
        {
            ConvertResultCount++;
            return toolResult.Success
                ? new[]
                {
                    CreateEvidence(
                        request,
                        "evidence-context-external",
                        "hash-context-external",
                        "Context supplied after resume.")
                }
                : Array.Empty<ContextEvidence>();
        }
    }

    private sealed class CapturingModelClient : IModelClient
    {
        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class RecordingToolExecutor : IToolExecutor
    {
        public List<ToolCall> Calls { get; } = new();

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(toolCall);
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "context source output"));
        }
    }

    private sealed record ContextExternalInputScenario(
        string RunId,
        AgentKernel Kernel,
        InMemoryAgentRuntimeStore RuntimeStore,
        CapturingModelClient ModelClient,
        RecordingToolExecutor ToolExecutor,
        ExternalInputContextProvider Provider,
        AgentProfile Agent,
        AgentRunResult Paused,
        ExternalInputRequest Pending,
        MultimodalMessage SuppliedInput);
}
