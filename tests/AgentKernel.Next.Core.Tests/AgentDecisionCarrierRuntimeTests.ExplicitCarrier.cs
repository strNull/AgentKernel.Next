using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionCarrierRuntimeTests
{
    [Theory]
    [InlineData(ModelStructuredOutputFormat.OpenAiResponseFormat)]
    [InlineData(ModelStructuredOutputFormat.JsonMode)]
    public async Task ExplicitStructured_ToolCapableModelUsesJsonObjectAndCompleteHostValidation(ModelStructuredOutputFormat format)
    {
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(true, [TextResponse(ValidationEnvelope(SourceValue))],
            toolCalling: true, candidateValidator: validator,
            capabilities: c => c with { StructuredOutputFormat = format });
        AgentDecisionRequest request = ValidationRequest() with { RequestedCarrier = AgentDecisionCarrierKind.StructuredResponse };

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionState.AwaitingHost, result.Snapshot!.State);
        Assert.Equal(AgentDecisionCarrierKind.StructuredResponse, result.Snapshot.CarrierKind);
        Assert.Equal(1, result.Snapshot.CarrierVersion);
        Assert.Single(validator.Seen);
        Assert.Equal(SourceValue, ProposalValue(result.Snapshot.Candidate!));
        AssertTextWire(Assert.Single(f.Handler.Bodies), structured: true);
        ModelCompletionRequest invocation = Assert.Single(f.Invocations.Requests);
        Assert.Equal(ModelAssistantResponseRequirement.SingleCompleteTextV1, invocation.AssistantResponseRequirement);
        Assert.Equal(ModelResponseFormatKind.JsonObject, invocation.ResponseFormat!.Kind);
        Assert.Equal(0, invocation.ResponseFormat.MaxRepairAttempts);
        Assert.Empty(invocation.AvailableTools);
        Assert.False(invocation.RequireProviderToolCallIds);
        Assert.Equal(invocation.InputSnapshot!.Revision, Assert.Single(f.Invocations.Responses).InputSnapshot!.Revision);
        Assert.True(result.Snapshot.ProtocolClosed);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(null, AgentDecisionCarrierKind.FunctionCall)]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, AgentDecisionCarrierKind.FunctionCall)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, AgentDecisionCarrierKind.StrictTextResponse)]
    public async Task RequestedCarrier_PreservesAutomaticFunctionPriorityAndHonorsExplicitSelection(
        AgentDecisionCarrierKind? requested, AgentDecisionCarrierKind expected)
    {
        await using Fixture f = await Fixture.CreateAsync(true, [CarrierResponse(expected, Envelope(), 1)], toolCalling: true);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { RequestedCarrier = requested };

        AgentDecisionSnapshot snapshot = (await f.Kernel.DecideAsync(request)).Snapshot!;

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(expected, snapshot.CarrierKind);
        if (expected == AgentDecisionCarrierKind.FunctionCall)
        {
            Assert.Single(Assert.Single(f.Invocations.Requests).AvailableTools);
            Assert.Null(f.Invocations.Requests[0].ResponseFormat);
        }
        else AssertTextWire(Assert.Single(f.Handler.Bodies), structured: false);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("function-unsupported", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("strict-unsupported", AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData("strict-custom-validator", AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData("structured-unsupported", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("structured-incomplete-text", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("structured-native-format", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("structured-no-format", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("structured-custom-validator", AgentDecisionCarrierKind.StructuredResponse)]
    public async Task ExplicitUnavailableCarrier_FailsBeforeReservationWithoutFallback(string defect, AgentDecisionCarrierKind carrier)
    {
        await using Fixture f = await Fixture.CreateAsync(true, [], toolCalling: true,
            validator: defect.EndsWith("custom-validator", StringComparison.Ordinal) ? new NeverValidator() : null,
            capabilities: c => defect switch
            {
                "function-unsupported" => c with { SupportsToolCalling = false },
                "strict-unsupported" or "structured-incomplete-text" => c with { SupportsSingleCompleteTextResponseV1 = false },
                "structured-unsupported" => c with { SupportsStructuredOutput = false },
                "structured-native-format" => c with { StructuredOutputFormat = ModelStructuredOutputFormat.ProviderNative },
                "structured-no-format" => c with { StructuredOutputFormat = ModelStructuredOutputFormat.None },
                _ => c
            });
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { RequestedCarrier = carrier };

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Unavailable, result.Outcome);
        Assert.Equal("decision.carrier_unavailable", result.Code);
        Assert.Null(result.Snapshot);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Handler.Bodies);
        Assert.Empty(f.Invocations.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task InvalidRequestedCarrier_IsRejectedBeforeReservation(int value)
    {
        await using Fixture f = await Fixture.CreateAsync(true, [], toolCalling: true);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { RequestedCarrier = (AgentDecisionCarrierKind)value };
        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Equal("decision.invalid_request", result.Code);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Handler.Bodies);
        Assert.Empty(f.Invocations.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public void RequestedCarrier_IsOptionalTransportMetadataAndDoesNotChangeSourceFingerprint()
    {
        AgentDecisionRequest original = DecisionProtocolFixture.Request();
        PreparedAgentDecision expected = AgentDecisionIdentity.Prepare(original);
        Assert.DoesNotContain("RequestedCarrier", JsonSerializer.Serialize(original), StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<AgentDecisionRequest>("{}")!.RequestedCarrier);
        Assert.Null(JsonSerializer.Deserialize<AgentDecisionRequest>("{\"RequestedCarrier\":null}")!.RequestedCarrier);
        foreach (AgentDecisionCarrierKind carrier in Enum.GetValues<AgentDecisionCarrierKind>())
        {
            AgentDecisionRequest selected = original with { RequestedCarrier = carrier };
            PreparedAgentDecision actual = AgentDecisionIdentity.Prepare(selected);
            Assert.Equal(expected.Fingerprint, actual.Fingerprint);
            Assert.Equal(expected.DecisionId, actual.DecisionId);
            Assert.Equal(expected.SessionId, actual.SessionId);
            Assert.Equal(expected.ThreadId, actual.ThreadId);
            using JsonDocument serialized = JsonDocument.Parse(JsonSerializer.Serialize(selected));
            Assert.Equal((int)carrier, serialized.RootElement.GetProperty("RequestedCarrier").GetInt32());
            Assert.Equal(carrier, JsonSerializer.Deserialize<AgentDecisionRequest>(
                "{\"RequestedCarrier\":" + (int)carrier + "}")!.RequestedCarrier);
        }
        Assert.Equal(expected.Fingerprint, AgentDecisionIdentity.Prepare(original with { RequestedCarrier = null }).Fingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileReopen_ChangedRequestedCarrierAndCapabilitiesKeepOriginalRecord_NewKeyUsesSelection(bool originalExplicit)
    {
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("decision-explicit-carrier-");
        try
        {
            AgentDecisionCarrierKind originalCarrier = originalExplicit
                ? AgentDecisionCarrierKind.StructuredResponse : AgentDecisionCarrierKind.FunctionCall;
            AgentDecisionRequest request = DecisionProtocolFixture.Request() with
            {
                RequestedCarrier = originalExplicit ? AgentDecisionCarrierKind.StructuredResponse : null,
                MaxRepairAttempts = 1
            };
            AgentDecisionRecord before;
            await using (Fixture first = await Fixture.CreateAsync(true, [CarrierResponse(originalCarrier, Envelope(), 1)],
                new FileSystemAgentDecisionStore(temporary.FullName), toolCalling: true))
            {
                Assert.Equal(AgentDecisionState.AwaitingHost, (await first.Kernel.DecideAsync(request)).Snapshot!.State);
                before = (await first.Store.GetAsync(request.Key))!;
                await first.AssertNoExecutionAsync();
            }
            string path = Assert.Single(Directory.GetFiles(Path.Combine(temporary.FullName, "agent-decisions"), "*.json"));
            byte[] bytes = await File.ReadAllBytesAsync(path);
            AgentDecisionRequest changedPreference = request with { RequestedCarrier = AgentDecisionCarrierKind.StrictTextResponse };
            await using Fixture reopened = await Fixture.CreateAsync(false, [TextResponse(Envelope())],
                new FileSystemAgentDecisionStore(temporary.FullName));

            AgentDecisionResult retry = await reopened.Kernel.DecideAsync(changedPreference);

            Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
            Assert.Equal(before.CarrierKind, retry.Snapshot!.CarrierKind);
            Assert.Equal(before.CarrierVersion, retry.Snapshot.CarrierVersion);
            Assert.Equal(before.Version, retry.Snapshot.Version);
            Assert.Equal(before.InvocationCount, retry.Snapshot.InvocationCount);
            Assert.Equal(before.InvocationLimit, retry.Snapshot.InvocationLimit);
            Assert.Equal(before.RequestFingerprint, retry.Snapshot.RequestFingerprint);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Empty(reopened.Handler.Bodies);
            Assert.Equal(AgentDecisionOutcome.Conflict, (await reopened.Kernel.DecideAsync(
                changedPreference with { ScopeSnapshotRef = "different-snapshot" })).Outcome);
            Assert.Empty(reopened.Handler.Bodies);
            AgentDecisionRequest next = changedPreference with { Key = request.Key with { Revision = request.Key.Revision + 1 } };
            AgentDecisionResult created = await reopened.Kernel.DecideAsync(next);
            Assert.Equal(AgentDecisionState.AwaitingHost, created.Snapshot!.State);
            Assert.Equal(AgentDecisionCarrierKind.StrictTextResponse, created.Snapshot.CarrierKind);
            AssertTextWire(Assert.Single(reopened.Handler.Bodies), structured: false);
            await reopened.AssertNoExecutionAsync();
        }
        finally { temporary.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, AgentDecisionCarrierKind.FunctionCall)]
    public async Task ConcurrentDifferentRequestedCarriers_OnlyReservationWinnerSamples(
        AgentDecisionCarrierKind winner, AgentDecisionCarrierKind loser)
    {
        InMemoryAgentDecisionStore store = new();
        BlockingCarrierClient? blocking = null;
        await using Fixture first = await Fixture.CreateAsync(true, [CarrierResponse(winner, Envelope(), 1)], store,
            modelFactory: http => blocking = new(new(new(new Uri("https://decision.invalid/v1/chat/completions"),
                "fixture-model", "synthetic-fixture-key", SupportsToolCalling: true, SupportsStructuredOutput: true), http)));
        await using Fixture second = await Fixture.CreateAsync(true, [], store, toolCalling: true);
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { RequestedCarrier = winner };
        Task<AgentDecisionResult> pending = first.Kernel.DecideAsync(request);
        try
        {
            await blocking!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AgentDecisionResult competing = await second.Kernel.DecideAsync(request with { RequestedCarrier = loser });
            Assert.Equal(AgentDecisionOutcome.Unknown, competing.Outcome);
            Assert.Equal(winner, competing.Snapshot!.CarrierKind);
            Assert.Empty(second.Handler.Bodies);
            Assert.Empty(second.Invocations.Requests);
        }
        finally { blocking!.Release.TrySetResult(); }
        AgentDecisionResult completed = await pending;
        AgentDecisionResult retry = await second.Kernel.DecideAsync(request with { RequestedCarrier = loser });
        Assert.Equal(AgentDecisionState.AwaitingHost, completed.Snapshot!.State);
        Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
        Assert.Equal(winner, retry.Snapshot!.CarrierKind);
        Assert.Equal(completed.Snapshot.Version, retry.Snapshot.Version);
        Assert.Equal(1, retry.Snapshot.InvocationCount);
        Assert.Single(first.Handler.Bodies);
        Assert.Empty(second.Handler.Bodies);
        await first.AssertNoExecutionAsync();
        await second.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task ConcurrentReservation_DifferentCarriersShareOneReservationWinner()
    {
        var store = new RacingCarrierStore();
        await using Fixture function = await Fixture.CreateAsync(true, [FunctionResponse(Envelope())], store, toolCalling: true);
        await using Fixture structured = await Fixture.CreateAsync(true, [TextResponse(Envelope())], store, toolCalling: true);
        AgentDecisionRequest request = DecisionProtocolFixture.Request();

        AgentDecisionResult[] raced = await Task.WhenAll(
            function.Kernel.DecideAsync(request with { RequestedCarrier = AgentDecisionCarrierKind.FunctionCall }),
            structured.Kernel.DecideAsync(request with { RequestedCarrier = AgentDecisionCarrierKind.StructuredResponse }));

        AgentDecisionRecord winner = (await store.GetAsync(request.Key))!;
        Assert.Equal(2, store.ReservationAttempts);
        Assert.Equal(AgentDecisionState.AwaitingHost, winner.State);
        Assert.Equal(1, winner.InvocationCount);
        Assert.Equal(1, function.Handler.Bodies.Count + structured.Handler.Bodies.Count);
        Assert.Equal(1, function.Invocations.Requests.Count + structured.Invocations.Requests.Count);
        Assert.All(raced, result =>
        {
            Assert.Equal(winner.DecisionId, result.Snapshot!.DecisionId);
            Assert.Equal(winner.CarrierKind, result.Snapshot.CarrierKind);
            Assert.NotEqual(AgentDecisionOutcome.Conflict, result.Outcome);
        });
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await function.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await structured.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(1, function.Handler.Bodies.Count + structured.Handler.Bodies.Count);
        await function.AssertNoExecutionAsync();
        await structured.AssertNoExecutionAsync();
    }

    private sealed class RacingCarrierStore : IAgentDecisionStore
    {
        private readonly InMemoryAgentDecisionStore _inner = new();
        private readonly TaskCompletionSource _bothReserving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reservationAttempts;
        public int ReservationAttempts => _reservationAttempts;
        public bool IsDurable => false;
        public int CandidateValidationContractVersion => _inner.CandidateValidationContractVersion;
        public Task<AgentDecisionRecord?> GetAsync(AgentDecisionKey key, CancellationToken cancellationToken = default) =>
            _inner.GetAsync(key, cancellationToken);
        public async Task<AgentDecisionStoreResult> TryCreateAsync(AgentDecisionRecord record, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reservationAttempts) == 2) _bothReserving.TrySetResult();
            await _bothReserving.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return await _inner.TryCreateAsync(record, cancellationToken);
        }
        public Task<AgentDecisionStoreResult> TryUpdateAsync(AgentDecisionRecord record, long expectedVersion,
            CancellationToken cancellationToken = default) => _inner.TryUpdateAsync(record, expectedVersion, cancellationToken);
    }

    private sealed class BlockingCarrierClient(OpenAiCompatibleModelClient inner)
        : IModelClient, IModelClientCapabilityProvider, IModelInputSnapshotProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelClientCapabilities Capabilities => inner.Capabilities;
        public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request) => inner.CreateInputSnapshot(request);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await inner.CompleteAsync(request, cancellationToken);
        }
    }
}
