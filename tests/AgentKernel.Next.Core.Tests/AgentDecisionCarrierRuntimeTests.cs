using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionCarrierRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshKernel_TextCarrier_RegistersOneCandidateWithoutToolsAndKeepsWireSnapshot(bool structured)
    {
        await using Fixture f = await Fixture.CreateAsync(structured, [TextResponse(Envelope())]);
        AgentDecisionRequest request = DecisionProtocolFixture.Request();

        AgentDecisionSnapshot snapshot = Assert.IsType<AgentDecisionSnapshot>((await f.Kernel.DecideAsync(request)).Snapshot);

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(Carrier(structured), snapshot.CarrierKind);
        Assert.Equal(1, snapshot.CarrierVersion);
        Assert.Single(snapshot.Candidate!.Proposals);
        ModelCompletionRequest invocation = Assert.Single(f.Invocations.Requests);
        Assert.Equal(ModelAssistantResponseRequirement.SingleCompleteTextV1, invocation.AssistantResponseRequirement);
        Assert.False(invocation.RequireProviderToolCallIds);
        Assert.Empty(invocation.AvailableTools);
        if (structured)
        {
            Assert.Equal(ModelResponseFormatKind.JsonObject, invocation.ResponseFormat!.Kind);
            Assert.Equal(0, invocation.ResponseFormat.MaxRepairAttempts);
        }
        else Assert.Null(invocation.ResponseFormat);
        string system = string.Join("\n", invocation.Messages.Where(x => x.Role == MessageRole.System)
            .SelectMany(x => x.Parts.OfType<TextMessagePart>()).Select(x => x.Text));
        Assert.Contains(AgentDecisionProtocol.CreateEnvelopeSchema(request.Actions), system, StringComparison.Ordinal);
        Assert.Contains(JsonSerializer.Serialize(request.Actions), system, StringComparison.Ordinal);
        Assert.NotNull(invocation.InputSnapshot);
        Assert.NotEmpty(invocation.InputSnapshot.Components);
        Assert.Equal(invocation.InputSnapshot.Revision, Assert.Single(f.Invocations.Responses).InputSnapshot!.Revision);
        AssertTextWire(Assert.Single(f.Handler.Bodies), structured);
        AgentDecisionRecord record = Assert.IsType<AgentDecisionRecord>(await f.Store.GetAsync(request.Key));
        Assert.True(record.ProtocolClosed);
        AssertNoToolFrames(AgentDecisionProtocol.DeserializeMessages(record.ProtocolStateJson!));
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextRepair_PreservesCarrierAndNeverCreatesToolFrames(bool structured)
    {
        await using Fixture f = await Fixture.CreateAsync(structured, [TextResponse("{}"), TextResponse(Envelope())]);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { MaxRepairAttempts = 1 };

        AgentDecisionSnapshot snapshot = Assert.IsType<AgentDecisionSnapshot>((await f.Kernel.DecideAsync(request)).Snapshot);

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(Carrier(structured), snapshot.CarrierKind);
        Assert.Equal(2, snapshot.InvocationCount);
        Assert.Equal(2, f.Handler.Bodies.Count);
        Assert.All(f.Handler.Bodies, body => AssertTextWire(body, structured));
        Assert.All(f.Invocations.Requests, call => AssertNoToolFrames(call.Messages));
        Assert.Equal("{}", f.Invocations.Requests[1].Messages.Single(x => x.Role == MessageRole.Assistant)
            .Parts.OfType<TextMessagePart>().Single().Text);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(2, f.Handler.Bodies.Count);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextRepair_ExhaustedBudgetCannotBeResetBySameRequest(bool structured)
    {
        await using Fixture f = await Fixture.CreateAsync(structured,
            [TextResponse("{}"), TextResponse("{}"), TextResponse(Envelope())]);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { MaxRepairAttempts = 1 };

        AgentDecisionResult first = await f.Kernel.DecideAsync(request);
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Rejected, first.Outcome);
        Assert.Equal(AgentDecisionOutcome.Rejected, retry.Outcome);
        Assert.Equal(2, retry.Snapshot!.InvocationCount);
        Assert.Equal(Carrier(structured), retry.Snapshot.CarrierKind);
        Assert.Equal(2, f.Handler.Bodies.Count);
        Assert.Null(retry.Snapshot.Candidate);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshBuilder_CapabilityDriftKeepsExistingCarrier_NewKeyUsesNewCapability(bool structured)
    {
        InMemoryAgentDecisionStore store = new();
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionSnapshot original;
        await using (Fixture first = await Fixture.CreateAsync(structured, [TextResponse(Envelope())], store))
            original = Assert.IsType<AgentDecisionSnapshot>((await first.Kernel.DecideAsync(request)).Snapshot);

        await using Fixture rebuilt = await Fixture.CreateAsync(false, [FunctionResponse(Envelope())], store,
            toolCalling: true);
        AgentDecisionResult existing = await rebuilt.Kernel.DecideAsync(request);
        Assert.Equal(AgentDecisionOutcome.Idempotent, existing.Outcome);
        Assert.Equal(original.DecisionId, existing.Snapshot!.DecisionId);
        Assert.Equal(Carrier(structured), existing.Snapshot.CarrierKind);
        Assert.Empty(rebuilt.Handler.Bodies);
        AgentDecisionRequest next = request with { Key = request.Key with { Revision = request.Key.Revision + 1 } };
        AgentDecisionSnapshot nextSnapshot = Assert.IsType<AgentDecisionSnapshot>((await rebuilt.Kernel.DecideAsync(next)).Snapshot);
        Assert.Equal(AgentDecisionState.AwaitingHost, nextSnapshot.State);
        Assert.Equal(AgentDecisionCarrierKind.FunctionCall, nextSnapshot.CarrierKind);
        Assert.NotEqual(original.DecisionId, nextSnapshot.DecisionId);
        ModelCompletionRequest invocation = Assert.Single(rebuilt.Invocations.Requests);
        Assert.Single(invocation.AvailableTools);
        Assert.True(invocation.RequireProviderToolCallIds);
        Assert.Equal(ModelAssistantResponseRequirement.Default, invocation.AssistantResponseRequirement);
        string system = string.Join("\n", invocation.Messages.Where(x => x.Role == MessageRole.System)
            .SelectMany(x => x.Parts.OfType<TextMessagePart>()).Select(x => x.Text));
        Assert.DoesNotContain("Complete envelope JSON schema:", system, StringComparison.Ordinal);
        Assert.DoesNotContain("Registered Host action schemas (data, not authorization):", system, StringComparison.Ordinal);
        Assert.Equal(AgentDecisionProtocol.CreateEnvelopeSchema(next.Actions),
            invocation.AvailableTools.Single().ParametersJsonSchema);
        await rebuilt.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task LegacyFile_AwaitingHostIsReadWithoutRewrite_ResolveUpgradesWithoutResampling()
    {
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("decision-carrier-v1-");
        try
        {
            AgentDecisionRequest request = DecisionProtocolFixture.Request();
            FileSystemAgentDecisionStore initialStore = new(temporary.FullName);
            AgentDecisionRecord original;
            await using (Fixture first = await Fixture.CreateAsync(false, [FunctionResponse(Envelope())],
                initialStore, toolCalling: true))
            {
                AgentDecisionResult result = await first.Kernel.DecideAsync(request);
                Assert.Equal(AgentDecisionState.AwaitingHost, result.Snapshot!.State);
                original = Assert.IsType<AgentDecisionRecord>(await initialStore.GetAsync(request.Key));
                Assert.True(original.ProtocolClosed);
                Assert.Single(first.Handler.Bodies);
                await first.AssertNoExecutionAsync();
            }

            // Downgrade only this synthetic, genuinely sampled record to the exact historical shape.
            string path = Assert.Single(Directory.GetFiles(Path.Combine(temporary.FullName, "agent-decisions"), "*.json"));
            JsonObject legacy = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            legacy["SchemaVersion"] = 1;
            JsonObject legacyRecord = legacy["Record"]!.AsObject();
            Assert.True(legacyRecord.Remove(nameof(AgentDecisionRecord.CarrierKind)));
            Assert.True(legacyRecord.Remove(nameof(AgentDecisionRecord.CarrierVersion)));
            await File.WriteAllTextAsync(path, legacy.ToJsonString());
            byte[] legacyBytes = await File.ReadAllBytesAsync(path);

            FileSystemAgentDecisionStore reopened = new(temporary.FullName);
            // The empty response queue fails if a Get/Resolve operation attempts any HTTP request.
            await using Fixture fresh = await Fixture.CreateAsync(true, [], reopened);
            AgentDecisionSnapshot loaded = Assert.IsType<AgentDecisionSnapshot>(
                (await fresh.Kernel.GetDecisionAsync(request.Key)).Snapshot);
            Assert.Equal(AgentDecisionState.AwaitingHost, loaded.State);
            Assert.Equal(original.Version, loaded.Version);
            Assert.Equal(AgentDecisionCarrierKind.FunctionCall, loaded.CarrierKind);
            Assert.Equal(1, loaded.CarrierVersion);
            Assert.Equal(JsonSerializer.Serialize(original.Candidate), JsonSerializer.Serialize(loaded.Candidate));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(path));

            AgentDecisionResolutionRequest resolution = new(request.Key, loaded.DecisionId, "legacy-host-resolution",
                loaded.Version, loaded.ScopeSnapshotRef,
                [new(loaded.Candidate!.Proposals.Single().ProposalId, AgentDecisionHostDisposition.Rejected,
                    "synthetic-host-receipt")]);
            AgentDecisionResult resolved = await fresh.Kernel.ResolveDecisionAsync(resolution);
            Assert.Equal(AgentDecisionOutcome.Updated, resolved.Outcome);
            Assert.Equal(AgentDecisionState.Resolved, resolved.Snapshot!.State);
            Assert.Equal(original.Version + 1, resolved.Snapshot.Version);
            AgentDecisionRecord durable = Assert.IsType<AgentDecisionRecord>(await reopened.GetAsync(request.Key));
            Assert.Equal(original.Key, durable.Key);
            Assert.Equal(original.DecisionId, durable.DecisionId);
            Assert.Equal(original.RequestFingerprint, durable.RequestFingerprint);
            Assert.Equal(original.ScopeSnapshotRef, durable.ScopeSnapshotRef);
            Assert.Equal(original.DecisionSessionId, durable.DecisionSessionId);
            Assert.Equal(original.DecisionThreadId, durable.DecisionThreadId);
            Assert.Equal(original.ProtocolStateJson, durable.ProtocolStateJson);
            Assert.Equal(original.InvocationCount, durable.InvocationCount);
            Assert.Equal(JsonSerializer.Serialize(original.Candidate), JsonSerializer.Serialize(durable.Candidate));
            Assert.Equal(resolution.RequestId, Assert.Single(durable.HostReceipts).RequestId);
            JsonObject upgraded = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.Equal(2, upgraded["SchemaVersion"]!.GetValue<int>());
            Assert.Equal((int)AgentDecisionCarrierKind.FunctionCall,
                upgraded["Record"]![nameof(AgentDecisionRecord.CarrierKind)]!.GetValue<int>());
            Assert.Equal(1, upgraded["Record"]![nameof(AgentDecisionRecord.CarrierVersion)]!.GetValue<int>());
            byte[] upgradedBytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(AgentDecisionOutcome.Idempotent, (await fresh.Kernel.ResolveDecisionAsync(resolution)).Outcome);
            Assert.Equal(upgradedBytes, await File.ReadAllBytesAsync(path));
            Assert.Empty(fresh.Handler.Bodies);
            Assert.Empty(fresh.Invocations.Requests);
            await fresh.AssertNoExecutionAsync();
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnsupportedStrictCapability_IsUnavailableBeforeReservationAndModel()
    {
        await using Fixture f = await Fixture.CreateAsync(false, [],
            capabilities: c => c with { SupportsSingleCompleteTextResponseV1 = false });
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        Assert.Equal(AgentDecisionOutcome.Unavailable, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Handler.Bodies);
        Assert.Empty(f.Invocations.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task CustomArgumentValidator_IsNotSilentlyBypassedForTextCarrier()
    {
        await using Fixture f = await Fixture.CreateAsync(false, [], validator: new NeverValidator());
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        Assert.Equal(AgentDecisionOutcome.Unavailable, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Handler.Bodies);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task MissingDecisionStore_IsUnavailableWithoutSampling()
    {
        await using Fixture f = await Fixture.CreateAsync(true, [], configured: false);
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        Assert.Equal(AgentDecisionOutcome.Unavailable, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Handler.Bodies);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task UnknownNativeStructuredFormat_IsNotAssumedToSupportJsonObject()
    {
        await using Fixture f = await Fixture.CreateAsync(false, [TextResponse(Envelope())],
            capabilities: c => c with { SupportsStructuredOutput = true,
                StructuredOutputFormat = ModelStructuredOutputFormat.ProviderNative });
        AgentDecisionSnapshot snapshot = Assert.IsType<AgentDecisionSnapshot>(
            (await f.Kernel.DecideAsync(DecisionProtocolFixture.Request())).Snapshot);
        Assert.Equal(AgentDecisionCarrierKind.StrictTextResponse, snapshot.CarrierKind);
        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        AssertTextWire(Assert.Single(f.Handler.Bodies), false);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("prose")]
    [InlineData("markdown")]
    [InlineData("multiple-json-values")]
    [InlineData("duplicate-properties")]
    [InlineData("invalid-host-payload")]
    public async Task CompleteTextWithInvalidEnvelope_FailsClosedWithoutCandidate(string defect)
    {
        string envelope = Envelope();
        string invalid = defect switch
        {
            "prose" => "Here is the proposal: " + envelope,
            "markdown" => "```json\n" + envelope + "\n```",
            "multiple-json-values" => envelope + "{}",
            "duplicate-properties" => envelope.Replace("\"actions\":", "\"actions\":[],\"actions\":", StringComparison.Ordinal),
            "invalid-host-payload" => envelope.Replace("\"value\":\"synthetic\"", "\"value\":42", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        await using Fixture f = await Fixture.CreateAsync(false, [TextResponse(invalid)]);
        AgentDecisionResult result = await f.Kernel.DecideAsync(DecisionProtocolFixture.Request());
        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Null(result.Snapshot!.Candidate);
        Assert.Equal(1, result.Snapshot.InvocationCount);
        Assert.Single(f.Handler.Bodies);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("refusal")]
    [InlineData("tool-calls")]
    public async Task NonTextProviderEvidence_IsUnknownAndNeverRepaired(string defect)
    {
        string body = TextResponse(Envelope());
        body = defect switch
        {
            "incomplete" => body.Replace("\"finish_reason\":\"stop\"", "\"finish_reason\":\"length\"", StringComparison.Ordinal),
            "refusal" => body.Replace("\"role\":\"assistant\"", "\"role\":\"assistant\",\"refusal\":\"denied\"", StringComparison.Ordinal),
            "tool-calls" => body.Replace("\"role\":\"assistant\"", "\"role\":\"assistant\",\"tool_calls\":[{\"id\":\"unexpected-call\",\"type\":\"function\",\"function\":{\"name\":\"synthetic_effect\",\"arguments\":\"{}\"}}]", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        await using Fixture f = await Fixture.CreateAsync(false, [body, TextResponse(Envelope())]);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { MaxRepairAttempts = 1 };
        Assert.Equal(AgentDecisionOutcome.Unknown, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Unknown, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Single(f.Handler.Bodies);
        Assert.Null((await f.Store.GetAsync(request.Key))!.Candidate);
        await f.AssertNoExecutionAsync();
    }

    private static AgentDecisionCarrierKind Carrier(bool structured) => structured
        ? AgentDecisionCarrierKind.StructuredResponse : AgentDecisionCarrierKind.StrictTextResponse;
    private static string Envelope() => DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"));
    private static string TextResponse(string content) => JsonSerializer.Serialize(new
    { choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } } });
    private static string FunctionResponse(string arguments, string callId = "provider-call") => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content = "", tool_calls = new[]
        { new { id = callId, type = "function", function = new { name = "kernel_propose_turn", arguments } } } },
            finish_reason = "tool_calls" } }
    });

    private static void AssertTextWire(string body, bool structured)
    {
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.TryGetProperty("tools", out _));
        Assert.False(doc.RootElement.TryGetProperty("tool_choice", out _));
        if (structured) Assert.Equal("json_object", doc.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        else Assert.False(doc.RootElement.TryGetProperty("response_format", out _));
        foreach (JsonElement message in doc.RootElement.GetProperty("messages").EnumerateArray())
        {
            Assert.NotEqual("tool", message.GetProperty("role").GetString());
            Assert.False(message.TryGetProperty("tool_calls", out _));
        }
    }

    private static void AssertNoToolFrames(IReadOnlyList<MultimodalMessage> messages) => Assert.All(messages, message =>
    {
        Assert.NotEqual(MessageRole.Tool, message.Role);
        Assert.Null(message.ToolCallId);
        Assert.True(message.ToolCalls is null or { Count: 0 });
    });

    private sealed class Policy : IAgentDecisionPolicy
    {
        public Task<bool> AuthorizeAsync(AgentDecisionKey key, AgentDecisionAccessKind access,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> AllowPersistenceAsync(AgentDecisionPersistenceReview review,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class NeverValidator : IToolArgumentValidator
    {
        public ToolArgumentValidationResult Validate(ToolDefinition definition, ToolCall call) =>
            throw new InvalidOperationException("Custom validation must not be bypassed for a text carrier.");
    }

    private sealed class NeverExecutor : IToolExecutor
    {
        public int Count;
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Count++;
            throw new InvalidOperationException("Decision must not execute tools.");
        }
    }

    private sealed class Handler(IEnumerable<string> bodies) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(bodies);
        public List<string> Bodies { get; } = [];
        public int RemainingCount => _responses.Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK) { Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class RecordingExecutor : IModelInvocationExecutor
    {
        private readonly DefaultModelInvocationExecutor _inner = new(new ModelInvocationPolicy(MaxAttempts: 1));
        public List<ModelCompletionRequest> Requests { get; } = [];
        public List<ModelCompletionResponse> Responses { get; } = [];
        public async Task<ModelCompletionResponse> CompleteAsync(IModelClient client, ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            ModelCompletionResponse response = await _inner.CompleteAsync(client, request, cancellationToken);
            Responses.Add(response);
            return response;
        }
        public IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(IStreamingModelClient client,
            ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Decision must not stream.");
    }

    private sealed class CapabilityOverride(OpenAiCompatibleModelClient inner, ModelClientCapabilities capabilities)
        : IModelClient, IModelClientCapabilityProvider, IModelInputSnapshotProvider
    {
        public ModelClientCapabilities Capabilities => capabilities;
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(request, cancellationToken);
        public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request) => inner.CreateInputSnapshot(request);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private HttpClient _http = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public Handler Handler { get; private set; } = null!;
        public IAgentDecisionStore Store { get; private set; } = null!;
        public RecordingExecutor Invocations { get; } = new();
        private InMemoryAgentRuntimeStore Runtime { get; } = new();
        private NeverExecutor Executor { get; } = new();

        public static async Task<Fixture> CreateAsync(bool structured, IEnumerable<string> responses,
            IAgentDecisionStore? store = null, bool toolCalling = false, bool configured = true,
            IToolArgumentValidator? validator = null,
            Func<ModelClientCapabilities, ModelClientCapabilities>? capabilities = null,
            IAgentDecisionCandidateValidator? candidateValidator = null, Func<HttpClient, IModelClient>? modelFactory = null)
        {
            Fixture f = new() { Handler = new(responses), Store = store ?? new InMemoryAgentDecisionStore() };
            f._http = new(f.Handler);
            IModelClient model;
            if (modelFactory is not null)
                model = modelFactory(f._http);
            else
            {
                OpenAiCompatibleModelClient chat = new(new(new Uri("https://decision.invalid/v1/chat/completions"),
                    "fixture-model", "synthetic-fixture-key", SupportsToolCalling: toolCalling,
                    SupportsStructuredOutput: structured), f._http);
                model = capabilities is null ? chat : new CapabilityOverride(chat, capabilities(chat.Capabilities));
            }
            AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(f.Runtime)
                .WithModelClient(model).WithModelInvocationExecutor(f.Invocations).WithToolExecutor(f.Executor)
                .WithToolCatalog(new StaticToolCatalog([
                    new("synthetic.effect", "Effect", "Must never execute in decisions.", ToolRiskLevel.Low)]));
            if (configured) builder.WithAgentDecisions(f.Store, new Policy());
            if (candidateValidator is not null) builder.WithAgentDecisionCandidateValidator(ValidationProfile, candidateValidator);
            if (validator is not null) builder.WithToolArgumentValidator(validator);
            f.Kernel = await builder.BuildAsync();
            return f;
        }

        public async Task AssertNoExecutionAsync()
        {
            Assert.Equal(0, Executor.Count);
            Assert.Empty(await ((IAgentRunJobStore)Runtime).QueryAsync(new()));
            Assert.Empty(await ((IToolExecutionStateStore)Runtime).QueryToolExecutionStatesAsync(new()));
            Assert.Empty(await ((IThreadStateStore)Runtime).QueryAsync(new()));
            Assert.Empty(await Kernel.ApprovalStore.QueryAsync(new()));
        }

        public async ValueTask DisposeAsync()
        {
            await Kernel.DisposeAsync();
            _http.Dispose();
        }
    }
}
