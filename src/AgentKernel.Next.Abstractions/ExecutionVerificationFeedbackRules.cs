using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Identity and provenance checks; business evidence truth remains the trusted Host's responsibility.</summary>
public static class ExecutionVerificationFeedbackRules
{
    public const string StateSchema = "execution-iteration-budget-verification-v2";
    public const string StartSchema = "agent-execution-start-budget-verification-v2";
    public const string ContinuationSchema = "agent-execution-continuation-budget-verification-v2";
    public const string StoreProtocol = "execution-verification-feedback-store-v1";
    public const string FeedbackSchema = "execution-verification-feedback-v1";
    public const int MaximumEnvelopeBytes = 16 * 1024;
    public const int MaximumGapSummaryBytes = 4 * 1024;

    /// <summary>
    /// Computes the existing control-chain identity, including concrete message-part payloads.
    /// Sources must be in causal order, oldest first; their order is significant.
    /// </summary>
    /// <remarks>
    /// Returns uppercase SHA256 of canonical JSON, without a prefix. This is an identity rule,
    /// not source validation or authorization: the Host must independently verify the exact
    /// immutable sources before comparing their identity with an authorization binding.
    /// </remarks>
    public static string ControlChainIdentity(IReadOnlyList<GoalContinuityControlSource> controlSources)
    {
        // MessagePart is polymorphic. Hashing the base record alone drops text/media content.
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(controlSources.Select(c => new
        {
            c.RequestId, c.RunId, UserMessage = ControlMessage(c.UserMessage)
        })));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream)) WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));

        static System.Text.Json.Nodes.JsonNode ControlMessage(MultimodalMessage message)
        {
            System.Text.Json.Nodes.JsonNode node = JsonSerializer.SerializeToNode(message)!;
            node["Parts"] = JsonSerializer.SerializeToNode(message.Parts.Select(p => JsonSerializer.SerializeToElement(p, p.GetType())));
            return node;
        }
    }

    public static string PolicyIdentity(ExecutionVerificationFeedbackPolicy policy) => Identity("verification-policy-v1", policy);
    public static string RequestIdentity(ExecutionVerificationRequest request) => "verification:v1:" + Identity("verification-request-v1", new
    {
        request.Scope, request.AgentExecutionId, request.StartRequestId, request.ExpectedExecutionVersion,
        request.AcceptedExitReceiptId, request.PolicyFingerprint, request.Policy, request.ControlChainIdentity,
        request.RunId, request.AdmissionId, request.ActivationId, request.EntryVersion, request.EntryFingerprint
    });
    public static string CreateFeedbackRequestId(ExecutionVerificationRequest request) => "verification-feedback:v1:" +
        Identity("verification-feedback-request-v1", request.VerificationRequestId);
    public static string FeedbackIdentity(ExecutionVerificationFeedback feedback) => Identity("verification-feedback-envelope-v1", feedback);
    public static ExecutionVerificationFeedbackRef CreateFeedbackRef(ExecutionVerificationFeedback feedback) =>
        new(feedback.Request.VerificationRequestId, FeedbackIdentity(feedback));
    public static string ManifestIdentity(ExecutionVerificationEvidenceManifest manifest) => Identity("verification-manifest-v1", new
    { manifest.VerificationRequestId, manifest.CriteriaIdentity, manifest.ControlChainIdentity, manifest.Evidence });
    public static string CriteriaIdentity(ExecutionVerificationFeedbackPolicy policy) => Identity("verification-criteria-v1", new
    { policy.CriteriaAuthority, policy.CriteriaId, policy.CriteriaRevision, policy.CriteriaContentIdentity });
    public static string PreparedContextIdentity(PreparedTerminalizationAuthorizationContext context) =>
        Identity("prepared-terminalization-only-v1", context.Outcome);

    public static bool ValidatePolicy(ExecutionVerificationFeedbackPolicy? policy) => policy is not null && Present(
        policy.AuthorizationRef, policy.AuthorizationRevision, policy.CriteriaAuthority, policy.CriteriaId,
        policy.CriteriaRevision, policy.CriteriaContentIdentity, policy.VerifierAuthority, policy.VerifierRevision,
        policy.ObservationGrantRef, policy.ObservationGrantRevision) &&
        (policy.BudgetExhaustedVerification is null ||
         policy.BudgetExhaustedVerification.Schema == ExecutionBudgetExhaustedVerificationPolicy.SupportedSchema ||
         policy.BudgetExhaustedVerification.Schema == ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema);

    public static ExecutionVerificationRequest? CreateRequest(AgentExecutionSnapshot snapshot) =>
        snapshot.AcceptedExitReceipt is { } exit ? CreateRequest(snapshot, exit.CommittedExecutionVersion, exit.ExitReceiptId) : null;

    public static ExecutionVerificationRequest? CreateRequest(AgentExecutionSnapshot snapshot, long expectedVersion, string exitId)
    {
        if (snapshot.IterationBudget is not { Policy.VerificationFeedbackPolicy: { } policy } state ||
            snapshot.Start is not { } start || !ValidatePolicy(policy)) return null;
        RunExitReceipt? exit = snapshot.ExitReceipts.SingleOrDefault(e => e.ExitReceiptId == exitId);
        ExecutionRunBudgetReservation? reservation = state.Reservations.SingleOrDefault(r => r.RunId == exit?.RunId);
        if (exit is null || reservation is null || expectedVersion != exit.CommittedExecutionVersion) return null;
        return new(snapshot.Scope, snapshot.Record.AgentExecutionId, start.RequestId, expectedVersion, exitId,
            state.PolicyFingerprint, policy, reservation.RealControl.ControlChainIdentity, exit.RunId,
            exit.AdmissionId, exit.ActivationId, exit.EntryVersion, exit.EntryFingerprint);
    }

    public static bool ValidateFeedback(ExecutionVerificationFeedback? feedback)
    {
        if (feedback?.Request is not { } request || feedback.Schema != FeedbackSchema || !ValidatePolicy(request.Policy) ||
            (feedback.ContinuationReadiness is { } readiness &&
             (readiness != ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue ||
              feedback.Conclusion != ExecutionVerificationConclusion.NotSatisfied ||
              request.Policy.BudgetExhaustedVerification?.Schema != ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema)) ||
            !Enum.IsDefined(feedback.Conclusion) || !Present(request.Scope?.SessionId, request.Scope?.AgentId,
                request.AgentExecutionId, request.StartRequestId, request.AcceptedExitReceiptId,
                request.PolicyFingerprint, request.ControlChainIdentity, request.RunId, request.AdmissionId,
                request.ActivationId, request.EntryFingerprint, feedback.ObservationIdentity) ||
            request.ExpectedExecutionVersion < 1 || request.EntryVersion < 1 ||
            feedback.VerificationRef is not { } reference || reference.Schema != AgentExecutionVerificationReference.SupportedSchema ||
            reference.Authority != request.Policy.VerifierAuthority || !Present(reference.Id, reference.Revision, reference.ContentIdentity) ||
            feedback.Manifest is not { } manifest || manifest.Evidence is null ||
            manifest.VerificationRequestId != request.VerificationRequestId || manifest.CriteriaIdentity != CriteriaIdentity(request.Policy) ||
            manifest.ControlChainIdentity != request.ControlChainIdentity || manifest.ManifestIdentity != ManifestIdentity(manifest) ||
            feedback.GapSummary is null || Encoding.UTF8.GetByteCount(feedback.GapSummary) > MaximumGapSummaryBytes ||
            Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(feedback)) > MaximumEnvelopeBytes ||
            (feedback.Conclusion != ExecutionVerificationConclusion.Indeterminate && manifest.Evidence.Count == 0)) return false;
        return manifest.Evidence.All(e => e is not null && e.Scope == request.Scope &&
            e.AgentExecutionId == request.AgentExecutionId && e.RunId == request.RunId &&
            e.ObservationGrantRef == request.Policy.ObservationGrantRef && e.ObservationGrantRevision == request.Policy.ObservationGrantRevision &&
            Present(e.ProducerAuthority, e.ProducerId, e.ProducerRevision, e.TargetIdentity, e.SourceVersion,
                e.ContentIdentity, e.CausalCoverageIdentity) &&
            (e.InvocationId is null || Present(e.InvocationId)) &&
            (e.ToolExecutionId is null || Present(e.ToolExecutionId)) &&
            (e.ApprovalId is null || Present(e.ApprovalId))) &&
            manifest.Evidence.Select(e => (e.ProducerAuthority, e.ProducerId, e.ProducerRevision)).Distinct().Count() == manifest.Evidence.Count;
    }

    public static bool HasNovelFeedback(AgentExecutionSnapshot snapshot, ExecutionVerificationFeedback feedback, long beforeVersion = long.MaxValue) =>
        !snapshot.Continuations.Where(c => c.BoundExecutionVersion < beforeVersion).Select(c => c.VerificationFeedback).Any(prior =>
            prior is not null && CriteriaIdentity(prior.Request.Policy) == CriteriaIdentity(feedback.Request.Policy) &&
            prior.Request.ControlChainIdentity == feedback.Request.ControlChainIdentity && prior.ObservationIdentity == feedback.ObservationIdentity);

    public static bool MatchesBoundary(AgentExecutionSnapshot snapshot, ExecutionVerificationFeedback feedback,
        long expectedVersion, string exitId) => ValidateFeedback(feedback) &&
        CreateRequest(snapshot, expectedVersion, exitId) is { } expected && expected == feedback.Request;

    public static ExecutionVerificationFeedback? GetFeedback(AgentExecutionSnapshot snapshot, string admissionId)
    {
        string? runId = snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == admissionId)?.Plan.RunId;
        if (runId is null) return null;
        ExecutionRunBudgetReservation? reservation = snapshot.IterationBudget?.Reservations.SingleOrDefault(r => r.RunId == runId);
        return reservation?.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback ?
            snapshot.Continuations.SingleOrDefault(c => c.RequestId == reservation.SourceRequestId)?.VerificationFeedback : null;
    }

    public static VerificationFeedbackActivationProof? CreateVerificationFeedbackProof(AgentExecutionSnapshot snapshot, string admissionId)
    {
        if (!ExecutionIterationBudgetRules.Allows(snapshot, admissionId) || snapshot.IterationBudget is not { } state ||
            snapshot.Start is not { } start || GetFeedback(snapshot, admissionId) is not { } feedback) return null;
        ExecutionContinuationRecord owner = snapshot.Continuations.Single(c => c.Plan.AdmissionId == admissionId);
        ExecutionRunBudgetReservation reservation = state.Reservations.Single(r => r.RunId == owner.Plan.RunId);
        return new(snapshot.Scope, snapshot.Record.AgentExecutionId, start.RequestId, state.PolicyFingerprint,
            reservation.SourceRequestId, reservation.ReservationId, reservation.RunId, reservation.AdmissionId,
            reservation.ActivationId, owner.Plan.AdmissionId, owner.Plan.ActivationId,
            reservation.PredecessorExitReceiptId!, reservation.RealControl, CreateFeedbackRef(feedback))
        {
            CurrentFence = snapshot.Admission?.AdmissionId == admissionId && snapshot.Admission.ActivationReceipt is { } activation ?
                AgentExecutionActivationFence.FromReceipt(activation) with { ContinuationRequestId = owner.RequestId } : null
        };
    }

    private static bool Present(params string?[] values) => values.All(v => !string.IsNullOrWhiteSpace(v));
    private static string Identity<T>(string domain, T value)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream)) WriteCanonical(writer, document.RootElement);
        byte[] body = stream.ToArray();
        string prefix = domain.Length.ToString(CultureInfo.InvariantCulture) + ":" + domain + body.Length.ToString(CultureInfo.InvariantCulture) + ":";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix).Concat(body).ToArray())).ToLowerInvariant();
    }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty p in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(p.Name); WriteCanonical(writer, p.Value); }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (JsonElement item in element.EnumerateArray()) WriteCanonical(writer, item); writer.WriteEndArray(); }
        else element.WriteTo(writer);
    }
}
