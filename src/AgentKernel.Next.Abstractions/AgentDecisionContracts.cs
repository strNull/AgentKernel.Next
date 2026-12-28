using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>Stable Host identity namespace. Snapshot versions never belong in this key.</summary>
public sealed record AgentDecisionScope(string HostId, string ActorId, string ConversationId, string AgentId);

public sealed record AgentDecisionKey(AgentDecisionScope Scope, string InputId, long Revision);

public enum AgentDecisionSourceKind { UserInstruction, UserAttachment, Observation, RetrievedContext }

/// <summary>Identity of one actual input part. File/artifact references require an immutable content SHA-256.</summary>
public sealed record AgentDecisionSourcePart(
    string PartId, int PartIndex, AgentDecisionSourceKind Kind, string? ImmutableContentSha256 = null);

/// <summary>Host-authorized context data, not an instruction or a request to fetch anything.</summary>
public sealed record AgentDecisionContext(string SourceId, string Purpose, string ScopeRef, string Text);

/// <summary>A Host-owned payload schema. Registering it grants no execution permission.</summary>
public sealed record AgentDecisionActionDefinition(
    string ActionType, string SchemaVersion, string Description, string ParametersJsonSchema);

/// <summary>Only starts an isolated, non-effectful decision. No Thread/Run/fence/grant can be supplied.</summary>
public sealed record AgentDecisionRequest(
    AgentDecisionKey Key,
    string ScopeSnapshotRef,
    AgentProfile Agent,
    MultimodalMessage Input,
    IReadOnlyList<AgentDecisionSourcePart> SourceParts,
    IReadOnlyList<AgentDecisionActionDefinition> Actions,
    string Instructions,
    IReadOnlyList<AgentDecisionContext>? Context = null,
    int MaxRepairAttempts = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDecisionValidationProfile? ValidationProfile { get; init; }

    /// <summary>
    /// Optional creation-only carrier selection. Null preserves automatic selection.
    /// An explicit unsupported carrier fails closed before reservation. An existing decision
    /// always retains its reserved carrier, version and allowance; this preference is not
    /// part of the source request fingerprint and never permits resampling the same input.
    /// StructuredResponse/v1 requests JSON Object output, not provider-enforced JSON Schema.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDecisionCarrierKind? RequestedCarrier { get; init; }
}

public sealed record AgentDecisionProposal(
    string ProposalId,
    string ProposalKey,
    string ActionType,
    string SchemaVersion,
    string PayloadJson,
    IReadOnlyList<string> SourcePartIds,
    IReadOnlyList<string> DependsOnProposalIds,
    IReadOnlyList<string> Constraints);

public sealed record AgentDecisionCandidate(
    IReadOnlyList<string> ReplyDrafts,
    IReadOnlyList<string> ClarificationRequests,
    IReadOnlyList<AgentDecisionProposal> Proposals);

/// <summary>Delivery state only; none of these values claim a business action or tool completed.</summary>
public enum AgentDecisionState { Sampling, AwaitingHost, Resolved, Rejected, Unknown }

public enum AgentDecisionOutcome { Created, Updated, Idempotent, Conflict, NotFound, Denied, Rejected, Unknown, Unavailable }

/// <summary>Versioned decision wire, not a permission to execute. StructuredResponse/v1 means JsonObject only.</summary>
public enum AgentDecisionCarrierKind { FunctionCall = 0, StrictTextResponse = 1, StructuredResponse = 2 }

public enum AgentDecisionHostDisposition { Accepted, Rejected }

/// <summary>Records a Host's decision about one proposal, not its business result.</summary>
public sealed record AgentDecisionProposalResolution(
    string ProposalId, AgentDecisionHostDisposition Disposition, string AuthorityReceiptRef);

/// <summary>Host requests are immutable and scoped. Empty resolutions close a reply-only candidate.</summary>
public sealed record AgentDecisionResolutionRequest(
    AgentDecisionKey Key,
    string DecisionId,
    string RequestId,
    long ExpectedVersion,
    string ScopeSnapshotRef,
    IReadOnlyList<AgentDecisionProposalResolution> Resolutions);

public sealed record AgentDecisionHostReceipt(
    string RequestId, string RequestFingerprint,
    IReadOnlyList<AgentDecisionProposalResolution> Resolutions, DateTimeOffset CreatedAtUtc);

