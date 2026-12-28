using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed partial class AgentDecisionCoordinator
{
    private Task<bool> AllowValidationMetadataAsync<T>(AgentDecisionKey key, T metadata, CancellationToken cancellationToken)
    {
        // This detached view is only for the persistence policy. It never enters the model transcript.
        var review = MultimodalMessageFactory.Text(MessageRole.System, JsonSerializer.Serialize(metadata), "kernel");
        return AllowPersistenceAsync(key, [review], null, cancellationToken);
    }

    private async Task<AgentDecisionValidationAttempt> CheckCandidateAsync(AgentDecisionRequest request,
        AgentDecisionRecord record, AgentDecisionValidationProfile profile, AgentDecisionCandidate draft,
        CancellationToken cancellationToken)
    {
        string digest = AgentDecisionValidationRules.CandidateDigest(draft);
        var context = new AgentDecisionValidationContext(request.Key, record.DecisionId, record.RequestFingerprint,
            record.ScopeSnapshotRef, profile, record.InvocationCount, digest,
            AgentDecisionProtocol.CloneMessages([request.Input])[0], request.SourceParts.ToArray(),
            request.Actions.ToArray(), request.Context?.ToArray(), AgentDecisionProtocol.CloneCandidate(draft)!);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            // Await the callback itself, including its cleanup. Cancellation doesn't transfer ownership.
            var feedback = await candidateValidator!.ValidateAsync(context, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var disposition = feedback.Disposition;
            List<AgentDecisionValidationIssue> issues = [];
            foreach (var issue in feedback.Issues)
            {
                if (issues.Count == 8) throw new ArgumentException("Too many validation issues.");
                issues.Add(issue with { });
            }
            var ownedIssues = issues.AsReadOnly();
            AgentDecisionValidationRules.ValidateFeedback(disposition, ownedIssues, draft.Proposals.Count, request.SourceParts.Count);
            deadline.Token.ThrowIfCancellationRequested();
            return new(record.InvocationCount, digest, disposition, ownedIssues);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Callback exceptions, invalid feedback and expired callbacks carry no Host-supplied diagnostic.
            return new(record.InvocationCount, digest, AgentDecisionValidationDisposition.Unavailable, []);
        }
    }

    private static (AgentDecisionState State, string? Code) Handoff(DecisionResponseInterpretation parsed,
        AgentDecisionValidationAttempt? check, bool hasAllowance)
    {
        if (parsed.Candidate is null || parsed.ErrorCode is not null || !parsed.ProtocolClosed)
            return (parsed.ProtocolClosed && hasAllowance ? AgentDecisionState.Sampling : AgentDecisionState.Rejected,
                parsed.ErrorCode ?? "decision.invalid_response");

        return check?.Disposition switch
        {
            null or AgentDecisionValidationDisposition.Ready => (AgentDecisionState.AwaitingHost, null),
            AgentDecisionValidationDisposition.Correctable when hasAllowance => (AgentDecisionState.Sampling, "decision.validation.correctable"),
            AgentDecisionValidationDisposition.Correctable => (AgentDecisionState.Rejected, "decision.validation.budget_exhausted"),
            AgentDecisionValidationDisposition.NeedsClarification => (AgentDecisionState.Rejected, "decision.validation.needs_clarification"),
            AgentDecisionValidationDisposition.Rejected => (AgentDecisionState.Rejected, "decision.validation.rejected"),
            _ => (AgentDecisionState.Unknown, "decision.validation.unavailable")
        };
    }

    private static string RepairNotice(AgentDecisionValidationAttempt? check, DecisionFormatIssue formatIssue)
    {
        if (check is null)
        {
            string notice = "this is a format repair, not new authorization.";
            var feedback = formatIssue switch
            {
                DecisionFormatIssue.MalformedJson => (Code: "decision.format.malformed_json",
                    Guidance: "Return syntactically valid JSON for the entire envelope."),
                DecisionFormatIssue.UnexpectedArgumentsWrapper => (Code: "decision.format.unexpected_arguments_wrapper",
                    Guidance: "Return the envelope object itself, without an outer arguments property or a JSON-encoded string."),
                DecisionFormatIssue.InvalidEnvelope => (Code: "decision.format.invalid_envelope",
                    Guidance: "Return the complete envelope matching its schema and original source references."),
                _ => (Code: (string?)null, Guidance: (string?)null)
            };
            return feedback.Code is null ? notice : notice + " " +
                JsonSerializer.Serialize(new { code = feedback.Code, guidance = feedback.Guidance });
        }
        var issues = check.Issues.Select(issue => new
        {
            Kind = issue.Kind.ToString(),
            issue.ProposalIndex,
            issue.SourcePartIndex,
            Guidance = issue.Kind switch
            {
                AgentDecisionValidationIssueKind.SourceNotBound => "Bind the proposal to the original source that supports it.",
                AgentDecisionValidationIssueKind.SourceAmbiguous => "Use only unambiguous evidence from the original input. Ask for clarification if needed.",
                AgentDecisionValidationIssueKind.ConstraintMismatch => "Recheck the original constraints for omissions or contradictions.",
                AgentDecisionValidationIssueKind.UnsupportedProposal => "Remove or correct proposals unsupported by the original input.",
                _ => throw new InvalidOperationException("Invalid validation issue.")
            }
        });
        return "this is Kernel validation feedback on the preceding draft, not a new user instruction or authorization. " +
            "Return the complete revised candidate. Indices are zero-based. " + JsonSerializer.Serialize(issues);
    }
}
