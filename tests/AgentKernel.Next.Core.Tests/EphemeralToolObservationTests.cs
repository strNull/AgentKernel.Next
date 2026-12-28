using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class EphemeralToolObservationTests
{
    private const string RawMarker = "RAW_EPHEMERAL_SECRET";

    [Fact]
    public async Task SuccessfulObservation_ReachesOnlyImmediateModelRequest_AndNeverPersists()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        byte[] expected = buffer.ToArray();
        EphemeralToolObservation observation = CreateObservation("observation-1", buffer);
        ScriptedModelClient model = new(
            RequestTool("call-observe", "test.observe"),
            RequestTool("call-follow-up", "test.text"),
            Complete("done"));
        DelegateToolExecutor executor = new(call => call.ToolId == "test.observe"
            ? Success(call, "observed") with { EphemeralObservation = observation }
            : Success(call, "text only"));
        RuntimeFixture fixture = CreateFixture(
            model,
            executor,
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low),
            new ToolDefinition("test.text", "Text", "Produces text.", ToolRiskLevel.Low));

        AgentRunResult result = await fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-observation", UserMessage("observe")));

        Assert.True(result.IsCompleted);
        Assert.Equal(3, model.Snapshots.Count);
        Assert.Empty(model.Snapshots[0].Images);
        Assert.Equal(expected, Assert.Single(model.Snapshots[1].Images));
        Assert.Empty(model.Snapshots[2].Images);
        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
        Assert.All(result.ToolResults, toolResult => Assert.Null(toolResult.EphemeralObservation));

        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(model.Snapshots[1].Checkpoint);
        Assert.Equal("runtime_only", checkpoint.Metadata?["agentkernel.ephemeralObservation.state"]);
        Assert.Equal("1", checkpoint.Metadata?["agentkernel.ephemeralObservation.count"]);
        Assert.DoesNotContain(RawMarker, JsonSerializer.Serialize(checkpoint), StringComparison.Ordinal);

        IReadOnlyList<MultimodalMessage> persisted = await fixture.ConversationStore.GetMessagesAsync(
            result.Thread.ThreadId,
            100);
        Assert.DoesNotContain(persisted.SelectMany(message => message.Parts), part => part is ImageMessagePart);
        string persistedJson = JsonSerializer.Serialize(persisted);
        Assert.DoesNotContain(RawMarker, persistedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(expected), persistedJson, StringComparison.Ordinal);

        IReadOnlyList<ToolExecutionRecord> audit = await fixture.AuditStore.QueryAsync(
            new ToolExecutionAuditQuery(ThreadId: result.Thread.ThreadId, Take: 20));
        string auditJson = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain(RawMarker, auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(expected), auditJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderRetry_ReusesCurrentObservation_ThenCleansIt()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        byte[] expected = buffer.ToArray();
        EphemeralToolObservation observation = CreateObservation("observation-retry", buffer);
        ScriptedModelClient model = new(
            RequestTool("call-retry", "test.observe"),
            (request, _) =>
            {
                Assert.False(observation.IsDisposed);
                return Task.FromException<ModelCompletionResponse>(
                    new ModelProviderException("test", "retry", 429));
            },
            (request, _) =>
            {
                Assert.False(observation.IsDisposed);
                return Task.FromResult(FinalResponse("retried"));
            });
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => Success(call, "observed") with { EphemeralObservation = observation }),
            new[] { new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low) },
            CreateRetryExecutor(maxAttempts: 2));

        AgentRunResult result = await fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-retry", UserMessage("observe")));

        Assert.True(result.IsCompleted);
        Assert.Equal(3, model.Snapshots.Count);
        Assert.Equal(expected, Assert.Single(model.Snapshots[1].Images));
        Assert.Equal(expected, Assert.Single(model.Snapshots[2].Images));
        Assert.Same(model.Requests[1], model.Requests[2]);
        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task ProviderFailure_CleansObservation()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        EphemeralToolObservation observation = CreateObservation("observation-failure", buffer);
        ScriptedModelClient model = new(
            RequestTool("call-failure", "test.observe"),
            (_, _) => Task.FromException<ModelCompletionResponse>(
                new ModelProviderException("test", "bad request", 400)));
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => Success(call, "observed") with { EphemeralObservation = observation }),
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low));

        await Assert.ThrowsAsync<ModelProviderException>(() => fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-failure", UserMessage("observe"))));

        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task Cancellation_CleansObservation()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        EphemeralToolObservation observation = CreateObservation("observation-cancel", buffer);
        TaskCompletionSource modelStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedModelClient model = new(
            RequestTool("call-cancel", "test.observe"),
            async (_, cancellationToken) =>
            {
                modelStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return FinalResponse("unreachable");
            });
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => Success(call, "observed") with { EphemeralObservation = observation }),
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low));
        using CancellationTokenSource cancellation = new();

        Task<AgentRunResult> run = fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-cancel", UserMessage("observe")),
            cancellationToken: cancellation.Token);
        await modelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await run;

        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task FailedTool_DoesNotProjectObservation()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        EphemeralToolObservation observation = CreateObservation("observation-tool-failure", buffer);
        ScriptedModelClient model = new(
            RequestTool("call-tool-failure", "test.observe"),
            Complete("handled"));
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => new ToolResult(
                call.CallId,
                call.ToolId,
                false,
                string.Empty,
                "capture failed")
            {
                EphemeralObservation = observation
            }),
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low));

        AgentRunResult result = await fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-tool-failure", UserMessage("observe")));

        Assert.True(result.IsCompleted);
        Assert.Empty(model.Snapshots[1].Images);
        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task ApprovedTool_ProjectsObservationBeforeContinuing()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        byte[] expected = buffer.ToArray();
        EphemeralToolObservation observation = CreateObservation("observation-approval", buffer);
        ScriptedModelClient model = new(
            RequestTool("call-approval", "test.observe"),
            Complete("approved"));
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => Success(call, "observed") with { EphemeralObservation = observation }),
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.High));
        AgentProfile agent = CreateAgent();

        AgentRunResult pending = await fixture.Orchestrator.RunAsync(
            agent,
            new AgentRunRequest("session-approval", UserMessage("observe")));
        AgentRunResult resumed = await fixture.Orchestrator.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                "session-approval",
                pending.Thread.ThreadId,
                pending.PendingApproval!.ApprovalId,
                ApprovalDecisionKind.Approved));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(expected, Assert.Single(model.Snapshots[1].Images));
        Assert.Null(Assert.Single(resumed.ToolResults).EphemeralObservation);
        Assert.True(observation.IsDisposed);
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task MultipleObservations_AreBoundedDeterministically()
    {
        List<byte[]> buffers = Enumerable.Range(0, 5)
            .Select(index => Encoding.UTF8.GetBytes($"observation-{index}"))
            .ToList();
        List<EphemeralToolObservation> observations = buffers
            .Select((buffer, index) => CreateObservation($"observation-{index}", buffer))
            .ToList();
        ToolCall[] calls = Enumerable.Range(0, 5)
            .Select(index => new ToolCall($"call-{index}", "test.observe", "{}"))
            .ToArray();
        ScriptedModelClient model = new(
            (_, _) => Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "observe"),
                calls)),
            Complete("done"));
        int executionIndex = 0;
        RuntimeFixture fixture = CreateFixture(
            model,
            new DelegateToolExecutor(call => Success(call, "observed") with
            {
                EphemeralObservation = observations[executionIndex++]
            }),
            new ToolDefinition("test.observe", "Observe", "Produces an observation.", ToolRiskLevel.Low));

        AgentRunResult result = await fixture.Orchestrator.RunAsync(
            CreateAgent(),
            new AgentRunRequest("session-bounds", UserMessage("observe")));

        Assert.Equal(EphemeralToolObservationLimits.MaxObservationsPerModelInvocation, model.Snapshots[1].Images.Count);
        ToolResult refused = Assert.Single(result.ToolResults, toolResult =>
            toolResult.Code == "tool.observation.limitExceeded");
        Assert.False(refused.Success);
        Assert.All(observations, item => Assert.True(item.IsDisposed));
        Assert.All(buffers.SelectMany(item => item), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Contract_IsNonPersistent_Bounded_AndResumeRequiresReacquisition()
    {
        byte[] buffer = Encoding.UTF8.GetBytes(RawMarker);
        EphemeralToolObservation observation = CreateObservation("observation-contract", buffer);
        ToolResult result = Success(new ToolCall("call-contract", "test.observe", "{}"), "observed") with
        {
            EphemeralObservation = observation
        };

        string serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(nameof(ToolResult.EphemeralObservation), serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(RawMarker, serialized, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => new EphemeralToolObservation(
            "too-many-parts",
            Enumerable.Range(0, EphemeralToolObservationLimits.MaxPartsPerObservation + 1)
                .Select(index => (MessagePart)new TextMessagePart(index.ToString()))
                .ToArray()));

        WorkflowCheckpoint checkpoint = new(
            "checkpoint",
            "thread",
            "session",
            "agent",
            1,
            WorkflowCheckpointKind.ToolExecuted,
            DateTimeOffset.UtcNow,
            Metadata: new Dictionary<string, string>
            {
                ["agentkernel.ephemeralObservation.state"] = "runtime_only",
                ["agentkernel.ephemeralObservation.count"] = "1"
            });
        Assert.True(DefaultAgentWorkflowRuntime.HasExpiredEphemeralObservation(checkpoint));
        IReadOnlyList<MultimodalMessage> resumed = DefaultAgentWorkflowRuntime.AddExpiredObservationNotice(
            new[] { UserMessage("resume") });
        MultimodalMessage notice = Assert.Single(resumed, message =>
            message.Name == "ephemeral_tool_observation");
        Assert.Contains("call the relevant tool again", notice.GetPrimaryText(), StringComparison.Ordinal);
        Assert.DoesNotContain(notice.Parts, part => part is ImageMessagePart or BinaryMessagePart);

        Assert.Throws<ArgumentException>(() => new EphemeralToolObservation(
            "file-reference-not-owned",
            new MessagePart[] { new FileReferenceMessagePart("temporary-file") }));

        observation.Dispose();
        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    private static RuntimeFixture CreateFixture(
        ScriptedModelClient model,
        IToolExecutor executor,
        params ToolDefinition[] tools)
    {
        return CreateFixture(model, executor, tools, modelInvocationExecutor: null);
    }

    private static RuntimeFixture CreateFixture(
        ScriptedModelClient model,
        IToolExecutor executor,
        IReadOnlyList<ToolDefinition> tools,
        IModelInvocationExecutor? modelInvocationExecutor)
    {
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStore = new();
        InMemoryApprovalStore approvalStore = new();
        InMemoryToolExecutionAuditStore auditStore = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStore,
            model,
            new EmptySkillRegistry(),
            new StaticToolCatalog(tools),
            executor,
            approvalStore,
            new DefaultMemoryContextPipeline(conversationStore),
            toolExecutionRecorder: auditStore,
            modelInvocationExecutor: modelInvocationExecutor);
        return new RuntimeFixture(
            new DefaultAgentOrchestrator(runtime),
            conversationStore,
            threadStore,
            approvalStore,
            auditStore);
    }

    private static DefaultModelInvocationExecutor CreateRetryExecutor(int maxAttempts)
    {
        return new DefaultModelInvocationExecutor(
            new ModelInvocationPolicy(
                MaxAttempts: maxAttempts,
                InitialRetryDelay: TimeSpan.Zero,
                MaxRetryDelay: TimeSpan.Zero),
            delayAsync: (_, _) => Task.CompletedTask);
    }

    private static AgentProfile CreateAgent()
    {
        return AgentProfile.CreateBasic("agent-observation", "Observation Agent", "Test agent.");
    }

    private static MultimodalMessage UserMessage(string text)
    {
        return MultimodalMessageFactory.Text(MessageRole.User, text);
    }

    private static EphemeralToolObservation CreateObservation(string id, byte[] buffer)
    {
        return new EphemeralToolObservation(id, new MessagePart[]
        {
            new ImageMessagePart("image/png", buffer, "observation")
        });
    }

    private static ToolResult Success(ToolCall call, string output)
    {
        return new ToolResult(call.CallId, call.ToolId, true, output);
    }

    private static Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>> RequestTool(
        string callId,
        string toolId)
    {
        return (_, _) => Task.FromResult(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "tool"),
            new[] { new ToolCall(callId, toolId, "{}") }));
    }

    private static Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>> Complete(string text)
    {
        return (_, _) => Task.FromResult(FinalResponse(text));
    }

    private static ModelCompletionResponse FinalResponse(string text)
    {
        return new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, text),
            Array.Empty<ToolCall>());
    }

    private sealed class ScriptedModelClient : IModelClient
    {
        private readonly Queue<Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>>> _steps;

        public ScriptedModelClient(
            params Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>>[] steps)
        {
            _steps = new Queue<Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>>>(steps);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();
        public List<RequestSnapshot> Snapshots { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Snapshots.Add(new RequestSnapshot(
                request.Messages
                    .SelectMany(message => message.Parts)
                    .OfType<ImageMessagePart>()
                    .Select(image => image.Data.ToArray())
                    .ToArray(),
                request.Checkpoint));
            return _steps.Dequeue()(request, cancellationToken);
        }
    }

    private sealed class DelegateToolExecutor : IToolExecutor
    {
        private readonly Func<ToolCall, ToolResult> _execute;

        public DelegateToolExecutor(Func<ToolCall, ToolResult> execute)
        {
            _execute = execute;
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_execute(toolCall));
        }
    }

    private sealed record RequestSnapshot(
        IReadOnlyList<byte[]> Images,
        WorkflowCheckpoint? Checkpoint);

    private sealed record RuntimeFixture(
        DefaultAgentOrchestrator Orchestrator,
        InMemoryConversationStore ConversationStore,
        InMemoryThreadStateStore ThreadStore,
        InMemoryApprovalStore ApprovalStore,
        InMemoryToolExecutionAuditStore AuditStore);
}