/// <summary>
/// Public view intentionally excludes provider-private replay data and raw messages.
/// InvocationCount/InvocationLimit count logical executor calls, including format and candidate repairs.
/// Physical retries are separately recorded by the existing invocation audit. Hosts must carry
/// decision costs into their overall decision-plus-execution budget; this is not that global budget.
/// ProtocolClosed describes the frozen carrier's protocol obligations, not Host acceptance or
/// execution: text carriers have no native tool-call receipt to produce.
/// </summary>
public sealed record AgentDecisionSnapshot(
    AgentDecisionKey Key, string DecisionId, string RequestFingerprint, string ScopeSnapshotRef,
    long Version, AgentDecisionState State, int InvocationCount, int InvocationLimit,
    AgentDecisionCandidate? Candidate, IReadOnlyList<AgentDecisionHostReceipt> HostReceipts,
    bool ProtocolClosed, string? DiagnosticCode, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public AgentDecisionCarrierKind CarrierKind { get; init; } = AgentDecisionCarrierKind.FunctionCall;
    public int CarrierVersion { get; init; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDecisionValidationEvidence? Validation { get; init; }
}

public sealed record AgentDecisionResult(
    AgentDecisionOutcome Outcome, AgentDecisionSnapshot? Snapshot = null, string? Code = null);

public enum AgentDecisionAccessKind { Decide, Query, Resolve }

/// <summary>The trusted Host must authorize access and approve sensitive data BEFORE it is persisted.</summary>
public interface IAgentDecisionPolicy
{
    Task<bool> AuthorizeAsync(AgentDecisionKey key, AgentDecisionAccessKind access,
        CancellationToken cancellationToken = default);

    Task<bool> AllowPersistenceAsync(AgentDecisionPersistenceReview review,
        CancellationToken cancellationToken = default);
}

/// <summary>Not telemetry. The policy sees a detached copy; changes cannot rewrite canonical evidence.</summary>
public sealed record AgentDecisionPersistenceReview(
    AgentDecisionKey Key, IReadOnlyList<MultimodalMessage> Messages, AgentDecisionCandidate? Candidate);

/// <summary>
/// Store-owned aggregate. ProtocolStateJson is sensitive explicit replay storage, not UI/log content.
/// The single file/record is the atomic boundary: winner + protocol closure + Host request.
/// Sampling after lost ownership remains Unknown to callers; it is never automatically resampled.
/// CarrierKind/CarrierVersion are immutable reservation identity, not a capability-derived key.
/// </summary>
public sealed record AgentDecisionRecord(
    AgentDecisionKey Key, string DecisionId, string RequestFingerprint, string ScopeSnapshotRef,
    long Version, AgentDecisionState State, int InvocationCount, int InvocationLimit,
    string DecisionSessionId, string DecisionThreadId,
    AgentDecisionCandidate? Candidate, IReadOnlyList<AgentDecisionHostReceipt> HostReceipts,
    string? ProtocolStateJson, bool ProtocolClosed, string? DiagnosticCode,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    /// <summary>Frozen at reservation; never chosen again when the same input is retried.</summary>
    public AgentDecisionCarrierKind CarrierKind { get; init; } = AgentDecisionCarrierKind.FunctionCall;
    public int CarrierVersion { get; init; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDecisionValidationEvidence? Validation { get; init; }
    public override string ToString() => $"AgentDecisionRecord {{ Version = {Version}, State = {State}, Payload = [redacted] }}";
}

public sealed record AgentDecisionStoreResult(AgentDecisionOutcome Outcome, AgentDecisionRecord? Record = null);

/// <summary>
/// A logical capability independent of Execution/Job/Tool authority. Implementations must validate
/// immutable identity, monotonic versions, legal transitions, and deep-copy all mutable values.
/// </summary>
public interface IAgentDecisionStore
{
    bool IsDurable { get; }
    /// <summary>Version 1 preserves and enforces opt-in candidate validation across all record operations.</summary>
    int CandidateValidationContractVersion => 0;
    Task<AgentDecisionRecord?> GetAsync(AgentDecisionKey key, CancellationToken cancellationToken = default);
    Task<AgentDecisionStoreResult> TryCreateAsync(AgentDecisionRecord record, CancellationToken cancellationToken = default);
    Task<AgentDecisionStoreResult> TryUpdateAsync(AgentDecisionRecord record, long expectedVersion,
        CancellationToken cancellationToken = default);
}
