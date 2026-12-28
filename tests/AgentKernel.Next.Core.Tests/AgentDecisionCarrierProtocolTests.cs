using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentDecisionCarrierProtocolTests
{
    private static readonly AgentDecisionCarrierKind[] TextCarriers =
        [AgentDecisionCarrierKind.StrictTextResponse, AgentDecisionCarrierKind.StructuredResponse];

    [Theory]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse)]
    public void SameEnvelope_ProducesSameCandidateAsFunctionCarrier(AgentDecisionCarrierKind carrier)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionRecord functionRecord = DecisionProtocolFixture.Record(request);
        string envelope = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("first"),
            DecisionProtocolFixture.Action("second", dependsOn: ["first"]));
        DecisionResponseInterpretation function = Interpret(request, functionRecord,
            DecisionProtocolFixture.Completion(new ToolCall("actual-provider-call", AgentDecisionProtocol.ToolId, envelope)));

        DecisionResponseInterpretation text = Interpret(request, functionRecord with { CarrierKind = carrier }, TextCompletion(envelope));

        Assert.NotNull(function.Candidate);
        Assert.NotNull(text.Candidate);
        Assert.Null(text.ErrorCode);
        Assert.True(text.ProtocolClosed);
        Assert.Equal(JsonSerializer.Serialize(function.Candidate), JsonSerializer.Serialize(text.Candidate));
        Assert.Single(text.CompletionMessages);
        AssertNoSyntheticToolFrames(text);
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse)]
    public void WholeTextBodyIncludingLegalWhitespace_IsPreservedExactly(AgentDecisionCarrierKind carrier)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        string body = " \r\n\t" + DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")) + "\n\t ";
        ModelCompletionResponse response = TextCompletion(body);

        DecisionResponseInterpretation result = Interpret(request, Record(request, carrier), response);

        Assert.NotNull(result.Candidate);
        Assert.True(result.ProtocolClosed);
        MultimodalMessage preserved = Assert.Single(result.CompletionMessages);
        Assert.Equal(response.AssistantMessage!.MessageId, preserved.MessageId);
        Assert.Equal(response.AssistantMessage.CreatedAtUtc, preserved.CreatedAtUtc);
        Assert.Equal(body, Assert.IsType<TextMessagePart>(Assert.Single(preserved.Parts)).Text);
        AssertNoSyntheticToolFrames(result);
        ProviderMessageProtocol.Validate(result.CompletionMessages);
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, false)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, true)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, false)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, true)]
    public void ReplyOrClarificationOnly_StillRequiresAValidEnvelope(AgentDecisionCarrierKind carrier, bool clarification)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with { Actions = [] };
        string body = JsonSerializer.Serialize(new
        {
            replyDrafts = clarification ? Array.Empty<string>() : ["Draft response"],
            clarificationRequests = clarification ? new[] { "Which synthetic item?" } : [],
            actions = Array.Empty<object>()
        });

        DecisionResponseInterpretation result = Interpret(request, Record(request, carrier), TextCompletion(body));

        Assert.NotNull(result.Candidate);
        Assert.True(result.ProtocolClosed);
        Assert.Null(result.ErrorCode);
        Assert.Empty(result.Candidate.Proposals);
        Assert.Equal(clarification ? 0 : 1, result.Candidate.ReplyDrafts.Count);
        Assert.Equal(clarification ? 1 : 0, result.Candidate.ClarificationRequests.Count);
        Assert.Single(result.CompletionMessages);
        AssertNoSyntheticToolFrames(result);
    }

    public static IEnumerable<object[]> MalformedEnvelopeCases()
    {
        string valid = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"));
        (string Name, string Body)[] cases =
        [
            ("empty-body", ""),
            ("whitespace-only", " \r\n\t"),
            ("natural-language", "I have accepted this request."),
            ("code-fence", "```json\n" + valid + "\n```"),
            ("leading-explanation", "Here is the decision:\n" + valid),
            ("trailing-explanation", valid + "\nThat is the decision."),
            ("multiple-json-values", valid + "\n" + valid),
            ("root-array", "[" + valid + "]"),
            ("root-string-containing-json", JsonSerializer.Serialize(valid)),
            ("root-null", "null"),
            ("root-number", "12"),
            ("missing-envelope-properties", "{}"),
            ("duplicate-root-property", valid.Replace("\"replyDrafts\":", "\"replyDrafts\":[\"first\"],\"replyDrafts\":", StringComparison.Ordinal)),
            ("duplicate-nested-property", valid.Replace("\"value\":", "\"value\":\"first\",\"value\":", StringComparison.Ordinal)),
            ("extra-root-property", valid.Insert(valid.Length - 1, ",\"executeNow\":true")),
            ("empty-decision", "{\"replyDrafts\":[],\"clarificationRequests\":[],\"actions\":[]}"),
            ("empty-reply", "{\"replyDrafts\":[\"\"],\"clarificationRequests\":[],\"actions\":[]}"),
            ("blank-reply", "{\"replyDrafts\":[\" \\t\"],\"clarificationRequests\":[],\"actions\":[]}"),
            ("blank-clarification", "{\"replyDrafts\":[],\"clarificationRequests\":[\"\\n\"],\"actions\":[]}")
        ];
        foreach (AgentDecisionCarrierKind carrier in TextCarriers)
            foreach ((string name, string body) in cases)
                yield return [carrier, name, body];
    }

    [Theory]
    [MemberData(nameof(MalformedEnvelopeCases))]
    public void MalformedEnvelope_IsNotExtractedOrSilentlyDowngraded(
        AgentDecisionCarrierKind carrier, string defect, string body)
    {
        Assert.False(string.IsNullOrEmpty(defect));
        AgentDecisionRequest request = DecisionProtocolFixture.Request();

        DecisionResponseInterpretation result = Interpret(request, Record(request, carrier), TextCompletion(body));

        Assert.Null(result.Candidate);
        Assert.True(result.ProtocolClosed);
        Assert.Equal("decision.envelope.invalid", result.ErrorCode);
        Assert.Equal(body, Assert.IsType<TextMessagePart>(Assert.Single(Assert.Single(result.CompletionMessages).Parts)).Text);
        AssertNoSyntheticToolFrames(result);
    }

    public static IEnumerable<object[]> InvalidSemanticsCases()
    {
        string[] defects = ["unknown-action", "payload-type", "payload-required", "payload-additional",
            "unknown-source", "missing-source", "duplicate-source", "missing-dependency", "self-cycle",
            "cycle", "duplicate-dependency", "duplicate-proposal-key", "additional-action-property"];
        foreach (AgentDecisionCarrierKind carrier in TextCarriers)
            foreach (string defect in defects)
                yield return [carrier, defect];
    }

    [Theory]
    [MemberData(nameof(InvalidSemanticsCases))]
    public void SourceSchemaAndDependencyChecks_AreSharedWithFunctionCarrier(AgentDecisionCarrierKind carrier, string defect)
    {
        JsonObject envelope = JsonNode.Parse(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")))!.AsObject();
        JsonArray actions = envelope["actions"]!.AsArray();
        JsonObject action = actions[0]!.AsObject();
        switch (defect)
        {
            case "unknown-action": action["actionType"] = "not.registered"; break;
            case "payload-type": action["payload"]!["value"] = 42; break;
            case "payload-required": action["payload"] = new JsonObject(); break;
            case "payload-additional": action["payload"]!["executeNow"] = true; break;
            case "unknown-source": action["sourcePartIds"] = new JsonArray("foreign-source"); break;
            case "missing-source": action["sourcePartIds"] = new JsonArray(); break;
            case "duplicate-source": action["sourcePartIds"] = new JsonArray("p0", "p0"); break;
            case "missing-dependency": action["dependsOn"] = new JsonArray("nonexistent"); break;
            case "self-cycle": action["dependsOn"] = new JsonArray("one"); break;
            case "cycle":
                action["dependsOn"] = new JsonArray("two");
                JsonObject second = action.DeepClone().AsObject();
                second["proposalKey"] = "two";
                second["dependsOn"] = new JsonArray("one");
                actions.Add(second);
                break;
            case "duplicate-dependency":
                action["dependsOn"] = new JsonArray("two", "two");
                JsonObject independent = action.DeepClone().AsObject();
                independent["proposalKey"] = "two";
                independent["dependsOn"] = new JsonArray();
                actions.Add(independent);
                break;
            case "duplicate-proposal-key": actions.Add(action.DeepClone()); break;
            case "additional-action-property": action["executeNow"] = true; break;
        }
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionRecord original = DecisionProtocolFixture.Record(request);
        string body = envelope.ToJsonString();
        DecisionResponseInterpretation function = Interpret(request, original,
            DecisionProtocolFixture.Completion(new ToolCall("rejected-call", AgentDecisionProtocol.ToolId, body)));

        DecisionResponseInterpretation text = Interpret(request, original with { CarrierKind = carrier }, TextCompletion(body));

        Assert.Null(function.Candidate);
        Assert.Null(text.Candidate);
        Assert.True(text.ProtocolClosed);
        Assert.Equal("decision.envelope.invalid", text.ErrorCode);
        Assert.Equal(function.ErrorCode, text.ErrorCode);
        AssertNoSyntheticToolFrames(text);
    }

    public static IEnumerable<object?[]> IncompleteStopReasons()
    {
        string?[] reasons = [null, "", "length", "content_filter", "unknown", "tool_calls", "completed", "decision.provider_stop_other"];
        foreach (AgentDecisionCarrierKind carrier in TextCarriers)
            foreach (string? reason in reasons)
                yield return [carrier, reason];
    }

    [Theory]
    [MemberData(nameof(IncompleteStopReasons))]
    public void TextCarrier_RequiresAnExplicitStopEvenWhenBodyIsValid(AgentDecisionCarrierKind carrier, string? reason)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();

        DecisionResponseInterpretation result = Interpret(request, Record(request, carrier),
            TextCompletion(DecisionProtocolFixture.Envelope()) with { StopReason = reason });

        Assert.Null(result.Candidate);
        Assert.False(result.ProtocolClosed);
        Assert.NotNull(result.ErrorCode);
        AssertNoSyntheticToolFrames(result);
    }

    public static IEnumerable<object[]> InvalidWireCases()
    {
        string[] defects = ["response-call", "assistant-call", "both-have-call", "tool-call-id", "private-continuation",
            "no-parts", "multiple-text-parts", "text-and-structured", "structured-only", "user-role", "no-assistant"];
        foreach (AgentDecisionCarrierKind carrier in TextCarriers)
            foreach (string defect in defects)
                yield return [carrier, defect];
    }

    [Theory]
    [MemberData(nameof(InvalidWireCases))]
    public void UnexpectedCallsPartsAndPrivateState_AreNotCoercedIntoTextCarrier(AgentDecisionCarrierKind carrier, string defect)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AgentDecisionRecord record = Record(request, carrier);
        string body = DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"));
        ModelCompletionResponse response = TextCompletion(body);
        MultimodalMessage assistant = response.AssistantMessage!;
        ToolCall[] calls = [new("must-not-execute", "synthetic.effect", "{}")];
        switch (defect)
        {
            case "response-call": response = response with { ToolCalls = calls }; break;
            case "assistant-call": response = response with { AssistantMessage = assistant with { ToolCalls = calls } }; break;
            case "both-have-call": response = response with { ToolCalls = calls, AssistantMessage = assistant with { ToolCalls = calls } }; break;
            case "tool-call-id": response = response with { AssistantMessage = assistant with { ToolCallId = "unrelated-output" } }; break;
            case "private-continuation":
                response = response with
                {
                    AssistantMessage = assistant with
                    {
                        ProviderContinuation = new("synthetic-private-format", "configuration", record.DecisionSessionId,
                            record.DecisionThreadId, assistant.MessageId, "canonical-hash", "{\"opaque\":\"synthetic\"}")
                    }
                };
                break;
            case "no-parts": response = response with { AssistantMessage = assistant with { Parts = [] } }; break;
            case "multiple-text-parts":
                response = response with { AssistantMessage = assistant with { Parts = [new TextMessagePart(body), new TextMessagePart("")] } };
                break;
            case "text-and-structured":
                response = response with { AssistantMessage = assistant with { Parts = [new TextMessagePart(body), new StructuredDataMessagePart("application/json", "{}")] } };
                break;
            case "structured-only":
                response = response with { AssistantMessage = assistant with { Parts = [new StructuredDataMessagePart("application/json", body)] } };
                break;
            case "user-role": response = response with { AssistantMessage = assistant with { Role = MessageRole.User } }; break;
            case "no-assistant": response = response with { AssistantMessage = null }; break;
        }

        DecisionResponseInterpretation result = Interpret(request, record, response);

        Assert.Null(result.Candidate);
        Assert.False(result.ProtocolClosed);
        Assert.NotNull(result.ErrorCode);
        AssertNoSyntheticToolFrames(result);
    }

    public static IEnumerable<object[]> ExactNumberCases()
    {
        (string Constraint, string Value, bool Accepted)[] cases =
        [
            ("\"enum\":[9007199254740992]", "9007199254740992", true),
            ("\"enum\":[9007199254740992]", "9007199254740993", false),
            ("\"minimum\":9007199254740993", "9007199254740992", false),
            ("\"minimum\":9007199254740993", "9007199254740993", true),
            ("\"maximum\":9223372036854775806", "9223372036854775807", false),
            ("\"enum\":[9223372036854775807]", "9223372036854775807", true),
            ("\"enum\":[0.1234567890123456789012345678]", "0.1234567890123456789012345679", false),
            ("\"enum\":[0.1234567890123456789012345678]", "0.1234567890123456789012345678", true),
            ("\"minimum\":0.1234567890123456789012345679", "0.1234567890123456789012345678", false),
            ("\"maximum\":0.1234567890123456789012345678", "0.1234567890123456789012345679", false),
            ("\"enum\":[9007199254740992]", "9007199254740992.0", true),
            ("\"enum\":[9007199254740992]", "9.007199254740992e15", true)
        ];
        foreach (AgentDecisionCarrierKind carrier in TextCarriers)
            foreach ((string constraint, string value, bool accepted) in cases)
                yield return [carrier, constraint, value, accepted];
    }

    [Theory]
    [MemberData(nameof(ExactNumberCases))]
    public void NumericValidation_RemainsExactAcrossCarriers(
        AgentDecisionCarrierKind carrier, string constraint, string value, bool accepted)
    {
        string schema = "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"number\"," + constraint +
            "}},\"required\":[\"value\"],\"additionalProperties\":false}";
        AgentDecisionRequest request = DecisionProtocolFixture.Request() with
        { Actions = [DecisionProtocolFixture.Definition with { ParametersJsonSchema = schema }] };
        JsonObject envelope = JsonNode.Parse(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one")))!.AsObject();
        envelope["actions"]![0]!["payload"]!["value"] = JsonNode.Parse(value);
        AgentDecisionRecord record = DecisionProtocolFixture.Record(request);
        string body = envelope.ToJsonString();
        DecisionResponseInterpretation function = Interpret(request, record,
            DecisionProtocolFixture.Completion(new ToolCall("numeric-function", AgentDecisionProtocol.ToolId, body)));

        DecisionResponseInterpretation text = Interpret(request, record with { CarrierKind = carrier }, TextCompletion(body));

        Assert.True(text.ProtocolClosed);
        Assert.Equal(accepted, text.Candidate is not null);
        Assert.Equal(function.Candidate is not null, text.Candidate is not null);
        if (accepted)
        {
            Assert.Null(text.ErrorCode);
            using JsonDocument payload = JsonDocument.Parse(Assert.Single(text.Candidate!.Proposals).PayloadJson);
            Assert.Equal(value, payload.RootElement.GetProperty("value").GetRawText());
            Assert.Equal(JsonSerializer.Serialize(function.Candidate), JsonSerializer.Serialize(text.Candidate));
        }
        else
        {
            Assert.Equal("decision.envelope.invalid", text.ErrorCode);
        }
        AssertNoSyntheticToolFrames(text);
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse)]
    public void CustomAllowAllValidator_CannotBypassTextCarrierContract(AgentDecisionCarrierKind carrier)
    {
        AgentDecisionRequest request = DecisionProtocolFixture.Request();
        AllowAllValidator validator = new();

        DecisionResponseInterpretation result = AgentDecisionProtocol.Interpret(request, Record(request, carrier),
            TextCompletion(DecisionProtocolFixture.Envelope(DecisionProtocolFixture.Action("one"))), validator);

        Assert.Null(result.Candidate);
        Assert.NotNull(result.ErrorCode);
        AssertNoSyntheticToolFrames(result);
    }

    private static AgentDecisionRecord Record(AgentDecisionRequest request, AgentDecisionCarrierKind carrier) =>
        DecisionProtocolFixture.Record(request) with { CarrierKind = carrier, CarrierVersion = 1 };

    private static ModelCompletionResponse TextCompletion(string body) => new(
        new("text-assistant", MessageRole.Assistant, [new TextMessagePart(body)], DecisionProtocolFixture.Now, "Decision"), [], "stop");

    private static DecisionResponseInterpretation Interpret(AgentDecisionRequest request, AgentDecisionRecord record,
        ModelCompletionResponse response) => AgentDecisionProtocol.Interpret(request, record, response, DefaultToolArgumentValidator.Instance);

    private static void AssertNoSyntheticToolFrames(DecisionResponseInterpretation result)
    {
        Assert.All(result.CompletionMessages, message =>
        {
            Assert.Equal(MessageRole.Assistant, message.Role);
            Assert.Null(message.ToolCallId);
            Assert.Empty(message.ToolCalls ?? []);
        });
    }

    private sealed class AllowAllValidator : IToolArgumentValidator
    {
        public ToolArgumentValidationResult Validate(ToolDefinition definition, ToolCall call) => ToolArgumentValidationResult.Valid();
    }
}
