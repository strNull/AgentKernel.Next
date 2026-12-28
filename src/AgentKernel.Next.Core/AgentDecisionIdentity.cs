using System.Security.Cryptography;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record PreparedAgentDecision(
    AgentDecisionRequest Request, string Fingerprint, string DecisionId, string SessionId, string ThreadId);

internal static class AgentDecisionIdentity
{
    internal static PreparedAgentDecision Prepare(AgentDecisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Key);
        ArgumentNullException.ThrowIfNull(request.Key.Scope);
        foreach (string value in new[] { request.Key.Scope.HostId, request.Key.Scope.ActorId,
                     request.Key.Scope.ConversationId, request.Key.Scope.AgentId, request.Key.InputId,
                     request.ScopeSnapshotRef })
            Require(!string.IsNullOrWhiteSpace(value) && value.Length <= 512);
        Require(request.Key.Revision >= 0 && request.MaxRepairAttempts is >= 0 and <= 1);
        Require(request.RequestedCarrier is null || Enum.IsDefined(request.RequestedCarrier.Value));
        if (request.ValidationProfile is not null)
            AgentDecisionValidationRules.ValidateProfile(request.ValidationProfile);
        Require(request.Agent is not null && request.Agent.AgentId == request.Key.Scope.AgentId &&
            request.Agent.ExecutionPolicy.MaxToolIterations >= 1 + request.MaxRepairAttempts);
        Require(request.Agent.SystemPrompt is not null && request.Agent.SystemPrompt.Length <= 131072);
        Require(request.Input is not null && request.Input.Role == MessageRole.User &&
            !string.IsNullOrWhiteSpace(request.Input.MessageId) && request.Input.ToolCallId is null &&
            request.Input.ToolCalls is null or { Count: 0 } && request.Input.ProviderContinuation is null);
        Require(request.Input.Parts.Count is > 0 and <= 64 && request.SourceParts is not null &&
            request.SourceParts.Count == request.Input.Parts.Count);
        Require(request.Instructions is not null && request.Instructions.Length <= 131072);
        Require(request.Actions is not null && request.Actions.Count <= 64);
        HashSet<string> partIds = new(StringComparer.Ordinal);
        HashSet<int> indexes = [];
        foreach (AgentDecisionSourcePart part in request.SourceParts)
        {
            Require(part is not null && !string.IsNullOrWhiteSpace(part.PartId) && part.PartId.Length <= 128 &&
                partIds.Add(part.PartId) && part.PartIndex >= 0 && part.PartIndex < request.Input.Parts.Count &&
                indexes.Add(part.PartIndex) && Enum.IsDefined(part.Kind));
            MessagePart content = request.Input.Parts[part.PartIndex];
            if (content is FileReferenceMessagePart or ArtifactMessagePart)
                Require(IsSha256(part.ImmutableContentSha256));
            if (part.ImmutableContentSha256 is not null) Require(IsSha256(part.ImmutableContentSha256));
            if (content is ImageMessagePart image)
            {
                Require(image.Data is not null && image.Data.Length <= 16 * 1024 * 1024);
                VerifyHash(part, image.Data);
            }
            if (content is BinaryMessagePart binary)
            {
                Require(binary.Data is not null && binary.Data.Length <= 16 * 1024 * 1024);
                VerifyHash(part, binary.Data);
            }
        }
        Require(request.Context is null || (request.Context.Count <= 32 &&
            request.Context.All(x => x is not null && !string.IsNullOrWhiteSpace(x.SourceId) &&
                !string.IsNullOrWhiteSpace(x.Purpose) && !string.IsNullOrWhiteSpace(x.ScopeRef) && x.Text is not null) &&
            request.Context.Sum(x => (long)x.Text.Length) <= 262144));
        AgentDecisionProtocol.ValidateDefinitions(request.Actions);
        AgentDecisionRequest detached = request with
        {
            Input = AgentDecisionProtocol.CloneMessages([request.Input])[0],
            Agent = JsonSerializer.Deserialize<AgentProfile>(JsonSerializer.Serialize(request.Agent))!,
            SourceParts = request.SourceParts.Select(x => x with
            {
                ImmutableContentSha256 = x.ImmutableContentSha256?.ToUpperInvariant()
            }).OrderBy(x => x.PartIndex).ToArray(),
            Actions = request.Actions.OrderBy(x => x.ActionType, StringComparer.Ordinal).ToArray(),
            Context = request.Context?.ToArray()
        };
        string input = AgentDecisionProtocol.SerializeMessages([detached.Input]);
        Require(input.Length <= 48 * 1024 * 1024);
        using JsonDocument inputDocument = JsonDocument.Parse(input);
        // RequestedCarrier is a creation-only preference. The stored record owns the carrier;
        // changing Host configuration cannot create a new sampling allowance for this input.
        string fingerprint = Hash(JsonSerializer.Serialize(new
        {
            detached.Key, detached.ScopeSnapshotRef, detached.Agent, Input = inputDocument.RootElement,
            detached.SourceParts, detached.Actions, detached.Instructions, detached.Context, detached.MaxRepairAttempts
        }));
        if (detached.ValidationProfile is { } profile)
            fingerprint = Hash(JsonSerializer.Serialize(new[] { "agent-decision-validation/v1", fingerprint, profile.ValidatorId, profile.RulesVersion }));
        string stable = Hash(JsonSerializer.Serialize(detached.Key));
        return new(detached, fingerprint, "decision_" + stable, "decision_session_" + stable, "decision_thread_" + stable);
    }

    internal static string FingerprintResolution(AgentDecisionResolutionRequest request) => Hash(JsonSerializer.Serialize(new
    {
        request.Key, request.DecisionId, request.RequestId, request.ExpectedVersion,
        request.ScopeSnapshotRef, request.Resolutions
    }));

    internal static AgentDecisionSnapshot Snapshot(AgentDecisionRecord record) => new(
        record.Key, record.DecisionId, record.RequestFingerprint, record.ScopeSnapshotRef,
        record.Version, record.State, record.InvocationCount, record.InvocationLimit,
        AgentDecisionProtocol.CloneCandidate(record.Candidate),
        record.HostReceipts.Select(x => x with { Resolutions = x.Resolutions.ToArray() }).ToArray(),
        record.ProtocolClosed, record.DiagnosticCode, record.CreatedAtUtc, record.UpdatedAtUtc)
    {
        CarrierKind = record.CarrierKind, CarrierVersion = record.CarrierVersion,
        Validation = record.Validation is { } validation
            ? validation with { Attempts = validation.Attempts.Select(x => x with { Issues = x.Issues.ToArray() }).ToArray() }
            : null
    };

    internal static string Hash(string json) => AgentDecisionValidationRules.Hash(json);

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static void VerifyHash(AgentDecisionSourcePart source, byte[] bytes)
    {
        if (source.ImmutableContentSha256 is { } expected)
            Require(string.Equals(expected, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase));
    }
    private static void Require([DoesNotReturnIf(false)] bool condition)
    {
        if (!condition) throw new ArgumentException("decision.request.invalid");
    }
}
