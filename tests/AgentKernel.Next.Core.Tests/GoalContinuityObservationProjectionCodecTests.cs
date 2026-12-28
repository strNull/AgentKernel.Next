using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityObservationProjectionCodecTests
{
    [Fact]
    public void NullProjection_PreservesLegacyAssessmentEnvelopeExactly()
    {
        GoalContinuityContext context = Context();
        MultimodalMessage candidate = new("candidate", MessageRole.Assistant, [new TextMessagePart("候选总结")], DateTimeOffset.UnixEpoch);
        GoalContinuityObservation observation = new("effect", "generic.observe", "call", ToolEffectKnowledge.OutcomeObserved,
            "Raw original observation \"中文\" 🙂");
        ModelCompletionRequest request = GoalContinuityModelAssessor.CreateRequest(Template(), context, candidate, [observation], 3,
            observationProjection: null);
        // Frozen pre-policy shape: no extra metadata, nested objects or altered legacy text field.
        string expected = JsonSerializer.Serialize(new
        {
            goal = new { context.AgentExecutionId, context.GoalAnchorRef, sourceId = context.GoalSourceId,
                revision = context.GoalRevision, text = context.Goal, constraints = context.Constraints },
            control = new { sourceId = context.ControlSourceId, revision = context.ControlRevision, kind = context.Control.ToString() },
            candidate = new { messageId = candidate.MessageId, text = candidate.GetPrimaryText() },
            observations = new[] { new { toolExecutionId = observation.ToolExecutionId, toolId = observation.ToolId,
                callId = observation.CallId, effectKnowledge = observation.EffectKnowledge.ToString(), result = observation.ModelVisibleResult } }
        });
        Assert.Equal(expected, request.Messages[1].GetPrimaryText());
        Assert.Null(request.InputSnapshot);
        Assert.Null(request.ActiveContext);
    }

    [Fact]
    public void BoundedEnvelope_IsEmbeddedOnceAsStructuredData_AndClearsOldInputIdentity()
    {
        ToolExecutionState[] states = Enumerable.Range(0, 44).Select(i => GoalContinuityObservationProjectionTests.State(i,
            string.Concat(Enumerable.Repeat("中文🙂\"\\\n<>&", 5000)))).ToArray();
        GoalContinuityObservationProjection projection = GoalContinuityObservationProjectionTests.Project(states);
        ModelCompletionRequest template = Template();
        ModelCompletionRequest request = GoalContinuityModelAssessor.CreateRequest(template, Context(), null, projection.Observations, 4,
            observationProjection: projection);
        using JsonDocument envelope = JsonDocument.Parse(request.Messages[1].GetPrimaryText());
        JsonElement observations = envelope.RootElement.GetProperty("observations");
        Assert.Equal(JsonValueKind.Array, observations.ValueKind);
        Assert.Equal(44, observations.GetArrayLength());
        JsonElement metadata = envelope.RootElement.GetProperty("observationProjection");
        Assert.Equal(JsonValueKind.Object, metadata.ValueKind);
        Assert.Equal(projection.SourceIdentity, metadata.GetProperty("sourceIdentity").GetString());
        Assert.Equal("goal-continuity-observation-projection-v1", metadata.GetProperty("schema").GetString());
        JsonElement originalItems = projection.Envelope.GetProperty("observations");
        Assert.Equal(JsonSerializer.Serialize(originalItems), JsonSerializer.Serialize(observations));
        Assert.Equal(JsonSerializer.Serialize(projection.Envelope.GetProperty("observationProjection")), JsonSerializer.Serialize(metadata));
        // Count every observation-associated field actually sent, including any future metadata.
        Dictionary<string, JsonElement> boundedFields = envelope.RootElement.EnumerateObject()
            .Where(property => property.Name.StartsWith("observation", StringComparison.Ordinal))
            .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        Assert.Equal(new[] { "observations", "observationProjection" }, boundedFields.Keys);
        Assert.False(envelope.RootElement.TryGetProperty("observationProjectionDiagnostics", out _));
        int embeddedBytes = JsonSerializer.SerializeToUtf8Bytes(boundedFields).Length;
        Assert.Equal(projection.EnvelopeUtf8Bytes, embeddedBytes);
        Assert.InRange(embeddedBytes, 1, 128 * 1024);
        Assert.Null(request.InputSnapshot);
        Assert.Null(request.ActiveContext);
        Assert.NotNull(template.InputSnapshot);
        Assert.NotNull(template.ActiveContext);
        Assert.Empty(request.AvailableTools);
        Assert.Empty(request.Skills);
        Assert.Empty(request.MemoryContext.ConversationWindow);
        Assert.Same(request.Messages, request.MemoryContext.ModelMessages);
        Assert.DoesNotContain("OLD_TRANSCRIPT", request.Messages[1].GetPrimaryText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderSnapshotAndCapturedWire_AgreeOnTheActualBoundedAssessorInput()
    {
        GoalContinuityObservationProjection projection = GoalContinuityObservationProjectionTests.Project(
            Enumerable.Range(0, 44).Select(i => GoalContinuityObservationProjectionTests.State(i,
                string.Concat(Enumerable.Repeat("结果🙂\"\\\n", 4000)))).ToArray());
        using WireHandler handler = new();
        using HttpClient http = new(handler);
        OpenAiCompatibleModelOptions options = new(new Uri("https://observation-projection.invalid/v1/chat/completions"),
            "synthetic-text-model", "synthetic-not-a-secret", SupportsStructuredOutput: true);
        OpenAiCompatibleModelClient provider = new(options, http);
        ModelCompletionRequest request = GoalContinuityModelAssessor.CreateRequest(Template(), Context(), null,
            projection.Observations, 4, provider.Capabilities, projection);
        ModelInputSnapshot snapshot = provider.CreateInputSnapshot(request);
        ModelCompletionResponse response = await provider.CompleteAsync(request);
        Assert.Equal(snapshot.Revision, response.InputSnapshot!.Revision);
        Assert.Equal(snapshot.ProviderConfigurationFingerprint, response.InputSnapshot.ProviderConfigurationFingerprint);
        Assert.Null(snapshot.FullEstimate);
        using JsonDocument wire = JsonDocument.Parse(Assert.Single(handler.Bodies));
        JsonElement messages = wire.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal(request.Messages[1].GetPrimaryText(), messages[1].GetProperty("content").GetString());
        Assert.Equal(messages.EnumerateArray().Select(message => Hash(message.GetRawText())),
            snapshot.Components.Where(c => c.Kind == ModelInputComponentKind.Message).Select(c => c.Fingerprint));
        Assert.Equal(Hash(wire.RootElement.GetProperty("response_format").GetRawText()),
            Assert.Single(snapshot.Components, c => c.Kind == ModelInputComponentKind.ResponseFormat).Fingerprint);
        Assert.False(wire.RootElement.TryGetProperty("tools", out _));
        using JsonDocument data = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
        Assert.Equal(JsonValueKind.Array, data.RootElement.GetProperty("observations").ValueKind);
        Assert.Equal(44, data.RootElement.GetProperty("observations").GetArrayLength());
        Assert.Equal(projection.SourceIdentity, data.RootElement.GetProperty("observationProjection").GetProperty("sourceIdentity").GetString());
        Assert.Single(handler.Bodies);
    }

    private static GoalContinuityContext Context() => new("projection-execution", "goal", "start", "goal-v1",
        "control", "control-v1", "读取后汇报，并等待明确用户许可。", ["Retain original permissions."]);

    private static ModelCompletionRequest Template()
    {
        AgentProfile agent = AgentProfile.CreateBasic("projection-agent", "Projection", "Original persona.");
        SessionDescriptor session = new("projection-session", agent.AgentId, DateTimeOffset.UnixEpoch);
        ConversationThread thread = new("projection-thread", session.SessionId, agent.AgentId, ConversationThreadStatus.Active,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        MultimodalMessage message = new("old", MessageRole.Assistant, [new TextMessagePart("OLD_TRANSCRIPT")], DateTimeOffset.UnixEpoch);
        return new(session, thread, agent, null, [message], new([message], [], [message]), [], [], 2)
        {
            InputSnapshot = new("old-provider", "old-model", "old-projection", "old-revision", []),
            ActiveContext = new(ModelActiveContextBasis.Unknown, "old-revision", null, null)
        };
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class WireHandler : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{}\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
