using System.Net;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed class ResponsesRuntimeIntegrationTests
{
    private const string SessionId = "responses-integration-session";
    private const string ThreadId = "responses-integration-thread";
    private const string PrivateReasoning = "opaque-encrypted-reasoning-only-for-provider-replay";
    private const string CallA = "call-adjust";
    private const string CallB = "call-read";

    [Theory]
    [InlineData(ApprovalDecisionKind.Rejected, false)]
    [InlineData(ApprovalDecisionKind.Rejected, true)]
    [InlineData(ApprovalDecisionKind.Approved, false)]
    [InlineData(ApprovalDecisionKind.Approved, true)]
    public async Task ActualResponsesProvider_ApprovalBatchRetainsPrivateOutputAndOriginalKernelAuthorities(
        ApprovalDecisionKind decision, bool streaming)
    {
        CapturingResponsesHandler handler = new();
        using HttpClient http = new(handler);
        OpenAiResponsesModelClient provider = new(new(new Uri("https://isolated.invalid/v1/responses"),
            "gpt-6.1-sol", "isolated-noncredential", ReasoningEffort: "medium"), http);
        InMemoryAgentRuntimeStore store = new();
        RecordingTool executor = new();
        InMemoryAgentStreamSink sink = new();
        AgentProfile agent = AgentProfile.CreateBasic("responses-agent", "Responses agent", "Respect approval decisions.");
        await using AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithRuntimeStore(store).WithModelClient(provider).WithToolExecutor(executor)
            .WithToolCatalog(new StaticToolCatalog([
                new ToolDefinition("records.adjust", "Adjust", "Approval-required adjustment.", ToolRiskLevel.High, RequiresConfirmation: true),
                new ToolDefinition("source.read", "Read", "Read an isolated source.", ToolRiskLevel.Low)]))
            .BuildAsync();
        AgentRunRequest request = new(SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "Consider the adjustment and inspect the source."), ThreadId);

        AgentRunResult pending = streaming
            ? await kernel.RunStreamingAsync(agent, request, sink)
            : await kernel.RunAsync(agent, request);

        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        Assert.Equal(CallA, approval.ToolCall!.CallId);
        Assert.Single(handler.Bodies);
        Assert.Empty(executor.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        MultimodalMessage declaration = Assert.Single(await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100),
            m => m.ToolCalls?.Count == 2);
        Assert.NotNull(declaration.ProviderContinuation);
        string privateOutput = declaration.ProviderContinuation.PayloadJson;
        Assert.Contains(PrivateReasoning, privateOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateReasoning, declaration.GetPrimaryText(), StringComparison.Ordinal);

        ApprovalResumeRequest resume = new(SessionId, ThreadId, approval.ApprovalId, decision);
        AgentRunResult result = streaming
            ? await kernel.ResumeApprovalStreamingAsync(agent, resume, sink)
            : await kernel.ResumeApprovalAsync(agent, resume);

        Assert.True(result.IsCompleted);
        Assert.Equal("The permitted observations are available.", result.AssistantMessage!.GetPrimaryText());
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(decision == ApprovalDecisionKind.Rejected ? new[] { CallB } : new[] { CallA, CallB },
            executor.Calls.Select(call => call.CallId));
        IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)store)
            .QueryToolExecutionStatesAsync(new(ThreadId: ThreadId));
        Assert.Equal(decision == ApprovalDecisionKind.Rejected ? 1 : 2, effects.Count);
        Assert.All(effects, effect => Assert.Equal(ToolExecutionLifecycleState.Terminal, effect.Lifecycle));
        IReadOnlyList<MultimodalMessage> raw = await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
        Assert.Equal(decision == ApprovalDecisionKind.Rejected ? new[] { CallB } : new[] { CallA, CallB },
            raw.Where(m => m.Role == MessageRole.Tool).Select(m => m.ToolCallId));
        Assert.Equal(privateOutput, raw.Single(m => m.MessageId == declaration.MessageId).ProviderContinuation!.PayloadJson);
        if (decision == ApprovalDecisionKind.Rejected)
        {
            Assert.DoesNotContain(effects, effect => effect.Preparation.CallId == CallA);
            Assert.Null(await kernel.GetApprovalContinuationAsync(approval.ApprovalId));
            Assert.DoesNotContain(raw, m => m.Role == MessageRole.Tool && m.ToolCallId == CallA);
        }
        else
        {
            Assert.Equal(ApprovalContinuationState.Applied,
                (await kernel.GetApprovalContinuationAsync(approval.ApprovalId))!.State);
            Assert.NotNull(effects.Single(effect => effect.Preparation.CallId == CallA).Preparation.ApprovalClaim);
        }

        using JsonDocument sent = JsonDocument.Parse(handler.Bodies[1]);
        Assert.False(sent.RootElement.GetProperty("store").GetBoolean());
        Assert.False(sent.RootElement.TryGetProperty("previous_response_id", out _));
        JsonElement[] input = sent.RootElement.GetProperty("input").EnumerateArray().ToArray();
        int a = Array.FindIndex(input, item => IsCall(item, "function_call", CallA));
        Assert.True(a >= 0);
        Assert.True(IsCall(input[a + 1], "function_call", CallB));
        Assert.True(IsCall(input[a + 2], "function_call_output", CallA));
        Assert.True(IsCall(input[a + 3], "function_call_output", CallB));
        Assert.Equal(2, input.Count(item => HasType(item, "function_call_output")));
        Assert.Equal("records_adjust", input[a].GetProperty("name").GetString());
        Assert.Equal("source_read", input[a + 1].GetProperty("name").GetString());
        JsonElement reasoning = Assert.Single(input, item => HasType(item, "reasoning"));
        Assert.Equal(PrivateReasoning, reasoning.GetProperty("encrypted_content").GetString());
        JsonElement replayedMessage = Assert.Single(input, item =>
            HasType(item, "message") && item.TryGetProperty("id", out JsonElement id) && id.GetString() == "msg-preparing");
        Assert.Equal("commentary", replayedMessage.GetProperty("phase").GetString());
        Assert.DoesNotContain(input.Skip(a + 4), item =>
            item.TryGetProperty("role", out JsonElement role) && role.GetString() == "assistant");
        Assert.DoesNotContain(sink.Events, e => e.Kind == AgentStreamEventKind.ModelResponseCompleted);
        Assert.All(sink.Events, e => Assert.Null(e.CompletionResponse));
        Assert.DoesNotContain(PrivateReasoning, JsonSerializer.Serialize(sink.Events), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateReasoning, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        IReadOnlyList<ModelInvocationRecord> audit = await ((IModelInvocationAuditStore)store).QueryAsync(new(ThreadId: ThreadId));
        Assert.Equal(2, audit.Count);
        Assert.All(audit, record => Assert.NotNull(record.ProviderReportedUsage));
        Assert.DoesNotContain(PrivateReasoning, JsonSerializer.Serialize(audit), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file", ApprovalDecisionKind.Rejected)]
    [InlineData("file", ApprovalDecisionKind.Approved)]
    [InlineData("sqlite", ApprovalDecisionKind.Rejected)]
    [InlineData("sqlite", ApprovalDecisionKind.Approved)]
    public async Task FreshKernelAndProvider_AfterApprovalReopen_ReplayPersistedBundleWithoutChangingAuthority(
        string backend, ApprovalDecisionKind decision)
    {
        string root = Path.Combine(Path.GetTempPath(), "responses-runtime-reopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using CapturingResponsesHandler handler = new();
        AgentProfile agent = AgentProfile.CreateBasic("responses-agent", "Responses agent", "Respect approval decisions.");
        try
        {
            string approvalId;
            string messageId;
            ModelProviderContinuation original;
            using (HttpClient firstHttp = new(handler, disposeHandler: false))
            using (OpenAiResponsesModelClient firstProvider = CreateProvider(firstHttp))
            await using (AgentKernel first = await OpenKernelAsync(OpenStore(), firstProvider, new RecordingTool()))
            {
                AgentRunResult pending = await first.RunStreamingAsync(agent,
                    new AgentRunRequest(SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Consider the adjustment and inspect the source."), ThreadId),
                    new InMemoryAgentStreamSink());
                approvalId = Assert.IsType<ApprovalRequest>(pending.PendingApproval).ApprovalId;
                MultimodalMessage message = Assert.Single(await first.ConversationStore.GetMessagesAsync(ThreadId, 100),
                    m => m.ToolCalls?.Count == 2);
                messageId = message.MessageId;
                original = Assert.IsType<ModelProviderContinuation>(message.ProviderContinuation);
                Assert.Contains(PrivateReasoning, original.PayloadJson, StringComparison.Ordinal);
                Assert.Single(handler.Bodies);
            }

            // New physical store object, provider and Kernel; only the isolated fake
            // server and durable files survive the approval suspension.
            IAgentRuntimeStore reopenedStore = OpenStore();
            RecordingTool resumedExecutor = new();
            using HttpClient reopenedHttp = new(handler, disposeHandler: false);
            using OpenAiResponsesModelClient reopenedProvider = CreateProvider(reopenedHttp);
            await using AgentKernel reopened = await OpenKernelAsync(reopenedStore, reopenedProvider, resumedExecutor);
            ApprovalRequest restoredApproval = Assert.IsType<ApprovalRequest>(await reopened.ApprovalStore.GetAsync(approvalId));
            MultimodalMessage restored = Assert.Single(await reopened.ConversationStore.GetMessagesAsync(ThreadId, 100),
                m => m.MessageId == messageId);
            ModelProviderContinuation state = Assert.IsType<ModelProviderContinuation>(restored.ProviderContinuation);
            Assert.NotSame(original, state);
            Assert.Equal(original.PayloadJson, state.PayloadJson);
            Assert.Equal(original.CanonicalMessageFingerprint, state.CanonicalMessageFingerprint);
            Assert.Equal(original.ProviderConfigurationFingerprint, state.ProviderConfigurationFingerprint);
            Assert.Empty(resumedExecutor.Calls);
            Assert.Null(await reopened.GetApprovalContinuationAsync(approvalId));

            AgentRunResult result = await reopened.ResumeApprovalAsync(agent,
                new ApprovalResumeRequest(SessionId, ThreadId, restoredApproval.ApprovalId, decision));

            Assert.True(result.IsCompleted);
            Assert.Equal(2, handler.Bodies.Count);
            string[] expected = decision == ApprovalDecisionKind.Rejected ? [CallB] : [CallA, CallB];
            Assert.Equal(expected, resumedExecutor.Calls.Select(c => c.CallId));
            IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)reopenedStore)
                .QueryToolExecutionStatesAsync(new(ThreadId: ThreadId));
            Assert.Equal(expected.Order(), effects.Select(e => e.Preparation.CallId).Order());
            Assert.All(effects, e => Assert.Equal(ToolExecutionLifecycleState.Terminal, e.Lifecycle));
            IReadOnlyList<MultimodalMessage> raw = await reopened.ConversationStore.GetMessagesAsync(ThreadId, 100);
            Assert.Equal(expected, raw.Where(m => m.Role == MessageRole.Tool).Select(m => m.ToolCallId));
            Assert.Equal(original.PayloadJson, raw.Single(m => m.MessageId == messageId).ProviderContinuation!.PayloadJson);
            if (decision == ApprovalDecisionKind.Rejected)
            {
                Assert.Null(await reopened.GetApprovalContinuationAsync(approvalId));
                Assert.DoesNotContain(effects, e => e.Preparation.CallId == CallA);
            }
            else
            {
                Assert.Equal(ApprovalContinuationState.Applied, (await reopened.GetApprovalContinuationAsync(approvalId))!.State);
                Assert.NotNull(effects.Single(e => e.Preparation.CallId == CallA).Preparation.ApprovalClaim);
            }

            using JsonDocument wire = JsonDocument.Parse(handler.Bodies[1]);
            JsonElement[] input = wire.RootElement.GetProperty("input").EnumerateArray().ToArray();
            Assert.Equal(PrivateReasoning, Assert.Single(input, i => HasType(i, "reasoning")).GetProperty("encrypted_content").GetString());
            int a = Array.FindIndex(input, i => IsCall(i, "function_call", CallA));
            Assert.True(a >= 0);
            Assert.True(IsCall(input[a + 1], "function_call", CallB));
            Assert.True(IsCall(input[a + 2], "function_call_output", CallA));
            Assert.True(IsCall(input[a + 3], "function_call_output", CallB));
            Assert.Equal(2, input.Count(i => HasType(i, "function_call_output")));
            Assert.DoesNotContain(PrivateReasoning, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }

        IAgentRuntimeStore OpenStore() => backend == "sqlite"
            ? new SqliteAgentStore(Path.Combine(root, "runtime.db"))
            : new FileSystemAgentStore(Path.Combine(root, "files"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateFormatRepair_TwoAttemptsPreserveBundles_AndNextUserTurnDoesNotRequireTemporaryRepairHistory(bool streaming)
    {
        using RepairResponsesHandler handler = new(returnToolDuringRepair: false);
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient provider = CreateProvider(http);
        InMemoryAgentRuntimeStore store = new();
        RecordingTool executor = new();
        InMemoryAgentStreamSink sink = new();
        AgentProfile agent = AgentProfile.CreateBasic("responses-agent", "Responses agent", "Return the requested format.");
        await using AgentKernel kernel = await OpenKernelAsync(store, provider, executor);
        AgentRunRequest firstRequest = new(SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "Return an object containing the observed status."), ThreadId,
            Options: new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 2)));

        AgentRunResult repaired = streaming
            ? await kernel.RunStreamingAsync(agent, firstRequest, sink)
            : await kernel.RunAsync(agent, firstRequest);

        Assert.True(repaired.IsCompleted);
        Assert.Equal("{\"status\":\"observed\"}", repaired.AssistantMessage!.GetPrimaryText());
        Assert.Equal(3, handler.Bodies.Count);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            using JsonDocument repairWire = JsonDocument.Parse(handler.Bodies[attempt]);
            AssertNoRepairTools(repairWire.RootElement);
            JsonElement[] input = repairWire.RootElement.GetProperty("input").EnumerateArray().ToArray();
            JsonElement reason = Assert.Single(input, item => HasId(item, "rs-repair-" + attempt));
            Assert.Equal("private-repair-state-" + attempt, reason.GetProperty("encrypted_content").GetString());
            JsonElement message = Assert.Single(input, item => HasId(item, "msg-repair-" + attempt));
            Assert.Equal("commentary", message.GetProperty("phase").GetString());
            Assert.Equal(attempt == 1 ? "invalid-json-first" : "invalid-json-second",
                message.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.DoesNotContain(input, item => HasType(item, "function_call_output") || HasType(item, "function_call"));
        }
        IReadOnlyList<MultimodalMessage> afterRepair = await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
        MultimodalMessage persisted = Assert.Single(afterRepair, m => m.Role == MessageRole.Assistant);
        Assert.Equal(repaired.AssistantMessage.MessageId, persisted.MessageId);
        Assert.DoesNotContain(afterRepair, m => m.GetPrimaryText().Contains("invalid-json-", StringComparison.Ordinal));
        Assert.Contains("private-repair-state-3", persisted.ProviderContinuation!.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-repair-state-1", persisted.ProviderContinuation.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-repair-state-2", persisted.ProviderContinuation.PayloadJson, StringComparison.Ordinal);

        AgentRunRequest followup = new(SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "Summarize the observed status."), ThreadId);
        AgentRunResult next = streaming
            ? await kernel.RunStreamingAsync(agent, followup, sink)
            : await kernel.RunAsync(agent, followup);

        Assert.True(next.IsCompleted);
        Assert.Equal(4, handler.Bodies.Count);
        using JsonDocument nextWire = JsonDocument.Parse(handler.Bodies[3]);
        JsonElement[] nextInput = nextWire.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("private-repair-state-3", Assert.Single(nextInput, item => HasId(item, "rs-repair-3"))
            .GetProperty("encrypted_content").GetString());
        Assert.Equal("final_answer", Assert.Single(nextInput, item => HasId(item, "msg-repair-3"))
            .GetProperty("phase").GetString());
        Assert.DoesNotContain(nextInput, item => HasId(item, "rs-repair-1") || HasId(item, "rs-repair-2") ||
            HasId(item, "msg-repair-1") || HasId(item, "msg-repair-2") || HasType(item, "function_call_output"));
        Assert.DoesNotContain("invalid-json-", handler.Bodies[3], StringComparison.Ordinal);
        Assert.Empty(executor.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        Assert.DoesNotContain("private-repair-state-", JsonSerializer.Serialize(sink.Events), StringComparison.Ordinal);
        Assert.All(sink.Events, e => Assert.Null(e.CompletionResponse));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateFormatRepair_FunctionCallResponseIsRejectedBeforeAnyToolAuthority(bool streaming)
    {
        using RepairResponsesHandler handler = new(returnToolDuringRepair: true);
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient provider = CreateProvider(http);
        InMemoryAgentRuntimeStore store = new();
        RecordingTool executor = new();
        AgentProfile agent = AgentProfile.CreateBasic("responses-agent", "Responses agent", "Return an object.");
        await using AgentKernel kernel = await OpenKernelAsync(store, provider, executor);
        AgentRunRequest request = new(SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Return the observed status."),
            ThreadId, Options: new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 2)));

        await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            if (streaming) await kernel.RunStreamingAsync(agent, request, new InMemoryAgentStreamSink());
            else await kernel.RunAsync(agent, request);
        });

        Assert.Equal(2, handler.Bodies.Count);
        using JsonDocument repairWire = JsonDocument.Parse(handler.Bodies[1]);
        AssertNoRepairTools(repairWire.RootElement);
        Assert.Empty(executor.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        Assert.Empty(await kernel.ApprovalStore.QueryAsync(new(SessionId, ThreadId, agent.AgentId)));
        IReadOnlyList<MultimodalMessage> raw = await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
        Assert.DoesNotContain(raw, m => m.Role is MessageRole.Assistant or MessageRole.Tool);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredOutputWithCommentaryAndToolCalls_FailsClosedBeforeAnyToolAuthority(bool streaming)
    {
        using CapturingResponsesHandler handler = new();
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient provider = CreateProvider(http);
        InMemoryAgentRuntimeStore store = new();
        RecordingTool executor = new();
        InMemoryAgentStreamSink sink = new();
        AgentProfile agent = AgentProfile.CreateBasic("responses-agent", "Responses agent", "Return the requested JSON.");
        await using AgentKernel kernel = await OpenKernelAsync(store, provider, executor);
        AgentRunRequest request = new(SessionId,
            MultimodalMessageFactory.Text(MessageRole.User, "Return the observed status as JSON."), ThreadId,
            Options: new(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 2)));

        // Commentary prose plus tool calls is not declared supported under a JSON
        // final-output contract. Repair cannot fabricate outputs for an unexecuted batch.
        ModelMessageStructureException failure = await Assert.ThrowsAsync<ModelMessageStructureException>(async () =>
        {
            if (streaming) await kernel.RunStreamingAsync(agent, request, sink);
            else await kernel.RunAsync(agent, request);
        });

        Assert.Equal(ModelMessageStructureFailureKind.IncompleteToolGroup, failure.Issue.FailureKind);
        Assert.Single(handler.Bodies);
        Assert.Empty(executor.Calls);
        Assert.Empty(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(new(ThreadId: ThreadId)));
        Assert.Empty(await kernel.ApprovalStore.QueryAsync(new(SessionId, ThreadId, agent.AgentId)));
        Assert.DoesNotContain(await kernel.ConversationStore.GetMessagesAsync(ThreadId, 100),
            message => message.Role is MessageRole.Assistant or MessageRole.Tool);
        Assert.DoesNotContain(PrivateReasoning, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateReasoning, JsonSerializer.Serialize(sink.Events), StringComparison.Ordinal);
    }

    private static void AssertNoRepairTools(JsonElement request)
    {
        if (request.TryGetProperty("tools", out JsonElement tools)) Assert.Empty(tools.EnumerateArray());
    }

    private static bool HasId(JsonElement item, string id) =>
        item.TryGetProperty("id", out JsonElement value) && value.GetString() == id;

    private static OpenAiResponsesModelClient CreateProvider(HttpClient http) => new(
        new(new Uri("https://isolated.invalid/v1/responses"), "gpt-6.1-sol", "isolated-noncredential", ReasoningEffort: "medium"), http);

    private static Task<AgentKernel> OpenKernelAsync(IAgentRuntimeStore store, IModelClient model, RecordingTool executor) =>
        AgentKernelBuilder.Create().WithRuntimeStore(store).WithModelClient(model).WithToolExecutor(executor)
            .WithToolCatalog(new StaticToolCatalog([
                new ToolDefinition("records.adjust", "Adjust", "Approval-required adjustment.", ToolRiskLevel.High, RequiresConfirmation: true),
                new ToolDefinition("source.read", "Read", "Read an isolated source.", ToolRiskLevel.Low)]))
            .BuildAsync();

    private static bool HasType(JsonElement item, string type) =>
        item.TryGetProperty("type", out JsonElement value) && value.GetString() == type;

    private static bool IsCall(JsonElement item, string type, string callId) =>
        HasType(item, type) && item.TryGetProperty("call_id", out JsonElement value) && value.GetString() == callId;

    /// <summary>Only the transport is replaced. The actual Responses parser/serializer and Kernel execute.</summary>
    private sealed class CapturingResponsesHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            Assert.InRange(Bodies.Count, 1, 2);
            Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
            using JsonDocument document = JsonDocument.Parse(body);
            bool streaming = document.RootElement.TryGetProperty("stream", out JsonElement stream) && stream.GetBoolean();
            object[] output = Bodies.Count == 1
                ? [new { type = "reasoning", id = "rs-before-tools", summary = Array.Empty<object>(), encrypted_content = PrivateReasoning },
                    Message("msg-preparing", "Preparing the ordered operations.", "commentary"),
                    new { type = "function_call", id = "fc-adjust", call_id = CallA, name = "records_adjust", arguments = "{}", status = "completed" },
                    new { type = "function_call", id = "fc-read", call_id = CallB, name = "source_read", arguments = "{}", status = "completed" }]
                : [Message("msg-final", "The permitted observations are available.", "final_answer")];
            object response = new
            {
                id = "resp-" + Bodies.Count, status = "completed", output,
                usage = new { input_tokens = 31, output_tokens = 9, total_tokens = 40,
                    input_tokens_details = new { cached_tokens = 4 }, output_tokens_details = new { reasoning_tokens = 3 } }
            };
            string responseJson = JsonSerializer.Serialize(response);
            if (!streaming)
                return new(HttpStatusCode.OK) { Content = new StringContent(responseJson, Encoding.UTF8, "application/json") };
            string preview = JsonSerializer.Serialize(new
            {
                type = "response.output_text.delta", item_id = Bodies.Count == 1 ? "msg-preparing" : "msg-final",
                output_index = Bodies.Count == 1 ? 1 : 0, content_index = 0,
                delta = Bodies.Count == 1 ? "Preparing the ordered operations." : "The permitted observations are available."
            });
            string completed = JsonSerializer.Serialize(new { type = "response.completed", response });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("event: response.output_text.delta\ndata: " + preview +
                    "\n\nevent: response.completed\ndata: " + completed + "\n\n", Encoding.UTF8, "text/event-stream")
            };
        }

        private static object Message(string id, string text, string phase) => new
        {
            type = "message", id, role = "assistant", status = "completed", phase,
            content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
        };
    }

    private sealed class RepairResponsesHandler(bool returnToolDuringRepair) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            int ordinal = Bodies.Count;
            Assert.InRange(ordinal, 1, returnToolDuringRepair ? 2 : 4);
            using JsonDocument sent = JsonDocument.Parse(body);
            bool streaming = sent.RootElement.TryGetProperty("stream", out JsonElement stream) && stream.GetBoolean();
            string text = ordinal switch
            {
                1 => "invalid-json-first",
                2 => "invalid-json-second",
                3 => "{\"status\":\"observed\"}",
                _ => "The observed status is retained."
            };
            object[] output = returnToolDuringRepair && ordinal == 2
                ? [new { type = "function_call", id = "fc-forbidden-repair", call_id = "call-forbidden-repair",
                    name = "source_read", arguments = "{}", status = "completed" }]
                : [new { type = "reasoning", id = "rs-repair-" + ordinal, summary = Array.Empty<object>(),
                        encrypted_content = "private-repair-state-" + ordinal },
                    new { type = "message", id = "msg-repair-" + ordinal, role = "assistant", status = "completed",
                        phase = ordinal <= 2 ? "commentary" : "final_answer",
                        content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } } }];
            object response = new
            {
                id = "resp-repair-" + ordinal, status = "completed", output,
                usage = new { input_tokens = 20, output_tokens = 5, total_tokens = 25 }
            };
            string responseJson = JsonSerializer.Serialize(response);
            return new(HttpStatusCode.OK)
            {
                Content = streaming
                    ? new StringContent("event: response.completed\ndata: " +
                        JsonSerializer.Serialize(new { type = "response.completed", response }) + "\n\n",
                        Encoding.UTF8, "text/event-stream")
                    : new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class RecordingTool : IToolExecutor
    {
        public List<ToolCall> Calls { get; } = [];
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add(call);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true,
                call.ToolId == "source.read" ? "Source value: 17." : "Adjustment observed."));
        }
    }
}
