using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionCarrierRuntimeTests
{
    private const string FormatPrivateValue = "PRIVATE_FORMAT_VALUE_7263";
    private const string FormatPrivateProperty = "private_format_property_7263";

    [Fact]
    public async Task FormatFeedback_MalformedThenArgumentsWrapperExhaustsBudgetAndKeepsActualCallReceipts()
    {
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(true,
            [FunctionResponse(FormatDefect("malformed"), "original-call-1"),
             FunctionResponse(FormatDefect("wrapper"), "original-call-2"),
             FunctionResponse(ValidationEnvelope(SourceValue), "never-consumed-call-3")],
            toolCalling: true, candidateValidator: validator);
        AgentDecisionRequest request = ValidationRequest() with { RequestedCarrier = AgentDecisionCarrierKind.FunctionCall };

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        AgentDecisionRecord persisted = (await f.Store.GetAsync(request.Key))!;
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request with { RequestedCarrier = AgentDecisionCarrierKind.StructuredResponse });

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Equal("decision.envelope.invalid", result.Code);
        Assert.Equal(AgentDecisionOutcome.Rejected, retry.Outcome);
        Assert.Equal(result.Snapshot!.Version, retry.Snapshot!.Version);
        Assert.Equal(AgentDecisionCarrierKind.FunctionCall, retry.Snapshot.CarrierKind);
        Assert.Equal(2, retry.Snapshot.InvocationCount);
        Assert.Equal(2, retry.Snapshot.InvocationLimit);
        Assert.Null(retry.Snapshot.Candidate);
        Assert.True(retry.Snapshot.ProtocolClosed);
        Assert.Empty(validator.Seen);
        Assert.Empty(retry.Snapshot.Validation!.Attempts);
        Assert.Equal(2, f.Handler.Bodies.Count);
        Assert.Equal(1, f.Handler.RemainingCount);
        Assert.Equal(JsonSerializer.Serialize(persisted), JsonSerializer.Serialize(await f.Store.GetAsync(request.Key)));
        AssertFormatRepairNotice(f.Invocations.Requests[1], "decision.format.malformed_json");

        IReadOnlyList<MultimodalMessage> closed = AgentDecisionProtocol.DeserializeMessages(persisted.ProtocolStateJson!);
        ProviderMessageProtocol.Validate(closed);
        MultimodalMessage[] receipts = closed.Where(m => m.Role == MessageRole.Tool).ToArray();
        Assert.Equal(new[] { "original-call-1", "original-call-2" }, receipts.Select(m => m.ToolCallId));
        Assert.Equal(new[] { "original-call-1", "original-call-2" }, closed.Where(m => m.Role == MessageRole.Assistant)
            .SelectMany(m => m.ToolCalls ?? []).Select(c => c.CallId));
        foreach (MultimodalMessage receipt in receipts)
        {
            using JsonDocument json = JsonDocument.Parse(receipt.GetPrimaryText());
            Assert.Equal("dispatch_denied", json.RootElement.GetProperty("kind").GetString());
            Assert.Equal("decision.envelope.invalid", json.RootElement.GetProperty("code").GetString());
            Assert.False(json.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
            Assert.Empty(json.RootElement.GetProperty("proposalIds").EnumerateArray());
        }
        using JsonDocument secondWire = JsonDocument.Parse(f.Handler.Bodies[1]);
        JsonElement wireReceipt = Assert.Single(secondWire.RootElement.GetProperty("messages").EnumerateArray(), m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal("original-call-1", wireReceipt.GetProperty("tool_call_id").GetString());
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("malformed", "decision.format.malformed_json", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("wrapper", "decision.format.unexpected_arguments_wrapper", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("invalid-envelope", "decision.format.invalid_envelope", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("malformed", "decision.format.malformed_json", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("wrapper", "decision.format.unexpected_arguments_wrapper", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("invalid-envelope", "decision.format.invalid_envelope", AgentDecisionCarrierKind.StructuredResponse)]
    public async Task FormatFeedback_OneCorrectionUsesFixedSanitizedHintAndCompleteValidation(
        string defect, string code, AgentDecisionCarrierKind carrier)
    {
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(true,
            [CarrierResponse(carrier, FormatDefect(defect), 1), CarrierResponse(carrier, ValidationEnvelope(SourceValue), 2)],
            toolCalling: true, candidateValidator: validator);
        AgentDecisionRequest request = ValidationRequest() with { RequestedCarrier = carrier };

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionState.AwaitingHost, result.Snapshot!.State);
        Assert.Equal(carrier, result.Snapshot.CarrierKind);
        Assert.Equal(2, result.Snapshot.InvocationCount);
        Assert.Equal(2, f.Handler.Bodies.Count);
        Assert.Equal(SourceValue, ProposalValue(result.Snapshot.Candidate!));
        Assert.Equal(2, Assert.Single(validator.Seen).InvocationOrdinal);
        Assert.Equal(AgentDecisionValidationDisposition.Ready, Assert.Single(result.Snapshot.Validation!.Attempts).Disposition);
        AssertFormatRepairNotice(f.Invocations.Requests[1], code);
        if (carrier == AgentDecisionCarrierKind.StructuredResponse)
            Assert.All(f.Handler.Bodies, body => AssertTextWire(body, structured: true));
        else Assert.All(f.Invocations.Requests, invocation => Assert.Single(invocation.AvailableTools));
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(2, f.Handler.Bodies.Count);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, false)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, false)]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, true)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, true)]
    public async Task FormatCorrection_StillRequiresFullLocalAndHostValidation(AgentDecisionCarrierKind carrier, bool hostFailure)
    {
        string invalidCorrection;
        if (hostFailure) invalidCorrection = ValidationEnvelope(WrongValue);
        else
        {
            JsonNode envelope = JsonNode.Parse(ValidationEnvelope(SourceValue))!;
            envelope["actions"]![0]!["payload"]!["value"] = 42;
            invalidCorrection = envelope.ToJsonString();
        }
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(true,
            [CarrierResponse(carrier, FormatDefect("wrapper"), 1), CarrierResponse(carrier, invalidCorrection, 2),
             CarrierResponse(carrier, ValidationEnvelope(SourceValue), 3)],
            toolCalling: true, candidateValidator: validator);

        AgentDecisionResult result = await f.Kernel.DecideAsync(ValidationRequest() with { RequestedCarrier = carrier });

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Null(result.Snapshot!.Candidate);
        Assert.Equal(2, result.Snapshot.InvocationCount);
        Assert.Equal(hostFailure ? 1 : 0, validator.Seen.Count);
        if (hostFailure)
            Assert.Equal(AgentDecisionValidationDisposition.Correctable, Assert.Single(result.Snapshot.Validation!.Attempts).Disposition);
        else Assert.Equal("decision.envelope.invalid", result.Code);
        AssertFormatRepairNotice(f.Invocations.Requests[1], "decision.format.unexpected_arguments_wrapper");
        Assert.Equal(1, f.Handler.RemainingCount);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse)]
    public async Task UnknownProviderTransport_IsNotFormatRepairAndNeverSwitchesCarrier(AgentDecisionCarrierKind carrier)
    {
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(true,
            ["not-provider-json", CarrierResponse(carrier, ValidationEnvelope(SourceValue), 2)],
            toolCalling: true, candidateValidator: validator);
        AgentDecisionRequest request = ValidationRequest() with { RequestedCarrier = carrier };

        AgentDecisionResult first = await f.Kernel.DecideAsync(request);
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request with
        {
            RequestedCarrier = carrier == AgentDecisionCarrierKind.FunctionCall
                ? AgentDecisionCarrierKind.StructuredResponse : AgentDecisionCarrierKind.FunctionCall
        });

        Assert.Equal(AgentDecisionOutcome.Unknown, first.Outcome);
        Assert.Equal("decision.invocation_outcome_unknown", first.Code);
        Assert.Equal(AgentDecisionOutcome.Unknown, retry.Outcome);
        Assert.Equal(first.Snapshot!.Version, retry.Snapshot!.Version);
        Assert.Equal(carrier, retry.Snapshot.CarrierKind);
        Assert.Equal(1, retry.Snapshot.InvocationCount);
        Assert.Null(retry.Snapshot.Candidate);
        Assert.Empty(validator.Seen);
        Assert.Single(f.Handler.Bodies);
        Assert.Single(f.Invocations.Requests);
        Assert.Equal(1, f.Handler.RemainingCount);
        await f.AssertNoExecutionAsync();
    }

    private static string FormatDefect(string defect) => defect switch
    {
        "malformed" => "{\"replyDrafts\":[\"" + FormatPrivateValue + "\"],",
        "wrapper" => JsonSerializer.Serialize(new { arguments = ValidationEnvelope(SourceValue) }),
        "invalid-envelope" => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [FormatPrivateProperty] = FormatPrivateValue,
            ["replyDrafts"] = new[] { "Draft" }, ["clarificationRequests"] = Array.Empty<string>(), ["actions"] = Array.Empty<object>()
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(defect))
    };

    private static void AssertFormatRepairNotice(ModelCompletionRequest correction, string code)
    {
        MultimodalMessage notice = correction.Messages.Last();
        Assert.Equal(MessageRole.User, notice.Role);
        string text = notice.GetPrimaryText();
        Assert.Contains(code, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FormatPrivateValue, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FormatPrivateProperty, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SourceValue, text, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonException", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BytePositionInLine", text, StringComparison.Ordinal);
        Assert.DoesNotContain("LineNumber", text, StringComparison.Ordinal);
    }
}
