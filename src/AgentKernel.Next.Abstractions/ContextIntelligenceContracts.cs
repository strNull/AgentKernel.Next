namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Identifies the logical boundary in which context evidence is valid.
/// This is separate from capability scopes, which describe authorization.
/// </summary>
public sealed record ContextScope(
    string ScopeType,
    string ScopeValue);

/// <summary>
/// Describes context required by an agent run without prescribing how it is acquired.
/// </summary>
public sealed record ContextRequest(
    string RequestId,
    string RunId,
    string SessionId,
    string ThreadId,
    string AgentId,
    string Query,
    IReadOnlyList<string>? DesiredEvidenceKinds = null,
    ContextScope? Scope = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Records where a piece of context evidence came from.
/// All identifiers are optional because evidence may originate outside a provider or tool call.
/// </summary>
public sealed record ContextEvidenceProvenance(
    string? ProviderId = null,
    string? ToolId = null,
    string? ToolCallId = null,
    string? ResourceId = null,
    string? Uri = null,
    string? Locator = null,
    string? ContentHash = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// A candidate fact and its source information. Content reuses the kernel message-part model so
/// text, structured data, file references, and artifacts remain representable without new payload types.
/// </summary>
public sealed record ContextEvidence(
    string EvidenceId,
    string EvidenceKind,
    string Source,
    ContextScope? Scope,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset? ObservedAtUtc,
    double? Confidence,
    IReadOnlyList<ContextEvidenceProvenance> Provenance,
    IReadOnlyList<MessagePart> Content,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public string? Version { get; init; }

    public DateTimeOffset? ExpiresAtUtc { get; init; }

    public string? Authority { get; init; }

    public DateTimeOffset? EffectiveFromUtc { get; init; }

    public DateTimeOffset? EffectiveToUtc { get; init; }
}

/// <summary>
/// Outcome of resolving already-acquired context evidence.
/// AccessDenied and Failed are available to future acquisition orchestration; the pure resolver
/// does not infer an authorization failure from an empty evidence set.
/// </summary>
public enum ContextResolutionStatus
{
    Resolved = 0,
    Conflict = 1,
    Insufficient = 2,
    AccessDenied = 3,
    Failed = 4,
    Cancelled = 5
}

/// <summary>
/// Explains how an individual evidence item participated in a resolution.
/// </summary>
public enum ContextEvidenceDisposition
{
    Accepted = 0,
    Duplicate = 1,
    ScopeMismatch = 2,
    EvidenceKindMismatch = 3,
    Expired = 4,
    NotYetEffective = 5,
    Conflict = 6,
    Invalid = 7
}

public sealed record ContextEvidenceEvaluation(
    string EvidenceId,
    ContextEvidenceDisposition Disposition,
    string Reason);

/// <summary>
/// Pure resolution result. CandidateEvidence contains valid, de-duplicated candidates. Evidence
/// contains the selected evidence only when the status is Resolved.
/// </summary>
public sealed record ContextResolution(
    ContextResolutionStatus Status,
    IReadOnlyList<ContextEvidence> Evidence,
    IReadOnlyList<ContextEvidence> CandidateEvidence,
    IReadOnlyList<ContextEvidenceEvaluation> Evaluations,
    string? Reason = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Resolves evidence that has already been acquired. Implementations must not perform IO or invoke tools.
/// </summary>
public interface IContextResolver
{
    ContextResolution Resolve(
        ContextRequest request,
        IReadOnlyList<ContextEvidence> evidence,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Describes a tool-backed source of context evidence without executing the tool itself.
/// Implementations declare supported evidence kinds, build a standard tool call, and project an
/// already-recorded tool result into evidence. The returned tool call must be executed by the
/// existing tool runtime so policy, approval, capability, and audit behavior remain authoritative.
/// </summary>
public interface IContextProvider
{
    string ProviderId { get; }

    IReadOnlyList<string> SupportedEvidenceKinds { get; }

    ToolCall BuildToolCall(ContextRequest request);

    IReadOnlyList<ContextEvidence> ConvertToolResult(
        ContextRequest request,
        ToolCall toolCall,
        ToolResult toolResult);
}

/// <summary>
/// Read-only registry used to discover context providers. It does not execute providers or tools.
/// </summary>
public interface IContextProviderRegistry
{
    IReadOnlyList<IContextProvider> GetProviders();

    IReadOnlyList<IContextProvider> GetProviders(ContextRequest request);

    bool TryGetProvider(string providerId, out IContextProvider? provider);
}

/// <summary>
/// Associates a provider with the standard tool call it produced for a context request.
/// </summary>
public sealed record ContextProviderToolCall(
    string ProviderId,
    ToolCall ToolCall);

/// <summary>
/// Immutable acquisition plan. The plan describes tool calls but never executes them.
/// </summary>
public sealed record ContextAcquisitionPlan(
    ContextRequest Request,
    IReadOnlyList<ContextProviderToolCall> ProviderToolCalls);

/// <summary>
/// Result of coordinating completed provider tool calls and resolving their evidence.
/// </summary>
public sealed record ContextCoordinationResult(
    ContextAcquisitionPlan Plan,
    ContextResolution Resolution,
    IReadOnlyList<ToolResult> ToolResults);

/// <summary>
/// Coordinates provider discovery, tool-call description, evidence conversion, and pure resolution.
/// Tool execution remains the responsibility of the existing Agent tool runtime.
/// </summary>
public interface IContextCoordinator
{
    ContextAcquisitionPlan CreatePlan(ContextRequest request);

    ContextCoordinationResult Resolve(
        ContextAcquisitionPlan plan,
        IReadOnlyList<ToolResult> toolResults,
        CancellationToken cancellationToken = default);
}
