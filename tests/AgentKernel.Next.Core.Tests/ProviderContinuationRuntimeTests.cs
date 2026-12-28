using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ProviderContinuationRuntimeTests
{
    private const string SessionId = "continuation-runtime-session";
    private const string ThreadId = "continuation-runtime-thread";
    private const string Secret = "opaque-provider-state-not-for-ui";
    private static readonly AgentProfile Agent = AgentProfile.CreateBasic("continuation-agent", "Agent", "Use observed results.");

    [Fact]
    public async Task TypedStreamCompletion_PreservesCanonicalMessageToolsStateAndUsage_WithoutPublishingOpaqueBody()
    {
        ToolCall call = new("call-read", "source.read", "{}");
        ModelCompletionResponse first = Response("canonical-tool-message", "Inspecting the source.", [call], 999);
        ModelCompletionResponse second = Response("canonical-final-message", "Observed source value: 17.", [], 23);
        SequenceClient model = new(first, second);
        CountingTool tool = new();
        InMemoryAgentRuntimeStore store = new();
        InMemoryAgentStreamSink sink = new();
        await using AgentKernel kernel = await BuildAsync(store, model, tool);

        AgentRunResult result = await kernel.RunStreamingAsync(Agent, Request(), sink);

        Assert.True(result.IsCompleted);
        Assert.Equal("canonical-final-message", result.AssistantMessage!.MessageId);
        Assert.Equal("Observed source value: 17.", result.AssistantMessage.GetPrimaryText());
        Assert.Same(second.AssistantMessage!.ProviderContinuation, result.AssistantMessage.ProviderContinuation);
        Assert.Equal(2, model.StreamingCalls);
        Assert.Equal(0, model.NonStreamingCalls);
        Assert.Single(tool.Calls);
        Assert.Equal(call, tool.Calls[0]);
        IReadOnlyList<MultimodalMessage> history = await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
        MultimodalMessage declaration = Assert.Single(history, m => m.MessageId == first.AssistantMessage!.MessageId);
        Assert.Equal(call, Assert.Single(declaration.ToolCalls!));
        Assert.Same(first.AssistantMessage!.ProviderContinuation, declaration.ProviderContinuation);
        Assert.DoesNotContain(history, m => m.GetPrimaryText().Contains("preview-not-canonical", StringComparison.Ordinal));
        MultimodalMessage output = Assert.Single(history, m => m.Role == MessageRole.Tool);
        Assert.Equal(call.CallId, output.ToolCallId);
        Assert.Null(output.ProviderContinuation);
        MultimodalMessage nextInput = Assert.Single(model.Requests[1].Messages, m => m.MessageId == declaration.MessageId);
        Assert.Same(declaration.ProviderContinuation, nextInput.ProviderContinuation);
        ProviderMessageProtocol.Validate(model.Requests[1].Messages);

        IReadOnlyList<ModelInvocationRecord> audit = await ((IModelInvocationAuditStore)store).QueryAsync(new(ThreadId: ThreadId));
        Assert.Equal(2, audit.Count);
        Assert.All(audit, entry =>
        {
            Assert.True(entry.Success);
            Assert.False(entry.WillRetry);
            Assert.Equal(ModelInvocationKind.Streaming, entry.Kind);
            Assert.NotNull(entry.InvocationId);
            Assert.Equal(1, entry.Attempt);
        });
        Assert.Equal(new long?[] { 23, 999 }, audit.Select(a => a.ProviderReportedUsage!.TotalTokens).Order());
        Assert.All(audit, entry => Assert.Equal(11, entry.ProviderReportedUsage!.InputTokens));
        Assert.Contains(sink.Events, e => e.Kind == AgentStreamEventKind.ModelToken && e.Text == "preview-not-canonical");
        Assert.DoesNotContain(sink.Events, e => e.Kind == AgentStreamEventKind.ModelResponseCompleted);
        Assert.All(sink.Events, e => Assert.Null(e.CompletionResponse));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(sink.Events), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(audit), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormatRepair_KeepsOriginalAssistantIdentityAndPrivateState_WithoutToolReplay(bool streaming)
    {
        ModelCompletionResponse invalid = Response("invalid-json-message", "not valid json", [], 10);
        ModelCompletionResponse repaired = Response("repaired-json-message", "{\"status\":\"observed\"}", [], 11);
        SequenceClient model = new(invalid, repaired);
        CountingTool tool = new();
        InMemoryAgentRuntimeStore store = new();
        InMemoryAgentStreamSink sink = new();
        await using AgentKernel kernel = await BuildAsync(store, model, tool);
        AgentRunRequest request = Request() with { Options = new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 1)) };

        AgentRunResult result = streaming
            ? await kernel.RunStreamingAsync(Agent, request, sink)
            : await kernel.RunAsync(Agent, request);

        Assert.True(result.IsCompleted);
        Assert.Equal(2, model.Requests.Count);
        MultimodalMessage repairSource = Assert.Single(model.Requests[1].Messages,
            message => message.MessageId == invalid.AssistantMessage!.MessageId);
        Assert.Equal("not valid json", repairSource.GetPrimaryText());
        Assert.Same(invalid.AssistantMessage!.ProviderContinuation, repairSource.ProviderContinuation);
        Assert.Equal(repaired.AssistantMessage!.MessageId, result.AssistantMessage!.MessageId);
        Assert.Same(repaired.AssistantMessage.ProviderContinuation, result.AssistantMessage.ProviderContinuation);
        Assert.Empty(tool.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        IReadOnlyList<MultimodalMessage> history = await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
        Assert.DoesNotContain(history, m => m.MessageId == invalid.AssistantMessage.MessageId);
        Assert.Contains(history, m => m.MessageId == repaired.AssistantMessage.MessageId);
        Assert.All(sink.Events, e => Assert.Null(e.CompletionResponse));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(sink.Events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TerminalWireSnapshot_WinsOverPreparedSnapshot_ForAuditAndNextObservedAccounting()
    {
        TerminalSnapshotClient model = new();
        InMemoryAgentRuntimeStore store = new();
        await using AgentKernel kernel = await BuildAsync(store, model, new CountingTool());
        AgentRunRequest request = Request() with { Options = new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 1)) };

        AgentRunResult result = await kernel.RunStreamingAsync(Agent, request, new InMemoryAgentStreamSink());

        Assert.True(result.IsCompleted);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal("prepared-S1", model.Requests[0].InputSnapshot!.Revision);
        ModelActiveContextSnapshot active = Assert.IsType<ModelActiveContextSnapshot>(model.Requests[1].ActiveContext);
        Assert.Equal(ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix, active.Basis);
        Assert.Equal("next-S3", active.InputRevision);
        Assert.Equal("actual-wire-S2", active.ObservedBaseline!.InputRevision);
        Assert.Equal(50L, active.ObservedBaseline.InputTokens);
        Assert.Equal(20, active.EstimatedSuffix!.TokenCount);
        Assert.Equal(70L, active.EffectiveInputTokens);
        IReadOnlyList<ModelInvocationRecord> audit = await ((IModelInvocationAuditStore)store).QueryAsync(new(ThreadId: ThreadId));
        ModelInvocationRecord first = Assert.Single(audit, entry => entry.InputSnapshot?.Revision == "actual-wire-S2");
        Assert.Equal(50L, first.ProviderReportedUsage!.InputTokens);
        Assert.Equal(first.InvocationId, active.ObservedBaseline.InvocationId);
        Assert.Equal(first.Attempt, active.ObservedBaseline.InvocationAttempt);
        ModelInvocationRecord second = Assert.Single(audit, entry => entry.InputSnapshot?.Revision == "next-S3");
        Assert.Equal("actual-wire-S2", second.ActiveContext!.ObservedBaseline!.InputRevision);
        Assert.Equal(70L, second.ActiveContext.EffectiveInputTokens);
        Assert.DoesNotContain(audit, entry => entry.InputSnapshot?.Revision == "prepared-S1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateRepair_RemainsTextOnlyAfterAStateFreeInvalidReply_AndRejectsEitherToolCallCollection(
        bool toolCallsOnlyOnAssistant)
    {
        ModelCompletionResponse first = Response("sticky-private-invalid", "invalid first response", [], 10);
        ModelCompletionResponse stateFreeInvalid = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "invalid second response"), []);
        Assert.Null(stateFreeInvalid.AssistantMessage!.ProviderContinuation);
        Assert.Null(stateFreeInvalid.AssistantMessage.ToolCalls);
        ToolCall forbidden = new("forbidden-sticky-repair", "source.read", "{}");
        ModelCompletionResponse toolReply = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "",
                toolCalls: toolCallsOnlyOnAssistant ? [forbidden] : null),
            toolCallsOnlyOnAssistant ? [] : [forbidden]);
        SequenceClient model = new(first, stateFreeInvalid, toolReply);
        CountingTool tool = new();
        InMemoryAgentRuntimeStore store = new();
        await using AgentKernel kernel = await BuildAsync(store, model, tool);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => kernel.RunAsync(Agent,
            Request() with { Options = new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 2)) }));

        Assert.Contains("response-format-only repair", failure.Message, StringComparison.Ordinal);
        Assert.Equal(3, model.Requests.Count);
        Assert.NotEmpty(model.Requests[0].AvailableTools);
        Assert.Empty(model.Requests[1].AvailableTools);
        Assert.Empty(model.Requests[2].AvailableTools);
        Assert.Empty(tool.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        Assert.Empty(await kernel.ApprovalStore.QueryAsync(new(SessionId, ThreadId, Agent.AgentId)));
        Assert.DoesNotContain(await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100),
            message => message.Role is MessageRole.Assistant or MessageRole.Tool);
    }

    [Fact]
    public async Task LegacyDeltaOnlyStream_RemainsUsable_WithoutInventingPrivateStateOrUsage()
    {
        InMemoryAgentRuntimeStore store = new();
        InMemoryAgentStreamSink sink = new();
        await using AgentKernel kernel = await BuildAsync(store, new LegacyClient(), new CountingTool());

        AgentRunResult result = await kernel.RunStreamingAsync(Agent, Request(), sink);

        Assert.True(result.IsCompleted);
        Assert.Equal("legacy visible text", result.AssistantMessage!.GetPrimaryText());
        Assert.Null(result.AssistantMessage.ProviderContinuation);
        ModelInvocationRecord audit = Assert.Single(await ((IModelInvocationAuditStore)store).QueryAsync(new(ThreadId: ThreadId)));
        Assert.Null(audit.ProviderReportedUsage);
        Assert.Contains(sink.Events, e => e.Kind == AgentStreamEventKind.ModelToken && e.Text == "legacy visible text");
    }

    [Fact]
    public void WindowSelection_KeepsPrivateStateWithWholeAssistantToolUnit_AndNeverRestoresExcludedUnit()
    {
        ToolCall[] calls = [new("call-a", "source.read", "{}"), new("call-b", "source.read", "{}")];
        MultimodalMessage assistant = Response("batch-message", "Inspect both sources.", calls, 1).AssistantMessage!;
        MultimodalMessage[] group = [assistant, ToolOutput(calls[0]), ToolOutput(calls[1])];
        ProtocolHistorySelection keep = ProviderMessageProtocol.SelectConversationHistory(group, 1);

        Assert.Equal(3, keep.Messages.Count);
        Assert.True(keep.ExceedsTargetMessageCount);
        Assert.Same(assistant.ProviderContinuation, keep.Messages[0].ProviderContinuation);
        Assert.Equal(calls.Select(c => c.CallId), keep.Messages.Skip(1).Select(m => m.ToolCallId));
        ProviderMessageProtocol.Validate(keep.Messages);

        MultimodalMessage[] complete = [.. group,
            MultimodalMessageFactory.Text(MessageRole.User, "New unrelated question."),
            MultimodalMessageFactory.Text(MessageRole.Assistant, "New answer.")];
        ProtocolHistorySelection drop = ProviderMessageProtocol.SelectConversationHistory(complete, 2);
        Assert.Equal(2, drop.Messages.Count);
        Assert.DoesNotContain(drop.Messages, m => m.MessageId == assistant.MessageId || m.ProviderContinuation is not null);
        Assert.Same(assistant.ProviderContinuation, group[0].ProviderContinuation);
        ProviderMessageProtocol.Validate(drop.Messages);
    }

    [Fact]
    public void GoalAssessment_RequestUsesVisibleCandidateOnly_NotMainHistoryOrPrivateProviderContinuation()
    {
        MultimodalMessage candidate = Response("candidate-with-state", "Candidate visible text.", [], 1).AssistantMessage!;
        SessionDescriptor session = new(SessionId, Agent.AgentId, DateTimeOffset.UnixEpoch);
        ConversationThread thread = new(ThreadId, SessionId, Agent.AgentId, ConversationThreadStatus.Active,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        ModelCompletionRequest template = new(session, thread, Agent, null, [candidate], new([candidate], [], [candidate]), [], [], 0);
        GoalContinuityContext context = new("execution", "goal-anchor", "goal-source", "v1", "control-source", "v1",
            "Observe the requested fact.", []);

        ModelCompletionRequest assessment = GoalContinuityModelAssessor.CreateRequest(template, context, candidate, [], 1);

        Assert.Equal(2, assessment.Messages.Count);
        Assert.Empty(assessment.AvailableTools);
        Assert.All(assessment.Messages, m => Assert.Null(m.ProviderContinuation));
        Assert.DoesNotContain(assessment.Messages, m => m.MessageId == candidate.MessageId);
        Assert.Contains("Candidate visible text.", assessment.Messages[1].GetPrimaryText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(assessment), StringComparison.Ordinal);
        Assert.Same(candidate, template.Messages[0]);
    }

    private static AgentRunRequest Request() => new(SessionId,
        MultimodalMessageFactory.Text(MessageRole.User, "Observe the source and report its actual value."), ThreadId);

    private static Task<AgentKernel> BuildAsync(InMemoryAgentRuntimeStore store, IModelClient model, CountingTool tool) =>
        AgentKernelBuilder.Create().WithRuntimeStore(store).WithModelClient(model).WithToolExecutor(tool)
            .WithToolCatalog(new StaticToolCatalog([new ToolDefinition("source.read", "Read", "Read an isolated source.", ToolRiskLevel.Low)]))
            .BuildAsync();

    private static ModelCompletionResponse Response(string id, string text, IReadOnlyList<ToolCall> calls, long total)
    {
        MultimodalMessage message = MultimodalMessageFactory.Text(MessageRole.Assistant, text, toolCalls: calls) with { MessageId = id };
        message = message with
        {
            ProviderContinuation = new("isolated-provider-output-v1", "isolated-configuration", SessionId, ThreadId, id,
                "isolated-canonical-fingerprint", "{\"opaque\":\"" + Secret + "\"}", "provider-response-" + id)
        };
        return new(message, calls, calls.Count == 0 ? "stop" : "tool_calls")
        {
            ProviderReportedUsage = new(InputTokens: 11, CachedInputTokens: 2, OutputTokens: 7, ReasoningTokens: 3, TotalTokens: total)
        };
    }

    private static MultimodalMessage ToolOutput(ToolCall call) =>
        MultimodalMessageFactory.Text(MessageRole.Tool, "observed", call.ToolId, toolCallId: call.CallId);

    private sealed class SequenceClient(params ModelCompletionResponse[] responses) : IStreamingModelClient
    {
        private int _next;
        public List<ModelCompletionRequest> Requests { get; } = [];
        public int StreamingCalls { get; private set; }
        public int NonStreamingCalls { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            Requests.Add(request);
            return Task.FromResult(responses[_next++]);
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            Requests.Add(request);
            ModelCompletionResponse response = responses[_next++];
            cancellationToken.ThrowIfCancellationRequested();
            yield return Event(AgentStreamEventKind.ModelToken, "preview-not-canonical");
            await Task.Yield();
            yield return Event(AgentStreamEventKind.ModelResponseCompleted, Secret) with { CompletionResponse = response };
        }
    }

    private sealed class LegacyClient : IStreamingModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy streaming path must be used.");

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return Event(AgentStreamEventKind.ModelToken, "legacy visible text");
            await Task.Yield();
            yield return Event(AgentStreamEventKind.Diagnostic, "done") with
            {
                Metadata = new Dictionary<string, string> { [AgentStreamMetadataKeys.FinishReason] = "stop" }
            };
        }
    }

    private sealed class TerminalSnapshotClient : IStreamingModelClient, IModelInputSnapshotProvider
    {
        public List<ModelCompletionRequest> Requests { get; } = [];
        private static readonly ModelInputComponentSnapshot Actual = new("original", ModelInputComponentKind.Message, "actual-wire-component");

        public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request) => Requests.Count == 0
            ? Snapshot("prepared-S1", [new("original", ModelInputComponentKind.Message, "prepared-component")])
            : Snapshot("next-S3", [Actual, Suffix("candidate"), Suffix("repair-instruction")]);

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This regression must exercise the typed streaming completion.");

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            bool first = Requests.Count == 1;
            ModelCompletionResponse response = Response(first ? "snapshot-invalid" : "snapshot-repaired",
                first ? "not json" : "{\"observed\":true}", [], 71) with
            {
                InputSnapshot = first ? Snapshot("actual-wire-S2", [Actual]) : CreateInputSnapshot(request),
                ProviderReportedUsage = new(InputTokens: first ? 50 : 70, OutputTokens: 1, TotalTokens: first ? 51 : 71)
            };
            await Task.Yield();
            yield return Event(AgentStreamEventKind.ModelResponseCompleted, "completed") with { CompletionResponse = response };
        }

        private static ModelInputSnapshot Snapshot(string revision, IReadOnlyList<ModelInputComponentSnapshot> components) =>
            new("snapshot-provider", "snapshot-model", "snapshot-projection-v1", revision, components,
                new ModelInputTokenEstimate(100, "isolated-test-estimator"))
            { ProviderConfigurationFingerprint = "snapshot-configuration" };

        private static ModelInputComponentSnapshot Suffix(string id) =>
            new(id, ModelInputComponentKind.Message, id, new ModelInputTokenEstimate(10, "isolated-test-estimator"))
            { EstimateRole = ModelInputComponentEstimateRole.AppendMarginal };
    }

    private static AgentStreamEvent Event(AgentStreamEventKind kind, string text) =>
        new(Guid.NewGuid().ToString("N"), kind, DateTimeOffset.UtcNow, SessionId, ThreadId, Agent.AgentId, text);

    private sealed class CountingTool : IToolExecutor
    {
        public List<ToolCall> Calls { get; } = [];
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add(call);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "17"));
        }
    }
}
