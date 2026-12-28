using System.Net;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentDecisionProviderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatCompletions_StrictDecisionRequest_RejectsMissingProviderCallIdentity(bool blankId)
    {
        string body = ChatProposal(DecisionProtocolFixture.Envelope());
        body = blankId ? body.Replace("\"id\":\"proposal-call\"", "\"id\":\" \"", StringComparison.Ordinal)
            : body.Replace("\"id\":\"proposal-call\",", "", StringComparison.Ordinal);
        using CapturingDecisionHandler handler = new(body);
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        ModelCompletionRequest request = DecisionProtocolFixture.ModelRequest(decision, DecisionProtocolFixture.Record(decision))
            with { RequireProviderToolCallIds = true };
        await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(request));
        Assert.Single(handler.Bodies);
    }

    [Theory]
    [InlineData("duplicate-tool-calls")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-function")]
    [InlineData("duplicate-name")]
    [InlineData("duplicate-arguments")]
    [InlineData("duplicate-role")]
    [InlineData("duplicate-finish-reason")]
    [InlineData("tool-calls-and-legacy")]
    [InlineData("wrong-role")]
    [InlineData("wrong-call-type")]
    [InlineData("non-string-arguments")]
    public async Task ChatCompletions_StrictDecisionRequest_RejectsAmbiguousOrMalformedJson(string defect)
    {
        string envelope = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"));
        string body = ChatProposal(envelope);
        body = defect switch
        {
            "duplicate-tool-calls" => body.Replace("\"tool_calls\":",
                "\"tool_calls\":[{\"id\":\"hidden-effect\",\"type\":\"function\",\"function\":{\"name\":\"effect_write\",\"arguments\":\"{}\"}}],\"tool_calls\":", StringComparison.Ordinal),
            "duplicate-id" => body.Replace("\"id\":\"proposal-call\"", "\"id\":\"hidden-call\",\"id\":\"proposal-call\"", StringComparison.Ordinal),
            "duplicate-function" => body.Replace("\"function\":",
                "\"function\":{\"name\":\"effect_write\",\"arguments\":\"{}\"},\"function\":", StringComparison.Ordinal),
            "duplicate-name" => body.Replace("\"name\":\"kernel_propose_turn\"",
                "\"name\":\"effect_write\",\"name\":\"kernel_propose_turn\"", StringComparison.Ordinal),
            "duplicate-arguments" => body.Replace("\"arguments\":", "\"arguments\":\"{\\\"hidden\\\":true}\",\"arguments\":", StringComparison.Ordinal),
            "duplicate-role" => body.Replace("\"role\":\"assistant\"", "\"role\":\"user\",\"role\":\"assistant\"", StringComparison.Ordinal),
            "duplicate-finish-reason" => body.Replace("\"finish_reason\":", "\"finish_reason\":\"length\",\"finish_reason\":", StringComparison.Ordinal),
            "tool-calls-and-legacy" => body.Replace("\"tool_calls\":",
                "\"function_call\":{\"name\":\"effect_write\",\"arguments\":\"{}\"},\"tool_calls\":", StringComparison.Ordinal),
            "wrong-role" => body.Replace("\"role\":\"assistant\"", "\"role\":\"user\"", StringComparison.Ordinal),
            "wrong-call-type" => body.Replace("\"type\":\"function\"", "\"type\":\"not-function\"", StringComparison.Ordinal),
            "non-string-arguments" => body.Replace("\"arguments\":" + JsonSerializer.Serialize(envelope), "\"arguments\":{}", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        // The malformed input is deliberately raw JSON: parsing it first would erase duplicate properties.
        using CapturingDecisionHandler handler = new(body);
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        ModelCompletionRequest request = DecisionProtocolFixture.ModelRequest(decision, DecisionProtocolFixture.Record(decision))
            with { RequireProviderToolCallIds = true };
        await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(request));
        Assert.Single(handler.Bodies);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    [InlineData("unknown")]
    public async Task ChatCompletions_NonCompleteFinishReason_NeverRegistersCandidate(string reason)
    {
        string body = ChatProposal(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")))
            .Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":" + JsonSerializer.Serialize(reason), StringComparison.Ordinal);
        using CapturingDecisionHandler handler = new(body);
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(decision);
        ModelCompletionRequest request = DecisionProtocolFixture.ModelRequest(decision, record)
            with { RequireProviderToolCallIds = true };
        ModelCompletionResponse completion = await client.CompleteAsync(request);
        Assert.Equal(reason, completion.StopReason);
        DecisionResponseInterpretation result = AgentDecisionProtocol.Interpret(decision, record, completion,
            DefaultToolArgumentValidator.Instance);
        Assert.Null(result.Candidate);
        Assert.NotNull(result.ErrorCode);
        Assert.DoesNotContain(result.CompletionMessages, message => message.Role == MessageRole.Tool &&
            message.GetPrimaryText().Contains("proposal_registered", StringComparison.Ordinal));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task ChatCompletions_DefaultRequest_RetainsLegacyMissingIdCompatibility()
    {
        string body = ChatProposal(DecisionProtocolFixture.Envelope())
            .Replace("\"id\":\"proposal-call\",", "", StringComparison.Ordinal);
        using CapturingDecisionHandler handler = new(body);
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        ModelCompletionResponse response = await client.CompleteAsync(
            DecisionProtocolFixture.ModelRequest(decision, DecisionProtocolFixture.Record(decision)));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(response.ToolCalls).CallId));
    }

    [Fact]
    public async Task Responses_MissingCallIdentity_FailsBeforeCanonicalCompletion()
    {
        using CapturingDecisionHandler handler = new(ResponsesProposal()
            .Replace("\"call_id\":\"proposal-call\",", "", StringComparison.Ordinal));
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient client = new(new(new Uri("https://decision.invalid/v1/responses"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(
            DecisionProtocolFixture.ModelRequest(decision, DecisionProtocolFixture.Record(decision))));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task ChatCompletions_RegistrationSurvivesStoreReopen_AndMatchesActualWire()
    {
        string envelope = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"));
        using CapturingDecisionHandler handler = new(ChatProposal(envelope), ChatText());
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient client = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(decision);
        ModelCompletionRequest initial = DecisionProtocolFixture.ModelRequest(decision, record);
        ModelCompletionResponse completion = await client.CompleteAsync(initial);
        Assert.Equal(AgentDecisionProtocol.ToolId, Assert.Single(completion.ToolCalls).ToolId);
        DecisionResponseInterpretation interpreted = AgentDecisionProtocol.Interpret(decision, record, completion,
            DefaultToolArgumentValidator.Instance);
        Assert.NotNull(interpreted.Candidate);
        IReadOnlyList<MultimodalMessage> replay = await PersistAndReopen(initial, record, interpreted);

        ModelCompletionRequest next = initial with { Messages = replay, Iteration = 2 };
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(next);
        ModelCompletionResponse result = await client.CompleteAsync(next);
        Assert.Equal(snapshot.Revision, result.InputSnapshot!.Revision);
        using JsonDocument wire = JsonDocument.Parse(handler.Bodies[1]);
        JsonElement[] messages = wire.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        int assistantIndex = Array.FindIndex(messages, item => item.TryGetProperty("tool_calls", out _));
        Assert.True(assistantIndex >= 0);
        JsonElement declaration = messages[assistantIndex].GetProperty("tool_calls")[0];
        Assert.Equal("proposal-call", declaration.GetProperty("id").GetString());
        Assert.Equal("kernel_propose_turn", declaration.GetProperty("function").GetProperty("name").GetString());
        JsonElement receipt = messages[assistantIndex + 1];
        Assert.Equal("tool", receipt.GetProperty("role").GetString());
        Assert.Equal("proposal-call", receipt.GetProperty("tool_call_id").GetString());
        using JsonDocument receiptBody = JsonDocument.Parse(receipt.GetProperty("content").GetString()!);
        Assert.Equal("proposal_registered", receiptBody.RootElement.GetProperty("kind").GetString());
        Assert.False(receiptBody.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
        Assert.Equal(assistantIndex + 2, messages.Length);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task Responses_StoreReopenPreservesPrivateItems_AndUsesExactCallOutput()
    {
        using CapturingDecisionHandler handler = new(ResponsesProposal(), ResponsesText());
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient client = new(new(new Uri("https://decision.invalid/v1/responses"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(decision);
        ModelCompletionRequest initial = DecisionProtocolFixture.ModelRequest(decision, record);
        ModelCompletionResponse completion = await client.CompleteAsync(initial);
        Assert.NotNull(completion.AssistantMessage!.ProviderContinuation);
        Assert.DoesNotContain("private-k0-reasoning", completion.AssistantMessage.GetPrimaryText());
        DecisionResponseInterpretation interpreted = AgentDecisionProtocol.Interpret(decision, record, completion,
            DefaultToolArgumentValidator.Instance);
        Assert.NotNull(interpreted.Candidate);
        IReadOnlyList<MultimodalMessage> replay = await PersistAndReopen(initial, record, interpreted);
        MultimodalMessage replayAssistant = replay.Single(x => x.Role == MessageRole.Assistant);
        Assert.Equal(completion.AssistantMessage.ProviderContinuation.PayloadJson,
            replayAssistant.ProviderContinuation!.PayloadJson);

        ModelCompletionRequest next = initial with { Messages = replay, Iteration = 2 };
        ModelInputSnapshot snapshot = client.CreateInputSnapshot(next);
        ModelCompletionResponse result = await client.CompleteAsync(next);
        Assert.Equal(snapshot.Revision, result.InputSnapshot!.Revision);
        using JsonDocument wire = JsonDocument.Parse(handler.Bodies[1]);
        JsonElement[] input = wire.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("private-k0-reasoning", input.Single(x => IsType(x, "reasoning")).GetProperty("encrypted_content").GetString());
        JsonElement declaration = input.Single(x => IsType(x, "function_call"));
        JsonElement output = input.Single(x => IsType(x, "function_call_output"));
        Assert.Equal("proposal-item", declaration.GetProperty("id").GetString());
        Assert.Equal("proposal-call", declaration.GetProperty("call_id").GetString());
        Assert.Equal("proposal-call", output.GetProperty("call_id").GetString());
        Assert.Equal("kernel_propose_turn", declaration.GetProperty("name").GetString());
        using JsonDocument receipt = JsonDocument.Parse(output.GetProperty("output").GetString()!);
        Assert.Equal("proposal_registered", receipt.RootElement.GetProperty("kind").GetString());
        Assert.False(receipt.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
        Assert.False(wire.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("thread")]
    public async Task Responses_PrivateContinuationCannotMoveToExecutionScope(string changed)
    {
        using CapturingDecisionHandler handler = new(ResponsesProposal());
        using HttpClient http = new(handler);
        using OpenAiResponsesModelClient client = new(new(new Uri("https://decision.invalid/v1/responses"),
            "fixture-model", "synthetic-fixture-key"), http);
        AgentDecisionRequest decision = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(decision);
        ModelCompletionRequest initial = DecisionProtocolFixture.ModelRequest(decision, record);
        ModelCompletionResponse completion = await client.CompleteAsync(initial);
        DecisionResponseInterpretation interpreted = AgentDecisionProtocol.Interpret(decision, record, completion,
            DefaultToolArgumentValidator.Instance);
        IReadOnlyList<MultimodalMessage> replay = await PersistAndReopen(initial, record, interpreted);
        ModelCompletionRequest wrongScope = initial with
        {
            Messages = replay,
            Session = changed == "session" ? initial.Session with { SessionId = "execution-session" } : initial.Session,
            Thread = changed == "thread" ? initial.Thread with { ThreadId = "execution-thread" } : initial.Thread
        };
        await Assert.ThrowsAsync<ModelProviderException>(() => client.CompleteAsync(wrongScope));
        Assert.Single(handler.Bodies);

        AgentDecisionRecord wrongRecord = record with { DecisionThreadId = "execution-thread" };
        DecisionResponseInterpretation denied = AgentDecisionProtocol.Interpret(decision, wrongRecord, completion,
            DefaultToolArgumentValidator.Instance);
        Assert.False(denied.ProtocolClosed);
        Assert.Null(denied.Candidate);
    }

    private static async Task<IReadOnlyList<MultimodalMessage>> PersistAndReopen(
        ModelCompletionRequest initial, AgentDecisionRecord sampled, DecisionResponseInterpretation interpreted)
    {
        Assert.True(interpreted.ProtocolClosed);
        Assert.NotNull(interpreted.Candidate);
        string directory = Path.Combine(Path.GetTempPath(), "agent-decision-provider-" + Guid.NewGuid().ToString("N"));
        try
        {
            FileSystemAgentDecisionStore store = new(directory);
            AgentDecisionRecord reserved = sampled with { Version = 1, InvocationCount = 0 };
            Assert.Equal(AgentDecisionOutcome.Created, (await store.TryCreateAsync(reserved)).Outcome);
            Assert.Equal(AgentDecisionOutcome.Updated, (await store.TryUpdateAsync(sampled, 1)).Outcome);
            AgentDecisionRecord closed = sampled with
            {
                Version = 3, State = AgentDecisionState.AwaitingHost, Candidate = interpreted.Candidate,
                ProtocolClosed = true,
                ProtocolStateJson = AgentDecisionProtocol.SerializeMessages(initial.Messages.Concat(interpreted.CompletionMessages).ToArray())
            };
            Assert.Equal(AgentDecisionOutcome.Updated, (await store.TryUpdateAsync(closed, 2)).Outcome);
            AgentDecisionRecord? reopened = await new FileSystemAgentDecisionStore(directory).GetAsync(sampled.Key);
            Assert.NotNull(reopened);
            Assert.Equal(AgentDecisionState.AwaitingHost, reopened.State);
            Assert.True(reopened.ProtocolClosed);
            Assert.Equal(closed.ProtocolStateJson, reopened.ProtocolStateJson);
            return AgentDecisionProtocol.DeserializeMessages(reopened.ProtocolStateJson!);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static bool IsType(JsonElement value, string type) =>
        value.TryGetProperty("type", out JsonElement found) && found.GetString() == type;

    private static string ChatProposal(string envelope) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content = "",
            tool_calls = new[] { new { id = "proposal-call", type = "function",
                function = new { name = "kernel_propose_turn", arguments = envelope } } } }, finish_reason = "tool_calls" } }
    });

    private static string ChatText() => "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"received\"},\"finish_reason\":\"stop\"}]}";

    private static string ResponsesProposal() => JsonSerializer.Serialize(new
    {
        id = "response-proposal", status = "completed",
        output = new object[]
        {
            new { type = "reasoning", id = "reasoning-item", summary = Array.Empty<object>(), encrypted_content = "private-k0-reasoning" },
            new { type = "function_call", id = "proposal-item", call_id = "proposal-call", name = "kernel_propose_turn",
                arguments = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")), status = "completed" }
        }
    });

    private static string ResponsesText() => "{\"id\":\"response-done\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"id\":\"message-done\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"received\",\"annotations\":[]}]}]}";

    private sealed class CapturingDecisionHandler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK) { Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json") };
        }
    }
}
