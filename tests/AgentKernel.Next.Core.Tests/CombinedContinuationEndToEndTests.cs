using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class CombinedContinuationEndToEndTests
{
    [Fact]
    public async Task Context_Approval_ExternalInput_Resume_CompletesEndToEnd()
    {
        CombinedScenario scenario = await CreateScenarioAsync("e2e");
        PausedScenario paused = await RunToExternalInputAsync(scenario);

        Assert.Equal(0, paused.ApprovalPending.Checkpoint?.Iteration);
        Assert.Equal(1, paused.ExternalInputPending.Checkpoint?.Iteration);
        Assert.Equal(scenario.RunId, paused.ExternalInput.RunId);
        Assert.Equal(scenario.ThreadId, paused.ExternalInput.ThreadId);
        Assert.Equal(ContextResolutionStatus.Insufficient, paused.ExternalInputPending.ContextResolution?.Status);
        Assert.Empty(scenario.ModelClient.Requests);

        ExternalInputResumeRequest resumeRequest = CreateResumeRequest(paused);
        AgentRunResult completed = await scenario.Kernel.ResumeExternalInputAsync(
            scenario.Agent,
            resumeRequest);

        Assert.True(completed.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Completed, completed.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Completed, completed.Checkpoint?.Kind);
        Assert.Equal(2, completed.Checkpoint?.Iteration);
        Assert.Equal(scenario.RunId, GetRunId(completed.Checkpoint));
        Assert.Equal(scenario.SessionId, completed.Session.SessionId);
        Assert.Equal(scenario.ThreadId, completed.Thread.ThreadId);
        Assert.Equal(ContextResolutionStatus.Resolved, completed.ContextResolution?.Status);
        Assert.Equal("Final answer with resolved context.", completed.AssistantMessage?.GetPrimaryText());

        Assert.Equal(1, scenario.Provider.BuildCallCount);
        Assert.True(scenario.Provider.ConvertResultCount >= 1);
        ToolCall executedCall = Assert.Single(scenario.ToolExecutor.Calls);
        Assert.Equal("context.lookup", executedCall.ToolId);

        ModelCompletionRequest modelRequest = Assert.Single(scenario.ModelClient.Requests);
        Assert.Equal(2, modelRequest.Iteration);
        Assert.Equal(WorkflowCheckpointKind.ExternalInputReceived, modelRequest.Checkpoint?.Kind);
        MultimodalMessage contextMessage = Assert.Single(
            modelRequest.Messages, message => message.Name == "kernel.context");
        Assert.Equal(MessageRole.System, contextMessage.Role);
        Assert.Contains("Rule supplied after approval.", contextMessage.GetPrimaryText(), StringComparison.Ordinal);
        Assert.DoesNotContain(modelRequest.Messages, message => message.Role == MessageRole.Tool);

        IReadOnlyList<ToolExecutionRecord> auditRecords = await scenario.RuntimeStore.QueryAsync(
            new ToolExecutionAuditQuery(
                ThreadId: scenario.ThreadId,
                ToolId: "context.lookup"));
        ToolExecutionRecord audit = Assert.Single(auditRecords);
        Assert.Equal(paused.Approval.ApprovalId, audit.ApprovalId);
        Assert.Equal(executedCall.CallId, audit.CallId);
        Assert.True(audit.Success);

        IReadOnlyList<MultimodalMessage> history = await scenario.RuntimeStore.GetMessagesAsync(
            scenario.ThreadId,
            20);
        Assert.Equal(2, history.Count);
        Assert.Single(history, message => message.MessageId == scenario.UserMessage.MessageId);
        Assert.Single(history, message => message.Role == MessageRole.Assistant);
        Assert.DoesNotContain(history, message => message.MessageId == resumeRequest.Input.MessageId);
        Assert.DoesNotContain(history, message => message.Role == MessageRole.Tool);
        Assert.DoesNotContain(history, message => message.Name == "kernel.context");
    }

    [Fact]
    public async Task DuplicateExternalInputResume_WithSameIdempotencyKey_HasNoSecondSideEffect()
    {
        CombinedScenario scenario = await CreateScenarioAsync("duplicate");
        PausedScenario paused = await RunToExternalInputAsync(scenario);
        ExternalInputResumeRequest resumeRequest = CreateResumeRequest(paused);
        AgentRunResult completed = await scenario.Kernel.ResumeExternalInputAsync(
            scenario.Agent,
            resumeRequest);
        int historyCount = (await scenario.RuntimeStore.GetMessagesAsync(scenario.ThreadId, 20)).Count;

        ExternalInputResumePreflightResult replay =
            await scenario.Kernel.PreflightResumeExternalInputAsync(scenario.Agent, resumeRequest);

        Assert.False(replay.CanResume);
        Assert.Equal(resumeRequest.IdempotencyKey, replay.ExistingResolution?.IdempotencyKey);
        Assert.Contains(
            replay.Issues,
            issue => issue.Code == ExternalInputResumePreflightIssueCodes.AlreadyResolved);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scenario.Kernel.ResumeExternalInputAsync(scenario.Agent, resumeRequest));
        Assert.Contains("already been submitted", exception.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(completed.IsCompleted);
        Assert.Equal(scenario.RunId, GetRunId(completed.Checkpoint));
        Assert.Equal(1, scenario.Provider.BuildCallCount);
        Assert.Single(scenario.ToolExecutor.Calls);
        Assert.Single(scenario.ModelClient.Requests);
        Assert.Equal(
            historyCount,
            (await scenario.RuntimeStore.GetMessagesAsync(scenario.ThreadId, 20)).Count);
        Assert.Single(await scenario.RuntimeStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: scenario.ThreadId, ToolId: "context.lookup")));
        Assert.Single(await ((IExternalInputStore)scenario.RuntimeStore).QueryRequestsAsync(
            new ExternalInputQuery(
                ThreadId: scenario.ThreadId,
                State: ExternalInputRequestState.Resolved)));
    }

    [Fact]
    public async Task CorruptedContextContinuationMetadata_IsRejectedBeforeResumeSideEffects()
    {
        CorruptingExternalInputStore corruptingStore = new();
        CombinedScenario scenario = await CreateScenarioAsync("corrupt", corruptingStore);
        PausedScenario paused = await RunToExternalInputAsync(scenario);
        corruptingStore.CorruptMetadata = true;

        JsonException exception = await Assert.ThrowsAsync<JsonException>(
            () => scenario.Kernel.ResumeExternalInputAsync(
                scenario.Agent,
                CreateResumeRequest(paused)));

        Assert.NotNull(exception);
        Assert.Equal(1, scenario.Provider.BuildCallCount);
        Assert.Equal(1, scenario.Provider.ConvertResultCount);
        Assert.Single(scenario.ToolExecutor.Calls);
        Assert.Empty(scenario.ModelClient.Requests);
        Assert.Single(await scenario.RuntimeStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: scenario.ThreadId, ToolId: "context.lookup")));

        ConversationThread? thread = await scenario.RuntimeStore.GetAsync(scenario.ThreadId);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, thread?.Status);
        WorkflowCheckpoint? checkpoint = await scenario.RuntimeStore.GetLatestCheckpointAsync(
            scenario.ThreadId);
        Assert.Equal(WorkflowCheckpointKind.AwaitingExternalInput, checkpoint?.Kind);
        Assert.Equal(scenario.RunId, GetRunId(checkpoint));
        Assert.Single(await ((IExternalInputStore)scenario.RuntimeStore).QueryRequestsAsync(
            new ExternalInputQuery(
                ThreadId: scenario.ThreadId,
                State: ExternalInputRequestState.Pending)));

        IReadOnlyList<MultimodalMessage> history = await scenario.RuntimeStore.GetMessagesAsync(
            scenario.ThreadId,
            20);
        Assert.Single(history);
        Assert.Equal(scenario.UserMessage.MessageId, history[0].MessageId);
        Assert.DoesNotContain(history, message => message.Role == MessageRole.Tool);
        Assert.DoesNotContain(history, message => message.Name == "kernel.context");
    }

    private static async Task<CombinedScenario> CreateScenarioAsync(
        string suffix,
        CorruptingExternalInputStore? corruptingStore = null)
    {
        string runId = $"run-combined-{suffix}";
        string sessionId = $"session-combined-{suffix}";
        string threadId = $"thread-combined-{suffix}";
        InMemoryAgentRuntimeStore runtimeStore = new();
        corruptingStore?.SetInner((IExternalInputStore)runtimeStore);
        CapturingFinalModelClient modelClient = new();
        InsufficientContextProvider provider = new();
        CountingToolExecutor toolExecutor = new();

        AgentKernelBuilder builder = AgentKernelBuilder.Create()
            .WithRuntimeStore(runtimeStore)
            .WithModelClient(modelClient)
            .WithContextProviderRegistry(new ContextProviderRegistry(new[] { provider }))
            .AddCapabilityPack(CreateContextToolPack(), toolExecutor);
        if (corruptingStore is not null)
        {
            builder.WithExternalInputStore(corruptingStore);
        }

        AgentKernel kernel = await builder.BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            $"agent-combined-{suffix}",
            "Combined Continuation Agent",
            "Exercises the existing continuation runtime.",
            new[]
            {
                new AgentCapabilityGrant("context.read", CapabilityPermission.Execute)
            },
            new AgentExecutionPolicy(MaxToolIterations: 6));
        MultimodalMessage userMessage = MultimodalMessageFactory.Text(
            MessageRole.User,
            "Answer only after acquiring the required rule context.");

        return new CombinedScenario(
            runId,
            sessionId,
            threadId,
            kernel,
            runtimeStore,
            modelClient,
            provider,
            toolExecutor,
            agent,
            userMessage);
    }

    private static async Task<PausedScenario> RunToExternalInputAsync(CombinedScenario scenario)
    {
        AgentRunResult approvalPending = await scenario.Kernel.RunAsync(
            scenario.Agent,
            new AgentRunRequest(
                scenario.SessionId,
                scenario.UserMessage,
                scenario.ThreadId,
                Options: new AgentRunOptions(RunId: scenario.RunId))
            {
                ContextRequest = new ContextRequest(
                    $"request-{scenario.RunId}",
                    "run-placeholder",
                    "session-placeholder",
                    "thread-placeholder",
                    "agent-placeholder",
                    "Find the rule required to answer the user.",
                    DesiredEvidenceKinds: new[] { "rule" },
                    Scope: new ContextScope("thread", scenario.ThreadId))
            });

        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(approvalPending.PendingApproval);
        Assert.False(approvalPending.IsCompleted);
        Assert.Equal(ConversationThreadStatus.WaitingForApproval, approvalPending.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.AwaitingApproval, approvalPending.Checkpoint?.Kind);
        Assert.Equal(scenario.RunId, GetRunId(approvalPending.Checkpoint));
        Assert.Empty(scenario.ToolExecutor.Calls);
        Assert.Empty(scenario.ModelClient.Requests);

        AgentRunResult externalInputPending = await scenario.Kernel.ResumeApprovalAsync(
            scenario.Agent,
            new ApprovalResumeRequest(
                scenario.SessionId,
                scenario.ThreadId,
                approval.ApprovalId,
                ApprovalDecisionKind.Approved));

        ExternalInputRequest externalInput = Assert.IsType<ExternalInputRequest>(
            externalInputPending.PendingExternalInput);
        Assert.False(externalInputPending.IsCompleted);
        Assert.Equal(ConversationThreadStatus.WaitingForExternalInput, externalInputPending.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.AwaitingExternalInput, externalInputPending.Checkpoint?.Kind);
        Assert.Equal(scenario.RunId, GetRunId(externalInputPending.Checkpoint));
        Assert.Equal(scenario.RunId, externalInput.RunId);
        Assert.Equal(scenario.SessionId, externalInput.SessionId);
        Assert.Equal(scenario.ThreadId, externalInput.ThreadId);
        Assert.True(externalInput.Metadata?.ContainsKey(ContextContinuationMetadata.PlanKey));
        Assert.True(externalInput.Metadata?.ContainsKey(ContextContinuationMetadata.ResultsKey));
        Assert.True(externalInput.Metadata?.ContainsKey(
            ContextContinuationMetadata.ExternalInputContinuationKey));
        Assert.Equal(ContextResolutionStatus.Insufficient, externalInputPending.ContextResolution?.Status);
        Assert.Single(scenario.ToolExecutor.Calls);
        Assert.Empty(scenario.ModelClient.Requests);

        return new PausedScenario(
            scenario,
            approvalPending,
            approval,
            externalInputPending,
            externalInput);
    }

    private static ExternalInputResumeRequest CreateResumeRequest(PausedScenario paused)
    {
        return new ExternalInputResumeRequest(
            paused.Scenario.SessionId,
            paused.Scenario.ThreadId,
            paused.ExternalInput.RequestId,
            MultimodalMessageFactory.Text(
                MessageRole.User,
                "Rule supplied after approval."),
            $"resume-{paused.Scenario.RunId}");
    }

    private static string? GetRunId(WorkflowCheckpoint? checkpoint)
    {
        return checkpoint?.Metadata is not null &&
               checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? runId)
            ? runId
            : null;
    }

    private static CapabilityPackDefinition CreateContextToolPack()
    {
        return new CapabilityPackDefinition(
            "combined-context-test",
            "Combined Context Test Pack",
            "Provides a high-risk context source for continuation tests.",
            new[]
            {
                new CapabilityDefinition(
                    "context.read",
                    "Read Context",
                    "Read context evidence.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "context.lookup",
                    "Lookup Context",
                    "Acquire context evidence.",
                    ToolRiskLevel.High,
                    CapabilityId: "context.read")
            });
    }

    private sealed class InsufficientContextProvider : IContextProvider
    {
        public string ProviderId => "combined-context-provider";

        public IReadOnlyList<string> SupportedEvidenceKinds => new[] { "rule" };

        public int BuildCallCount { get; private set; }

        public int ConvertResultCount { get; private set; }

        public ToolCall BuildToolCall(ContextRequest request)
        {
            BuildCallCount++;
            return new ToolCall(
                $"call-{request.RequestId}",
                "context.lookup",
                "{}",
                "Acquire the requested context evidence.");
        }

        public IReadOnlyList<ContextEvidence> ConvertToolResult(
            ContextRequest request,
            ToolCall toolCall,
            ToolResult toolResult)
        {
            ConvertResultCount++;
            return Array.Empty<ContextEvidence>();
        }
    }

    private sealed class CapturingFinalModelClient : IModelClient
    {
        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant,
                    "Final answer with resolved context."),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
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
                "The context source had no matching evidence."));
        }
    }

    private sealed class CorruptingExternalInputStore : IExternalInputStore
    {
        private IExternalInputStore? _inner;

        public bool CorruptMetadata { get; set; }

        public void SetInner(IExternalInputStore inner)
        {
            _inner = inner;
        }

        public Task SaveRequestAsync(
            ExternalInputRequest request,
            CancellationToken cancellationToken = default)
        {
            return Inner.SaveRequestAsync(request, cancellationToken);
        }

        public async Task<ExternalInputRequest?> GetRequestAsync(
            string requestId,
            CancellationToken cancellationToken = default)
        {
            ExternalInputRequest? request = await Inner.GetRequestAsync(requestId, cancellationToken);
            if (!CorruptMetadata || request?.Metadata is null)
            {
                return request;
            }

            Dictionary<string, string> metadata = new(request.Metadata, StringComparer.Ordinal)
            {
                [ContextContinuationMetadata.PlanKey] = "{not-valid-json"
            };
            return request with { Metadata = metadata };
        }

        public Task<IReadOnlyList<ExternalInputRequest>> QueryRequestsAsync(
            ExternalInputQuery query,
            CancellationToken cancellationToken = default)
        {
            return Inner.QueryRequestsAsync(query, cancellationToken);
        }

        public Task<ExternalInputResolutionBeginResult> TryBeginResolutionAsync(
            ExternalInputResolution resolution,
            CancellationToken cancellationToken = default)
        {
            return Inner.TryBeginResolutionAsync(resolution, cancellationToken);
        }

        public Task MarkInputAppliedAsync(
            string requestId,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            return Inner.MarkInputAppliedAsync(requestId, idempotencyKey, cancellationToken);
        }

        public Task MarkResolvedAsync(
            string requestId,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            return Inner.MarkResolvedAsync(requestId, idempotencyKey, cancellationToken);
        }

        public Task<ExternalInputResolution?> GetResolutionAsync(
            string requestId,
            CancellationToken cancellationToken = default)
        {
            return Inner.GetResolutionAsync(requestId, cancellationToken);
        }

        private IExternalInputStore Inner => _inner ?? throw new InvalidOperationException(
            "The corrupting store has not been initialized.");
    }

    private sealed record CombinedScenario(
        string RunId,
        string SessionId,
        string ThreadId,
        AgentKernel Kernel,
        InMemoryAgentRuntimeStore RuntimeStore,
        CapturingFinalModelClient ModelClient,
        InsufficientContextProvider Provider,
        CountingToolExecutor ToolExecutor,
        AgentProfile Agent,
        MultimodalMessage UserMessage);

    private sealed record PausedScenario(
        CombinedScenario Scenario,
        AgentRunResult ApprovalPending,
        ApprovalRequest Approval,
        AgentRunResult ExternalInputPending,
        ExternalInputRequest ExternalInput);
}
