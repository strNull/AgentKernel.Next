using System.Security.Cryptography;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Structural persistence rules; never authorizes a Host action or tool execution.</summary>
public static class AgentDecisionStoreRules
{
    public static void ValidateKey(AgentDecisionKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(key.Scope);
        RequireText(key.Scope.HostId);
        RequireText(key.Scope.ActorId);
        RequireText(key.Scope.ConversationId);
        RequireText(key.Scope.AgentId);
        RequireText(key.InputId);
        if (key.Revision < 0) throw new ArgumentOutOfRangeException(nameof(key), "Revision must not be negative.");
    }

    /// <summary>Stable, case-sensitive identity. A context snapshot is deliberately not part of this key.</summary>
    public static string StableKeyHash(AgentDecisionKey key)
    {
        ValidateKey(key);
        // JSON array encoding preserves field boundaries, Unicode and ordinal identity.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            "agent-decision-key/v1", key.Scope.HostId, key.Scope.ActorId,
            key.Scope.ConversationId, key.Scope.AgentId, key.InputId, key.Revision
        });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static void ValidateCreate(AgentDecisionRecord record)
    {
        ValidateRecord(record);
        if (record.Version != 1 || record.State != AgentDecisionState.Sampling || record.InvocationCount != 0 ||
            record.Candidate is not null || record.HostReceipts.Count != 0 || record.ProtocolStateJson is not null ||
            record.ProtocolClosed || record.DiagnosticCode is not null || record.CreatedAtUtc != record.UpdatedAtUtc)
            throw new ArgumentException("A new decision must be an empty, version-one Sampling reservation.", nameof(record));
    }

    public static void ValidateRecord(AgentDecisionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateKey(record.Key);
        RequireText(record.DecisionId);
        RequireText(record.RequestFingerprint);
        RequireText(record.ScopeSnapshotRef);
        RequireText(record.DecisionSessionId);
        RequireText(record.DecisionThreadId);
        if (!Enum.IsDefined(record.CarrierKind) || record.CarrierVersion != 1)
            throw new ArgumentException("Invalid decision carrier or carrier version.", nameof(record));
        if (record.Version < 1 || !Enum.IsDefined(record.State) || record.InvocationLimit is < 1 or > 2 ||
            record.InvocationCount < 0 || record.InvocationCount > record.InvocationLimit ||
            record.UpdatedAtUtc < record.CreatedAtUtc)
            throw new ArgumentException("Invalid decision version, phase, budget or timestamps.", nameof(record));
        ArgumentNullException.ThrowIfNull(record.HostReceipts);
        if (record.ProtocolStateJson is not null) ValidateJson(record.ProtocolStateJson);
        if (record.ProtocolClosed && record.ProtocolStateJson is null)
            throw new ArgumentException("A closed protocol requires persisted protocol evidence.", nameof(record));
        if (record.State is AgentDecisionState.AwaitingHost or AgentDecisionState.Resolved)
        {
            if (record.InvocationCount == 0 || !record.ProtocolClosed || record.Candidate is null)
                throw new ArgumentException("A Host handoff requires a sampled candidate and closed protocol.", nameof(record));
        }
        else if (record.Candidate is not null || record.HostReceipts.Count != 0)
            throw new ArgumentException("Only a Host handoff may contain a candidate or Host receipts.", nameof(record));
        if (record.Candidate is not null) ValidateCandidate(record.Candidate);
        if (record.Validation is not null) ValidateEvidence(record, record.Validation);
        HashSet<string> requests = new(StringComparer.Ordinal);
        HashSet<string> resolved = new(StringComparer.Ordinal);
        HashSet<string> proposals = record.Candidate?.Proposals.Select(p => p.ProposalId).ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (AgentDecisionHostReceipt receipt in record.HostReceipts)
        {
            ArgumentNullException.ThrowIfNull(receipt);
            RequireText(receipt.RequestId);
            RequireText(receipt.RequestFingerprint);
            ArgumentNullException.ThrowIfNull(receipt.Resolutions);
            if (!requests.Add(receipt.RequestId) || receipt.CreatedAtUtc < record.CreatedAtUtc ||
                receipt.CreatedAtUtc > record.UpdatedAtUtc || (proposals.Count != 0 && receipt.Resolutions.Count == 0))
                throw new ArgumentException("Invalid or duplicate Host receipt.", nameof(record));
            foreach (AgentDecisionProposalResolution resolution in receipt.Resolutions)
            {
                ArgumentNullException.ThrowIfNull(resolution);
                RequireText(resolution.ProposalId);
                RequireText(resolution.AuthorityReceiptRef);
                if (!Enum.IsDefined(resolution.Disposition) || !proposals.Contains(resolution.ProposalId) ||
                    !resolved.Add(resolution.ProposalId))
                    throw new ArgumentException("A proposal may have only one valid Host resolution.", nameof(record));
            }
        }
        if (record.Candidate is not null)
        {
            bool complete = record.HostReceipts.Count > 0 && resolved.Count == proposals.Count;
            if ((record.State == AgentDecisionState.Resolved) != complete)
                throw new ArgumentException("Host resolution phase must match its complete receipt set.", nameof(record));
        }
    }

    public static bool SameIdentity(AgentDecisionRecord left, AgentDecisionRecord right) =>
        left.Key == right.Key && left.DecisionId == right.DecisionId &&
        left.RequestFingerprint == right.RequestFingerprint && left.ScopeSnapshotRef == right.ScopeSnapshotRef &&
        left.DecisionSessionId == right.DecisionSessionId && left.DecisionThreadId == right.DecisionThreadId &&
        left.InvocationLimit == right.InvocationLimit && left.CreatedAtUtc == right.CreatedAtUtc &&
        left.CarrierKind == right.CarrierKind && left.CarrierVersion == right.CarrierVersion &&
        left.Validation?.Profile == right.Validation?.Profile;

    public static bool CanUpdate(AgentDecisionRecord current, AgentDecisionRecord next, long expectedVersion)
    {
        if (expectedVersion < 1 || expectedVersion == long.MaxValue || current.Version != expectedVersion ||
            next.Version != expectedVersion + 1 || !SameIdentity(current, next) ||
            next.UpdatedAtUtc < current.UpdatedAtUtc || next.InvocationCount < current.InvocationCount ||
            next.InvocationCount > current.InvocationCount + 1)
            return false;
        if (current.State is AgentDecisionState.Resolved or AgentDecisionState.Rejected or AgentDecisionState.Unknown)
            return false;
        if (current.Validation is not null && !CanUpdateEvidence(current, next))
            return false;
        if (current.State == AgentDecisionState.Sampling)
            return next.State is AgentDecisionState.Sampling or AgentDecisionState.AwaitingHost or
                AgentDecisionState.Rejected or AgentDecisionState.Unknown;
        if (next.State is not (AgentDecisionState.AwaitingHost or AgentDecisionState.Resolved) ||
            next.InvocationCount != current.InvocationCount || next.ProtocolClosed != current.ProtocolClosed ||
            next.ProtocolStateJson != current.ProtocolStateJson || !Equivalent(current.Candidate, next.Candidate) ||
            next.DiagnosticCode != current.DiagnosticCode || next.HostReceipts.Count <= current.HostReceipts.Count)
            return false;
        return current.HostReceipts.Select((receipt, index) => Equivalent(receipt, next.HostReceipts[index])).All(same => same);
    }

    public static AgentDecisionRecord Clone(AgentDecisionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return JsonSerializer.Deserialize<AgentDecisionRecord>(JsonSerializer.Serialize(record))!;
    }

    public static bool Equivalent<T>(T left, T right) =>
        string.Equals(JsonSerializer.Serialize(left), JsonSerializer.Serialize(right), StringComparison.Ordinal);

    private static void ValidateEvidence(AgentDecisionRecord record, AgentDecisionValidationEvidence evidence)
    {
        AgentDecisionValidationRules.ValidateProfile(evidence.Profile);
        ArgumentNullException.ThrowIfNull(evidence.Attempts);
        if (evidence.Attempts.Count > record.InvocationCount ||
            (record.InvocationCount == 0) != (record.ProtocolStateJson is null))
            throw new ArgumentException("Invalid validation evidence or invocation history.");
        AgentDecisionValidationAttempt? last = null;
        foreach (AgentDecisionValidationAttempt attempt in evidence.Attempts)
        {
            ArgumentNullException.ThrowIfNull(attempt);
            if (attempt.InvocationOrdinal <= (last?.InvocationOrdinal ?? 0) ||
                attempt.InvocationOrdinal > record.InvocationCount ||
                (attempt.InvocationOrdinal < record.InvocationCount && attempt.Disposition != AgentDecisionValidationDisposition.Correctable) ||
                attempt.CandidateDigest is not { Length: 64 } || !attempt.CandidateDigest.All(char.IsAsciiHexDigitUpper))
                throw new ArgumentException("Invalid candidate check identity or order.");
            // Only the coordinator has the rejected draft and original input. Persisted indexes
            // must still respect the protocol maximum even after those objects are unavailable.
            AgentDecisionValidationRules.ValidateFeedback(attempt.Disposition, attempt.Issues, 64, 64);
            last = attempt;
        }

        bool checkedCurrent = last is not null && last.InvocationOrdinal == record.InvocationCount;
        bool ready = checkedCurrent && last!.Disposition == AgentDecisionValidationDisposition.Ready;
        if (ready != (record.Candidate is not null) || (checkedCurrent && !record.ProtocolClosed))
            throw new ArgumentException("Decision candidate and validation evidence do not match.");
        if (ready && (last!.CandidateDigest != AgentDecisionValidationRules.CandidateDigest(record.Candidate!) ||
            record.DiagnosticCode is not null))
            throw new ArgumentException("Sealed candidate identity does not match its Ready check.");

        if (record.State == AgentDecisionState.Sampling && record.ProtocolClosed &&
            (record.InvocationCount >= record.InvocationLimit ||
             !(checkedCurrent ? last!.Disposition == AgentDecisionValidationDisposition.Correctable &&
                    record.DiagnosticCode == "decision.validation.correctable" : IsRepairableFormat(record.DiagnosticCode))))
            throw new ArgumentException("A closed Sampling result must have an eligible repair.");

        if (!checkedCurrent || ready) return;
        bool consistent = last!.Disposition switch
        {
            AgentDecisionValidationDisposition.NeedsClarification =>
                record.State == AgentDecisionState.Rejected && record.DiagnosticCode == "decision.validation.needs_clarification",
            AgentDecisionValidationDisposition.Rejected =>
                record.State == AgentDecisionState.Rejected && record.DiagnosticCode == "decision.validation.rejected",
            AgentDecisionValidationDisposition.Unavailable => record.State == AgentDecisionState.Unknown &&
                record.DiagnosticCode == "decision.validation.unavailable",
            AgentDecisionValidationDisposition.Correctable when record.InvocationCount == record.InvocationLimit =>
                record.State == AgentDecisionState.Rejected && record.DiagnosticCode == "decision.validation.budget_exhausted",
            // An already committed repair can be stopped before the next charge (privacy, cancellation, preflight).
            AgentDecisionValidationDisposition.Correctable =>
                record.State is AgentDecisionState.Sampling or AgentDecisionState.Unknown or AgentDecisionState.Rejected,
            _ => false
        };
        if (!consistent) throw new ArgumentException("Decision phase does not match its latest check.");
    }

    private static bool IsRepairableFormat(string? code) => code is
        "decision.envelope.invalid" or "decision.batch.denied" or "decision.completion.not_complete";

    private static bool CanUpdateEvidence(AgentDecisionRecord current, AgentDecisionRecord next)
    {
        var previous = current.Validation!.Attempts;
        var attempts = next.Validation!.Attempts;
        if (attempts.Count < previous.Count || attempts.Count > previous.Count + 1 ||
            !previous.Select((item, index) => Equivalent(item, attempts[index])).All(same => same))
            return false;
        bool appended = attempts.Count > previous.Count;
        if (current.State != AgentDecisionState.Sampling) return !appended;
        if (next.InvocationCount > current.InvocationCount)
            return !appended && (current.InvocationCount == 0 || current.ProtocolClosed) &&
                next.State == AgentDecisionState.Sampling && !next.ProtocolClosed && next.ProtocolStateJson is not null;

        bool charged = current.InvocationCount > 0 && !current.ProtocolClosed;
        if (appended)
        {
            var attempt = attempts[^1];
            return charged && next.ProtocolClosed && next.HostReceipts.Count == 0 &&
                attempt.InvocationOrdinal == current.InvocationCount &&
                (attempt.Disposition != AgentDecisionValidationDisposition.Correctable ||
                 next.InvocationCount == next.InvocationLimit || next.State == AgentDecisionState.Sampling);
        }
        // Only a protocol-safe format failure can leave this charged ordinal open for another call
        // without a semantic check. No public candidate may appear on this transition.
        if (next.State == AgentDecisionState.Sampling)
            return charged && next.ProtocolClosed && IsRepairableFormat(next.DiagnosticCode);
        return (next.State is AgentDecisionState.Rejected or AgentDecisionState.Unknown) &&
            (charged || (next.ProtocolClosed == current.ProtocolClosed && next.ProtocolStateJson == current.ProtocolStateJson));
    }

    private static void ValidateCandidate(AgentDecisionCandidate candidate)
    {
        ValidateTexts(candidate.ReplyDrafts);
        ValidateTexts(candidate.ClarificationRequests);
        ArgumentNullException.ThrowIfNull(candidate.Proposals);
        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (AgentDecisionProposal proposal in candidate.Proposals)
        {
            ArgumentNullException.ThrowIfNull(proposal);
            RequireText(proposal.ProposalId);
            RequireText(proposal.ProposalKey);
            RequireText(proposal.ActionType);
            RequireText(proposal.SchemaVersion);
            ValidateJson(proposal.PayloadJson);
            ValidateTexts(proposal.SourcePartIds);
            ValidateTexts(proposal.DependsOnProposalIds);
            ValidateTexts(proposal.Constraints);
            if (!ids.Add(proposal.ProposalId) || !keys.Add(proposal.ProposalKey))
                throw new ArgumentException("Duplicate proposal identity.", nameof(candidate));
        }
        Dictionary<string, AgentDecisionProposal> byId = candidate.Proposals.ToDictionary(p => p.ProposalId, StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        HashSet<string> visiting = new(StringComparer.Ordinal);
        foreach (AgentDecisionProposal proposal in candidate.Proposals) Visit(proposal.ProposalId);
        void Visit(string id)
        {
            if (visited.Contains(id)) return;
            if (!byId.TryGetValue(id, out AgentDecisionProposal? item) || !visiting.Add(id))
                throw new ArgumentException("Missing or cyclic proposal dependency.", nameof(candidate));
            foreach (string dependency in item.DependsOnProposalIds) Visit(dependency);
            visiting.Remove(id);
            visited.Add(id);
        }
    }

    private static void ValidateTexts(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (string value in values) RequireText(value);
    }

    private static void RequireText(string value) => ArgumentException.ThrowIfNullOrWhiteSpace(value);

    private static void ValidateJson(string value)
    {
        RequireText(value);
        try { using JsonDocument document = JsonDocument.Parse(value); }
        catch (JsonException) { throw new ArgumentException("Invalid decision JSON payload.", nameof(value)); }
    }
}
