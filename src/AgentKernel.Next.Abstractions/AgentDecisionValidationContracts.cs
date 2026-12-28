namespace AgentKernel.Next.Abstractions;

/// <summary>Immutable, content-free Host rule identity. Change RulesVersion when the rules change.</summary>
public sealed record AgentDecisionValidationProfile(string ValidatorId, string RulesVersion);

public enum AgentDecisionValidationDisposition
{
    Ready = 1, Correctable, NeedsClarification, Rejected, Unavailable
}

public enum AgentDecisionValidationIssueKind
{
    SourceNotBound = 1, SourceAmbiguous, ConstraintMismatch, UnsupportedProposal
}

public sealed record AgentDecisionValidationIssue(AgentDecisionValidationIssueKind Kind,
    int? ProposalIndex = null, int? SourcePartIndex = null);

public sealed record AgentDecisionValidationFeedback(AgentDecisionValidationDisposition Disposition,
    IReadOnlyList<AgentDecisionValidationIssue> Issues);

/// <summary>Detached original input and current draft. Indexes are local to this invocation.</summary>
public sealed record AgentDecisionValidationContext(AgentDecisionKey Key, string DecisionId,
    string RequestFingerprint, string ScopeSnapshotRef, AgentDecisionValidationProfile Profile,
    int InvocationOrdinal, string CandidateDigest, MultimodalMessage Input,
    IReadOnlyList<AgentDecisionSourcePart> SourceParts, IReadOnlyList<AgentDecisionActionDefinition> Actions,
    IReadOnlyList<AgentDecisionContext>? Context, AgentDecisionCandidate Candidate)
{
    public override string ToString() => $"AgentDecisionValidationContext {{ InvocationOrdinal = {InvocationOrdinal}, Payload = [redacted] }}";
}

/// <summary>A trusted, read-only Host check. Implementations must honor cancellation and must not
/// sample a model, invoke tools, publish the draft, grant authority or write business state.</summary>
public interface IAgentDecisionCandidateValidator
{
    Task<AgentDecisionValidationFeedback> ValidateAsync(AgentDecisionValidationContext context,
        CancellationToken cancellationToken = default);
}

public sealed record AgentDecisionValidationAttempt(int InvocationOrdinal, string CandidateDigest,
    AgentDecisionValidationDisposition Disposition, IReadOnlyList<AgentDecisionValidationIssue> Issues);

public sealed record AgentDecisionValidationEvidence(AgentDecisionValidationProfile Profile,
    IReadOnlyList<AgentDecisionValidationAttempt> Attempts);
