using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentDecisionProtocolTests
{
    [Fact]
    public void ValidationProfile_PreservesLegacyFingerprintAndKey_ButBindsOptInRuleVersion()
    {
        var original = DecisionProtocolFixture.Request();
        var legacy = AgentDecisionIdentity.Prepare(original);
        // Captured from the frozen pre-validation Core binary for this fixed-time request.
        Assert.Equal("058EE349B1B19A8F914DD66E4544474258C3A2540A085D5AB98F0D12161B1ECB", legacy.Fingerprint);
        var optedIn = original with { ValidationProfile = new("source-binding", "1") };
        var first = AgentDecisionIdentity.Prepare(optedIn);
        var revised = AgentDecisionIdentity.Prepare(optedIn with { ValidationProfile = new("source-binding", "2") });
        Assert.Equal((legacy.DecisionId, legacy.ThreadId, legacy.SessionId),
            (first.DecisionId, first.ThreadId, first.SessionId));
        Assert.Equal(legacy.DecisionId, revised.DecisionId);
        Assert.Equal(3, new[] { legacy.Fingerprint, first.Fingerprint, revised.Fingerprint }.Distinct().Count());
    }

    [Fact]
    public void UniqueEnvelope_RegistersTypedProposals_AndClosesOnlyTheProposalCall()
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(request);
        string envelope = DecisionProtocolFixture.Envelope(
            DecisionProtocolFixture.Action("first"), DecisionProtocolFixture.Action("second", dependsOn: ["first"]));
        DecisionResponseInterpretation result = Interpret(request, record,
            DecisionProtocolFixture.Completion(new ToolCall("call-proposal", AgentDecisionProtocol.ToolId, envelope)));

        Assert.True(result.ProtocolClosed);
        Assert.Null(result.ErrorCode);
        Assert.NotNull(result.Candidate);
        Assert.Equal(2, result.Candidate.Proposals.Count);
        Assert.Equal(record.DecisionId + "_proposal_0", result.Candidate.Proposals[0].ProposalId);
        Assert.Equal([result.Candidate.Proposals[0].ProposalId], result.Candidate.Proposals[1].DependsOnProposalIds);
        Assert.Equal(2, result.CompletionMessages.Count);
        Assert.Equal(MessageRole.Assistant, result.CompletionMessages[0].Role);
        MultimodalMessage receipt = result.CompletionMessages[1];
        Assert.Equal(MessageRole.Tool, receipt.Role);
        Assert.Equal("call-proposal", receipt.ToolCallId);
        Assert.Equal(AgentDecisionProtocol.ToolId, receipt.Name);
        using JsonDocument body = JsonDocument.Parse(receipt.GetPrimaryText());
        Assert.Equal("proposal_registered", body.RootElement.GetProperty("kind").GetString());
        Assert.False(body.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("success", out _));
        ProviderMessageProtocol.Validate(result.CompletionMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedTargetCall_RejectsEveryCall_RegardlessOfOrder(bool targetFirst)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = DecisionProtocolFixture.Record(request);
        ToolCall proposal = new("proposal", AgentDecisionProtocol.ToolId,
            DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")));
        ToolCall target = new("target", "unregistered.effect", "{\"value\":\"synthetic\"}");
        ToolCall[] calls = targetFirst ? [target, proposal] : [proposal, target];
        DecisionResponseInterpretation result = Interpret(request, record, DecisionProtocolFixture.Completion(calls));

        Assert.Null(result.Candidate);
        Assert.True(result.ProtocolClosed);
        Assert.Equal("decision.batch.denied", result.ErrorCode);
        Assert.Equal(calls.Select(x => x.CallId), result.CompletionMessages.Skip(1).Select(x => x.ToolCallId));
        Assert.Equal(calls.Select(x => x.ToolId), result.CompletionMessages.Skip(1).Select(x => x.Name));
        foreach (MultimodalMessage receipt in result.CompletionMessages.Skip(1))
        {
            using JsonDocument body = JsonDocument.Parse(receipt.GetPrimaryText());
            Assert.Equal("dispatch_denied", body.RootElement.GetProperty("kind").GetString());
            Assert.False(body.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
        }
        ProviderMessageProtocol.Validate(result.CompletionMessages);
    }

    [Theory]
    [InlineData("missing-id")]
    [InlineData("duplicate-id")]
    [InlineData("declaration-mismatch")]
    [InlineData("non-assistant")]
    public void InvalidDeclarationIdentity_IsNotRepairedIntoAFakeClosedBatch(string defect)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        ToolCall call = new("call", AgentDecisionProtocol.ToolId, DecisionProtocolFixture.Envelope());
        ToolCall[] calls = defect switch
        {
            "missing-id" => [call with { CallId = "" }],
            "duplicate-id" => [call, call],
            _ => [call]
        };
        ModelCompletionResponse response = DecisionProtocolFixture.Completion(calls);
        if (defect == "declaration-mismatch") response = response with
        { AssistantMessage = response.AssistantMessage! with { ToolCalls = [call with { CallId = "different" }] } };
        if (defect == "non-assistant") response = response with
        { AssistantMessage = response.AssistantMessage! with { Role = MessageRole.User } };

        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request), response);
        Assert.False(result.ProtocolClosed);
        Assert.Null(result.Candidate);
        Assert.Empty(result.CompletionMessages);
    }

    [Theory]
    [InlineData("unknown-action")]
    [InlineData("payload-schema")]
    [InlineData("unknown-source")]
    [InlineData("missing-source")]
    [InlineData("duplicate-source")]
    [InlineData("missing-dependency")]
    [InlineData("cycle")]
    [InlineData("duplicate-key")]
    [InlineData("additional-field")]
    [InlineData("duplicate-json-property")]
    public void InvalidEnvelope_ProducesActualDenial_WithoutLosingCallIdentity(string defect)
    {
        JsonObject root = JsonNode.Parse(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")))!.AsObject();
        JsonArray actions = root["actions"]!.AsArray();
        JsonObject action = actions[0]!.AsObject();
        switch (defect)
        {
            case "unknown-action": action["actionType"] = "not.registered"; break;
            case "payload-schema": action["payload"] = JsonNode.Parse("{\"value\":42}"); break;
            case "unknown-source": action["sourcePartIds"] = new JsonArray("foreign"); break;
            case "missing-source": action["sourcePartIds"] = new JsonArray(); break;
            case "duplicate-source": action["sourcePartIds"] = new JsonArray("p0", "p0"); break;
            case "missing-dependency": action["dependsOn"] = new JsonArray("missing"); break;
            case "cycle": action["dependsOn"] = new JsonArray("one"); break;
            case "duplicate-key": actions.Add(action.DeepClone()); break;
            case "additional-field": action["executeNow"] = true; break;
        }
        string json = root.ToJsonString();
        if (defect == "duplicate-json-property") json = json.Replace("\"value\":", "\"value\":\"first\",\"value\":", StringComparison.Ordinal);
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request),
            DecisionProtocolFixture.Completion(new ToolCall("exact-call", AgentDecisionProtocol.ToolId, json)));

        Assert.True(result.ProtocolClosed);
        Assert.Null(result.Candidate);
        Assert.Equal("decision.envelope.invalid", result.ErrorCode);
        Assert.Equal("exact-call", result.CompletionMessages[1].ToolCallId);
        Assert.Contains("dispatch_denied", result.CompletionMessages[1].GetPrimaryText());
        ProviderMessageProtocol.Validate(result.CompletionMessages);
    }

    [Fact]
    public void ReplyOnly_UsesAValidEnvelope_NotAFreeTextFallback()
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { Actions = [] };
        AgentDecisionRecord record = DecisionProtocolFixture.Record(request);
        DecisionResponseInterpretation valid = Interpret(request, record,
            DecisionProtocolFixture.Completion(new ToolCall("reply-call", AgentDecisionProtocol.ToolId, DecisionProtocolFixture.Envelope())));
        Assert.NotNull(valid.Candidate);
        Assert.Empty(valid.Candidate.Proposals);
        Assert.Equal(["Draft response"], valid.Candidate.ReplyDrafts);

        ModelCompletionResponse text = new(MultimodalMessageFactory.Text(MessageRole.Assistant, "plain text"), []);
        DecisionResponseInterpretation invalid = Interpret(request, record, text);
        Assert.Null(invalid.Candidate);
        Assert.NotNull(invalid.ErrorCode);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    [InlineData("unknown")]
    public void IncompleteCompletion_CannotRegisterAnOtherwiseValidEnvelope(string reason)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        ModelCompletionResponse response = DecisionProtocolFixture.Completion(new ToolCall("incomplete-call",
            AgentDecisionProtocol.ToolId, DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"))))
            with { StopReason = reason };
        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request), response);
        Assert.Null(result.Candidate);
        Assert.NotNull(result.ErrorCode);
        Assert.DoesNotContain(result.CompletionMessages, message => message.Role == MessageRole.Tool &&
            message.GetPrimaryText().Contains("proposal_registered", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitCompletedStopReason_AllowsAValidResponsesEnvelope()
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        ModelCompletionResponse response = DecisionProtocolFixture.Completion(new ToolCall("completed-call",
            AgentDecisionProtocol.ToolId, DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"))))
            with { StopReason = "completed" };
        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request), response);
        Assert.True(result.ProtocolClosed);
        Assert.NotNull(result.Candidate);
        Assert.Null(result.ErrorCode);
        Assert.Contains("proposal_registered", result.CompletionMessages[1].GetPrimaryText());
    }

    [Theory]
    [InlineData("{\"replyDrafts\":[],\"clarificationRequests\":[],\"actions\":[]}")]
    [InlineData("{\"replyDrafts\":[\"\"],\"clarificationRequests\":[],\"actions\":[]}")]
    [InlineData("{\"replyDrafts\":[\"   \"],\"clarificationRequests\":[],\"actions\":[]}")]
    [InlineData("{\"replyDrafts\":[],\"clarificationRequests\":[\"\\t\"],\"actions\":[]}")]
    public void EmptyOrWhitespaceOnlyDecision_IsRejected_NotRegistered(string json)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request),
            DecisionProtocolFixture.Completion(new ToolCall("empty-envelope", AgentDecisionProtocol.ToolId, json)));
        Assert.Null(result.Candidate);
        Assert.True(result.ProtocolClosed);
        Assert.NotNull(result.ErrorCode);
        Assert.Contains("dispatch_denied", result.CompletionMessages[1].GetPrimaryText());
        Assert.DoesNotContain("proposal_registered", result.CompletionMessages[1].GetPrimaryText());
    }

    [Theory]
    [InlineData("\"enum\":[9007199254740992]", "9007199254740992", true)]
    [InlineData("\"enum\":[9007199254740992]", "9007199254740993", false)]
    [InlineData("\"minimum\":9007199254740993", "9007199254740992", false)]
    [InlineData("\"minimum\":9007199254740993", "9007199254740993", true)]
    [InlineData("\"maximum\":9007199254740992", "9007199254740993", false)]
    [InlineData("\"maximum\":9007199254740992", "9007199254740992", true)]
    [InlineData("\"enum\":[9223372036854775807]", "9223372036854775806", false)]
    [InlineData("\"enum\":[9223372036854775807]", "9223372036854775807", true)]
    [InlineData("\"minimum\":9223372036854775807", "9223372036854775806", false)]
    [InlineData("\"maximum\":9223372036854775806", "9223372036854775807", false)]
    [InlineData("\"enum\":[0.1234567890123456789012345678]", "0.1234567890123456789012345679", false)]
    [InlineData("\"enum\":[0.1234567890123456789012345678]", "0.1234567890123456789012345678", true)]
    [InlineData("\"minimum\":0.1234567890123456789012345679", "0.1234567890123456789012345678", false)]
    [InlineData("\"maximum\":0.1234567890123456789012345678", "0.1234567890123456789012345679", false)]
    [InlineData("\"enum\":[9007199254740992]", "9007199254740992.0", true)]
    [InlineData("\"enum\":[9007199254740992]", "9.007199254740992e15", true)]
    public void NumericSchemaConstraints_AreExact_NotRoundedToDouble(string constraint, string value, bool allowed)
    {
        string schema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\"," + constraint +
            "}},\"required\":[\"value\"],\"additionalProperties\":false}";
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with
        { Actions = [DecisionProtocolFixture.Definition with { ParametersJsonSchema = schema }] };
        JsonObject envelope = JsonNode.Parse(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")))!.AsObject();
        envelope["actions"]![0]!["payload"]!["value"] = JsonNode.Parse(value);
        DecisionResponseInterpretation result = Interpret(request, DecisionProtocolFixture.Record(request),
            DecisionProtocolFixture.Completion(new ToolCall("numeric-call", AgentDecisionProtocol.ToolId, envelope.ToJsonString())));
        Assert.True(result.ProtocolClosed);
        if (allowed)
        {
            Assert.NotNull(result.Candidate);
            Assert.Null(result.ErrorCode);
            using JsonDocument payload = JsonDocument.Parse(Assert.Single(result.Candidate.Proposals).PayloadJson);
            Assert.Equal(value, payload.RootElement.GetProperty("value").GetRawText());
        }
        else
        {
            Assert.Null(result.Candidate);
            Assert.Equal("decision.envelope.invalid", result.ErrorCode);
            Assert.Contains("dispatch_denied", result.CompletionMessages[1].GetPrimaryText());
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("image")]
    [InlineData("binary")]
    [InlineData("structured")]
    [InlineData("file")]
    [InlineData("artifact")]
    public void FullPartFingerprint_ChangesWhenActualContentChanges(string kind)
    {
        AgentDecisionRequest first = DecisionProtocolFixture.Request(Part(kind, false),
            kind is "file" or "artifact" ? new string('A', 64) : null);
        AgentDecisionRequest second = first with
        {
            Input = first.Input with { Parts = [Part(kind, true)] },
            SourceParts = first.SourceParts.Select(x => x with
            { ImmutableContentSha256 = kind is "file" or "artifact" ? new string('B', 64) : null }).ToArray()
        };
        PreparedAgentDecision before = AgentDecisionIdentity.Prepare(first);
        PreparedAgentDecision after = AgentDecisionIdentity.Prepare(second);
        Assert.Equal(before.DecisionId, after.DecisionId);
        Assert.Equal(before.ThreadId, after.ThreadId);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
    }

    [Fact]
    public void StableIdentity_DoesNotChangeWhenSnapshotFenceChanges()
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        PreparedAgentDecision before = AgentDecisionIdentity.Prepare(request);
        PreparedAgentDecision after = AgentDecisionIdentity.Prepare(request with { ScopeSnapshotRef = "snapshot-2" });
        Assert.Equal(before.DecisionId, after.DecisionId);
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        PreparedAgentDecision otherScope = AgentDecisionIdentity.Prepare(request with
        { Key = request.Key with { Scope = request.Key.Scope with { ActorId = "another-actor" } } });
        Assert.NotEqual(before.DecisionId, otherScope.DecisionId);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("artifact")]
    public void ReferenceParts_RequireContentIdentity_NotOnlyPathOrName(string kind)
    {
        Assert.Throws<ArgumentException>(() => AgentDecisionIdentity.Prepare(DecisionProtocolFixture.Request(Part(kind, false))));
    }

    [Fact]
    public void ImageHashMismatch_AndUnknownPart_FailClosed()
    {
        Assert.Throws<ArgumentException>(() => AgentDecisionIdentity.Prepare(
            DecisionProtocolFixture.Request(new ImageMessagePart("image/png", [1, 2, 3]), new string('0', 64))));
        Assert.Throws<ArgumentException>(() => AgentDecisionIdentity.Prepare(
            DecisionProtocolFixture.Request(new UnknownPart("untrusted-content"))));
    }

    [Fact]
    public void ExplicitCodec_ClonesEveryPart_AndKeepsOpaqueContinuationSeparateFromVisibleText()
    {
        byte[] image = [1, 2, 3];
        byte[] binary = [4, 5, 6];
        MultimodalMessage original = new("message", MessageRole.Assistant,
            [new TextMessagePart("visible"), new ImageMessagePart("image/png", image, "picture"),
             new BinaryMessagePart("application/octet-stream", binary, "data", "synthetic"),
             new FileReferenceMessagePart("fixture://file", "file"),
             new ArtifactMessagePart(new("artifact", "fixture://artifact", "test", "display", "text/plain", 7), "ref"),
             new StructuredDataMessagePart("application/json", "{\"n\":1}")], DecisionProtocolFixture.Now)
        {
            ProviderContinuation = new("opaque-format", "configuration", "session", "thread", "message",
                "canonical-hash", "{\"encrypted\":\"synthetic-private-replay\"}", "response-id")
        };
        IReadOnlyList<MultimodalMessage> decoded = AgentDecisionProtocol.DeserializeMessages(
            AgentDecisionProtocol.SerializeMessages([original]));
        MultimodalMessage clone = Assert.Single(decoded);
        Assert.Equal(original.Parts.Select(x => x.GetType()), clone.Parts.Select(x => x.GetType()));
        Assert.Equal(original.ProviderContinuation.PayloadJson, clone.ProviderContinuation!.PayloadJson);
        Assert.Equal("response-id", clone.ProviderContinuation.ProviderResponseId);
        Assert.DoesNotContain("synthetic-private-replay", clone.GetPrimaryText());
        Assert.DoesNotContain("synthetic-private-replay", JsonSerializer.Serialize(clone));
        image[0] = 99;
        binary[0] = 99;
        Assert.Equal((byte)1, Assert.IsType<ImageMessagePart>(clone.Parts[1]).Data[0]);
        Assert.Equal((byte)4, Assert.IsType<BinaryMessagePart>(clone.Parts[2]).Data[0]);
    }

    [Theory]
    [InlineData("{\"type\":\"object\",\"allOf\":[]}")]
    [InlineData("{\"type\":\"object\",\"$ref\":\"external\"}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\",\"pattern\":\".*\"}}}")]
    public void UnsupportedSchemaVocabulary_IsNotSilentlyClaimedAsEnforced(string schema)
    {
        AgentDecisionActionDefinition action = DecisionProtocolFixture.Definition with { ParametersJsonSchema = schema };
        Assert.Throws<ArgumentException>(() => AgentDecisionProtocol.CreateTool([action]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankRequiredPropertyName_IsRejectedAtSchemaRegistration(string requiredName)
    {
        string schema = JsonSerializer.Serialize(new
        {
            type = "object", properties = new { value = new { type = "string" } },
            required = new[] { requiredName }, additionalProperties = false
        });
        AgentDecisionActionDefinition action = DecisionProtocolFixture.Definition with { ParametersJsonSchema = schema };
        Assert.Throws<ArgumentException>(() => AgentDecisionProtocol.CreateTool([action]));
    }

    private static DecisionResponseInterpretation Interpret(AgentDecisionRequest request, AgentDecisionRecord record,
        ModelCompletionResponse response) => AgentDecisionProtocol.Interpret(request, record, response, DefaultToolArgumentValidator.Instance);

    private static MessagePart Part(string kind, bool changed) => kind switch
    {
        "text" => new TextMessagePart(changed ? "second" : "first"),
        "image" => new ImageMessagePart("image/png", changed ? [2] : [1], "same-name"),
        "binary" => new BinaryMessagePart("application/octet-stream", changed ? [2] : [1], "same-name"),
        "structured" => new StructuredDataMessagePart("application/json", changed ? "{\"n\":2}" : "{\"n\":1}"),
        "file" => new FileReferenceMessagePart("fixture://same-file", "same description"),
        "artifact" => new ArtifactMessagePart(new("same-id", "fixture://same-artifact")),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed record UnknownPart(string Content) : MessagePart("unknown");
}

internal static class DecisionProtocolFixture
{
    internal static readonly DateTimeOffset Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    internal static readonly AgentDecisionActionDefinition Definition = new("demo.action", "1", "Synthetic Host proposal",
        "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}},\"required\":[\"value\"],\"additionalProperties\":false}");

    internal static AgentDecisionRequest Request(MessagePart? part = null, string? contentHash = null)
    {
        AgentProfile agent = AgentProfile.CreateBasic("decision-agent", "Decision", "Propose only.");
        return new(new(new("host", "actor", "conversation", agent.AgentId), "input", 1), "snapshot-1", agent,
            new("source-message", MessageRole.User, [part ?? new TextMessagePart("Synthetic request")], Now),
            [new("p0", 0, part is null or TextMessagePart ? AgentDecisionSourceKind.UserInstruction : AgentDecisionSourceKind.UserAttachment, contentHash)],
            [Definition], "Return one proposal envelope.");
    }

    internal static AgentDecisionRecord Record(AgentDecisionRequest request)
    {
        PreparedAgentDecision prepared = AgentDecisionIdentity.Prepare(request);
        return new(request.Key, prepared.DecisionId, prepared.Fingerprint, request.ScopeSnapshotRef,
            2, AgentDecisionState.Sampling, 1, 1, prepared.SessionId, prepared.ThreadId,
            null, [], null, false, null, Now, Now);
    }

    internal static object Action(string key, string[]? dependsOn = null) => new
    {
        proposalKey = key, actionType = "demo.action", payload = new { value = "synthetic" },
        sourcePartIds = new[] { "p0" }, dependsOn = dependsOn ?? [], constraints = new[] { "No target effect before acceptance." }
    };

    internal static string Envelope(params object[] actions) => JsonSerializer.Serialize(new
    { replyDrafts = new[] { "Draft response" }, clarificationRequests = Array.Empty<string>(), actions });

    internal static ModelCompletionResponse Completion(params ToolCall[] calls) => new(
        new("assistant", MessageRole.Assistant, [new TextMessagePart("")], Now, "Decision", ToolCalls: calls), calls, "tool_calls");

    internal static ModelCompletionRequest ModelRequest(AgentDecisionRequest request, AgentDecisionRecord record,
        IReadOnlyList<MultimodalMessage>? messages = null)
    {
        IReadOnlyList<MultimodalMessage> input = messages ??
            [new("system", MessageRole.System, [new TextMessagePart(request.Agent.SystemPrompt)], Now), request.Input];
        SessionDescriptor session = new(record.DecisionSessionId, request.Agent.AgentId, Now);
        ConversationThread thread = new(record.DecisionThreadId, session.SessionId, request.Agent.AgentId,
            ConversationThreadStatus.Active, Now, Now);
        return new(session, thread, request.Agent, null, input, new(input, [], input), [],
            [AgentDecisionProtocol.CreateTool(request.Actions)], 1);
    }
}
