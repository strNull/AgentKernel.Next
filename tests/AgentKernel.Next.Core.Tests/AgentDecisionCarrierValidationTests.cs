using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionCarrierRuntimeTests
{
    private const string SourceValue = "original Ω";
    private const string WrongValue = "uncited value";
    private static readonly AgentDecisionValidationProfile ValidationProfile = new("source-binding", "v1");

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, false)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, false)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, false)]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, true)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, true)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, true)]
    public async Task Validation_SealsOnlyAnOriginalSourceBoundCandidateOnTheFrozenCarrier(
        AgentDecisionCarrierKind carrier, bool needsCorrection)
    {
        string first = ValidationEnvelope(needsCorrection ? WrongValue : SourceValue);
        string[] responses = needsCorrection
            ? [CarrierResponse(carrier, first, 1), CarrierResponse(carrier, ValidationEnvelope(SourceValue), 2)]
            : [CarrierResponse(carrier, first, 1)];
        var validator = new OriginalSourceValidator();
        await using Fixture f = await ValidationFixture(carrier, responses, validator);
        AgentDecisionRequest request = ValidationRequest();

        AgentDecisionSnapshot snapshot = Assert.IsType<AgentDecisionSnapshot>((await f.Kernel.DecideAsync(request)).Snapshot);

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(carrier, snapshot.CarrierKind);
        Assert.True(snapshot.ProtocolClosed);
        Assert.Empty(snapshot.HostReceipts);
        Assert.Equal(SourceValue, ProposalValue(snapshot.Candidate!));
        var attempts = snapshot.Validation!.Attempts;
        Assert.Equal(ValidationProfile, snapshot.Validation.Profile);
        Assert.Equal(responses.Length, snapshot.InvocationCount);
        Assert.Equal(responses.Length, validator.Seen.Count);
        Assert.Equal(responses.Length, attempts.Count);
        Assert.Equal(responses.Length, f.Handler.Bodies.Count);
        Assert.Equal(AgentDecisionValidationDisposition.Ready, attempts[^1].Disposition);
        Assert.All(validator.Seen, context =>
        {
            Assert.Equal(request.Key, context.Key);
            Assert.Equal(request.ScopeSnapshotRef, context.ScopeSnapshotRef);
            Assert.Equal(snapshot.RequestFingerprint, context.RequestFingerprint);
            Assert.Equal(snapshot.DecisionId, context.DecisionId);
            Assert.Equal("p0", Assert.Single(context.SourceParts).PartId);
            Assert.Equal("demo.action", Assert.Single(context.Actions).ActionType);
            Assert.Equal(AgentDecisionProtocol.SerializeMessages([request.Input]),
                AgentDecisionProtocol.SerializeMessages([context.Input]));
        });
        for (int i = 0; i < attempts.Count; i++)
        {
            Assert.Equal(i + 1, attempts[i].InvocationOrdinal);
            Assert.Equal(validator.Seen[i].CandidateDigest, attempts[i].CandidateDigest);
            using JsonDocument wire = JsonDocument.Parse(f.Handler.Bodies[i]);
            JsonElement messages = wire.RootElement.GetProperty("messages");
            ModelCompletionRequest invocation = f.Invocations.Requests[i];
            Assert.Equal(f.Invocations.Requests[0].Session.SessionId, invocation.Session.SessionId);
            Assert.Equal(f.Invocations.Requests[0].Thread.ThreadId, invocation.Thread.ThreadId);
            Assert.Equal(messages.EnumerateArray().Select(m =>
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.GetRawText()))).ToLowerInvariant()),
                invocation.InputSnapshot!.Components.Where(c => c.Kind == ModelInputComponentKind.Message).Select(c => c.Fingerprint));
            if (carrier == AgentDecisionCarrierKind.FunctionCall)
            {
                JsonElement tool = Assert.Single(wire.RootElement.GetProperty("tools").EnumerateArray());
                Assert.Equal("kernel_propose_turn", tool.GetProperty("function").GetProperty("name").GetString());
            }
            else
            {
                AssertTextWire(f.Handler.Bodies[i], carrier == AgentDecisionCarrierKind.StructuredResponse);
            }
        }
        if (needsCorrection)
        {
            Assert.Equal(AgentDecisionValidationDisposition.Correctable, attempts[0].Disposition);
            Assert.NotEqual(attempts[0].CandidateDigest, attempts[1].CandidateDigest);
            using JsonDocument second = JsonDocument.Parse(f.Handler.Bodies[1]);
            JsonElement[] history = second.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal("user", history[^1].GetProperty("role").GetString());
            if (carrier == AgentDecisionCarrierKind.FunctionCall)
            {
                JsonElement call = Assert.Single(history[^3].GetProperty("tool_calls").EnumerateArray());
                Assert.Equal("call-1", call.GetProperty("id").GetString());
                Assert.Equal(first, call.GetProperty("function").GetProperty("arguments").GetString());
                Assert.Equal("tool", history[^2].GetProperty("role").GetString());
                Assert.Equal("call-1", history[^2].GetProperty("tool_call_id").GetString());
                AssertDraftReceipt(history[^2].GetProperty("content").GetString()!);
            }
            else
            {
                Assert.Equal("assistant", history[^2].GetProperty("role").GetString());
                Assert.Equal(first, history[^2].GetProperty("content").GetString());
            }
        }
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Equal(responses.Length, f.Handler.Bodies.Count);
        Assert.Equal(responses.Length, validator.Seen.Count);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, false)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, false)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, false)]
    [InlineData(AgentDecisionCarrierKind.FunctionCall, true)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse, true)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse, true)]
    public async Task Validation_SharesOneRepairWithEnvelopeAndSourceChecks(
        AgentDecisionCarrierKind carrier, bool invalidFirst)
    {
        string unbound = ValidationEnvelope(WrongValue);
        // The feedback message is not a source that an improved second draft can cite.
        string invalid = invalidFirst ? "{}" : ValidationEnvelope(SourceValue, "kernel-feedback");
        var validator = new OriginalSourceValidator();
        await using Fixture f = await ValidationFixture(carrier,
            [CarrierResponse(carrier, invalidFirst ? invalid : unbound, 1),
             CarrierResponse(carrier, invalidFirst ? unbound : invalid, 2)], validator);
        AgentDecisionRequest request = ValidationRequest();

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Equal(result.Outcome, retry.Outcome);
        Assert.Null(retry.Snapshot!.Candidate);
        Assert.Equal(2, retry.Snapshot.InvocationCount);
        Assert.Equal(2, f.Handler.Bodies.Count);
        var onlyChecked = Assert.Single(retry.Snapshot.Validation!.Attempts);
        Assert.Equal(AgentDecisionValidationDisposition.Correctable, onlyChecked.Disposition);
        Assert.Equal(invalidFirst ? 2 : 1, onlyChecked.InvocationOrdinal);
        Assert.Equal(onlyChecked.InvocationOrdinal, Assert.Single(validator.Seen).InvocationOrdinal);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Responses_SemanticRepairReplaysExactPrivateItemsWithoutExposingThemToHost()
    {
        var validator = new OriginalSourceValidator();
        await using Fixture f = await Fixture.CreateAsync(false,
            [ResponsesCall(1, WrongValue), ResponsesCall(2, SourceValue)], candidateValidator: validator,
            modelFactory: http => new OpenAiResponsesModelClient(new(
                new Uri("https://decision.invalid/v1/responses"), "fixture-model", "synthetic-fixture-key"), http));
        AgentDecisionSnapshot snapshot = Assert.IsType<AgentDecisionSnapshot>((await f.Kernel.DecideAsync(ValidationRequest())).Snapshot);

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(2, f.Handler.Bodies.Count);
        Assert.Equal(2, validator.Seen.Count);
        Assert.DoesNotContain("opaque-reasoning", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.All(validator.Seen, c =>
            Assert.DoesNotContain("opaque-reasoning", JsonSerializer.Serialize(c), StringComparison.Ordinal));
        using JsonDocument wire = JsonDocument.Parse(f.Handler.Bodies[1]);
        JsonElement[] items = wire.RootElement.GetProperty("input").EnumerateArray().ToArray();
        int index = Array.FindIndex(items, item => item.TryGetProperty("type", out var type) && type.GetString() == "reasoning");
        Assert.True(index >= 0);
        Assert.Equal("opaque-reasoning-1", items[index].GetProperty("encrypted_content").GetString());
        Assert.Equal("function_call", items[index + 1].GetProperty("type").GetString());
        Assert.Equal("item-1", items[index + 1].GetProperty("id").GetString());
        Assert.Equal("call-1", items[index + 1].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", items[index + 2].GetProperty("type").GetString());
        Assert.Equal("call-1", items[index + 2].GetProperty("call_id").GetString());
        AssertDraftReceipt(items[index + 2].GetProperty("output").GetString()!);
        Assert.Equal("user", items[index + 3].GetProperty("role").GetString());
        Assert.Equal(items.Length, index + 4);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(AgentDecisionCarrierKind.FunctionCall)]
    [InlineData(AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData(AgentDecisionCarrierKind.StructuredResponse)]
    public async Task Validation_NeverRunsForAnUnclosableProviderResponse(AgentDecisionCarrierKind carrier)
    {
        string envelope = ValidationEnvelope(SourceValue);
        string body = carrier == AgentDecisionCarrierKind.FunctionCall
            ? FunctionResponse(envelope, " ")
            : TextResponse(envelope).Replace("\"finish_reason\":\"stop\"", "\"finish_reason\":\"length\"", StringComparison.Ordinal);
        var validator = new OriginalSourceValidator();
        await using Fixture f = await ValidationFixture(carrier, [body], validator);

        AgentDecisionResult result = await f.Kernel.DecideAsync(ValidationRequest());

        Assert.Equal(AgentDecisionOutcome.Unknown, result.Outcome);
        Assert.Null(result.Snapshot!.Candidate);
        Assert.Empty(result.Snapshot.Validation!.Attempts);
        Assert.Empty(validator.Seen);
        Assert.Single(f.Handler.Bodies);
        await f.AssertNoExecutionAsync();
    }

    private static void AssertDraftReceipt(string json)
    {
        using JsonDocument receipt = JsonDocument.Parse(json);
        Assert.Equal("proposal_received_for_validation", receipt.RootElement.GetProperty("kind").GetString());
        Assert.False(receipt.RootElement.GetProperty("targetEffectExecuted").GetBoolean());
    }

    private static AgentDecisionRequest ValidationRequest() =>
        DecisionProtocolFixture.Request(new TextMessagePart(SourceValue)) with { ValidationProfile = ValidationProfile, MaxRepairAttempts = 1 };

    private static Task<Fixture> ValidationFixture(AgentDecisionCarrierKind carrier, string[] responses, OriginalSourceValidator validator) =>
        Fixture.CreateAsync(carrier == AgentDecisionCarrierKind.StructuredResponse, responses,
            toolCalling: carrier == AgentDecisionCarrierKind.FunctionCall, candidateValidator: validator);

    private static string ValidationEnvelope(string value, string source = "p0")
    {
        var envelope = JsonNode.Parse(Envelope())!;
        envelope["actions"]![0]!["payload"]!["value"] = value;
        envelope["actions"]![0]!["sourcePartIds"]![0] = source;
        return " " + envelope.ToJsonString() + " ";
    }

    private static string CarrierResponse(AgentDecisionCarrierKind carrier, string envelope, int ordinal) =>
        carrier == AgentDecisionCarrierKind.FunctionCall ? FunctionResponse(envelope, "call-" + ordinal) : TextResponse(envelope);

    private static string ResponsesCall(int ordinal, string value) => JsonSerializer.Serialize(new
    {
        id = "response-" + ordinal, status = "completed",
        output = new object[]
        {
            new { type = "reasoning", id = "reasoning-" + ordinal, summary = Array.Empty<object>(), encrypted_content = "opaque-reasoning-" + ordinal },
            new { type = "function_call", id = "item-" + ordinal, call_id = "call-" + ordinal, name = "kernel_propose_turn",
                arguments = ValidationEnvelope(value), status = "completed" }
        }
    });

    private static string ProposalValue(AgentDecisionCandidate candidate)
    {
        using JsonDocument payload = JsonDocument.Parse(Assert.Single(candidate.Proposals).PayloadJson);
        return payload.RootElement.GetProperty("value").GetString()!;
    }

    private sealed class OriginalSourceValidator : IAgentDecisionCandidateValidator
    {
        internal List<AgentDecisionValidationContext> Seen { get; } = [];
        public Task<AgentDecisionValidationFeedback> ValidateAsync(AgentDecisionValidationContext context, CancellationToken cancellationToken = default)
        {
            Seen.Add(context);
            return Task.FromResult(ProposalValue(context.Candidate) == context.Input.GetPrimaryText()
                ? new AgentDecisionValidationFeedback(AgentDecisionValidationDisposition.Ready, [])
                : new AgentDecisionValidationFeedback(AgentDecisionValidationDisposition.Correctable,
                    [new(AgentDecisionValidationIssueKind.SourceNotBound, 0, 0)]));
        }
    }
}
