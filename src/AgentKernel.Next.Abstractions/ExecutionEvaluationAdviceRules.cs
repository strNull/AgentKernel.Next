using System.Text;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Versioned identities for frozen evaluation inputs and advice receipts.</summary>
public static class ExecutionEvaluationAdviceRules
{
    public const int MaximumEvidence = 64;
    public const int MaximumContentBytes = 8192;
    public const int MaximumProjectionBytes = 65536;
    public const int MaximumCriteriaBytes = 16384;

    public static string PolicyIdentity(ExecutionEvaluationAdvicePolicy policy) => Identity("evaluation-advice-policy/v1", policy);
    public static string ProjectionDigest(FrozenEvaluationInput input) => Identity("evaluation-advice-projection/v1",
        new { input.CriteriaContentRef, input.CriteriaText, input.ProjectionRef, input.ProjectionRevision, input.Projection });
    public static string EvaluationId(FrozenEvaluationInput input, ExecutionEvaluationAdvicePolicy policy,
        ExecutionBudgetRuntimeBinding runtime) => EvaluationId(input.Request, input.Manifest.ManifestIdentity, input.ProjectionDigest, policy, runtime);
    public static string EvaluationId(ExecutionVerificationRequest request, string manifestIdentity, string projectionDigest,
        ExecutionEvaluationAdvicePolicy policy, ExecutionBudgetRuntimeBinding runtime) =>
        "evaluation:" + Identity("evaluation-advice/v1", new
        { request.Scope, request.AgentExecutionId, request.StartRequestId, request.VerificationRequestId,
          CriteriaIdentity = ExecutionVerificationFeedbackRules.CriteriaIdentity(request.Policy),
          manifestIdentity, projectionDigest, policy, runtime, PromptVersion = 1, OutputVersion = 1 });
    public static string ContextIdentity(EvaluationDispatchContext context) => Identity("evaluation-dispatch/v1", context);
    public static string AdviceDigest(ExecutionEvaluationAdvice advice, bool fromModel) =>
        Identity("evaluation-advice-result/v1", new { advice, fromModel });

    internal static bool ValidatePolicy(ExecutionEvaluationAdvicePolicy? policy) => policy is not null &&
        Text(policy.ProfileId) && Text(policy.ProfileRevision) && Text(policy.DisclosurePurpose) &&
        Text(policy.DataClassification) && Text(policy.AuthorizationRef) && Text(policy.AuthorizationRevision);

    internal static bool ValidateInput(FrozenEvaluationInput input)
    {
        var r = input.Request;
        var m = input.Manifest;
        if (!ValidRequest(r) || m is null || m.Evidence is null || m.Evidence.Count is < 1 or > MaximumEvidence ||
            m.VerificationRequestId != r.VerificationRequestId ||
            m.CriteriaIdentity != ExecutionVerificationFeedbackRules.CriteriaIdentity(r.Policy) ||
            m.ControlChainIdentity != r.ControlChainIdentity ||
            m.ManifestIdentity != ExecutionVerificationFeedbackRules.ManifestIdentity(m) ||
            input.CriteriaContentRef != r.Policy.CriteriaContentIdentity || !Text(input.ProjectionRef) || !Text(input.ProjectionRevision) ||
            string.IsNullOrWhiteSpace(input.CriteriaText) || Encoding.UTF8.GetByteCount(input.CriteriaText) > MaximumCriteriaBytes ||
            input.Projection is null || input.Projection.Count is < 1 or > MaximumEvidence) return false;
        if (m.Evidence.Any(e => e is null || e.Scope != r.Scope || e.AgentExecutionId != r.AgentExecutionId ||
            e.RunId != r.RunId || e.ObservationGrantRef != r.Policy.ObservationGrantRef ||
            e.ObservationGrantRevision != r.Policy.ObservationGrantRevision ||
            !Text(e.ProducerAuthority) || !Text(e.ProducerId) || !Text(e.ProducerRevision) ||
            !Text(e.TargetIdentity) || !Text(e.SourceVersion) || !Text(e.ContentIdentity) || !Text(e.CausalCoverageIdentity) ||
            e.ToolExecutionId is not null && !Text(e.ToolExecutionId) ||
            e.InvocationId is not null && !Text(e.InvocationId) ||
            e.ApprovalId is not null && !Text(e.ApprovalId))) return false;
        if (m.Evidence.Select(e => (e.ProducerAuthority, e.ProducerId, e.ProducerRevision)).Distinct().Count() != m.Evidence.Count)
            return false;
        HashSet<int> indices = [];
        long total = 0;
        foreach (var p in input.Projection)
        {
            if (p is null || p.EvidenceIndex < 0 || p.EvidenceIndex >= m.Evidence.Count ||
                !indices.Add(p.EvidenceIndex) || string.IsNullOrWhiteSpace(p.Content)) return false;
            int size = Encoding.UTF8.GetByteCount(p.Content);
            if (size > MaximumContentBytes || (total += size) > MaximumProjectionBytes) return false;
        }
        return input.ProjectionDigest == ProjectionDigest(input);
    }

    internal static bool ValidateSlot(ExecutionEvaluationAdviceRecord? slot, ExecutionEvaluationAdvicePolicy? policy)
    {
        if (!ValidatePolicy(policy) || slot is null || !Enum.IsDefined(slot.State)) return false;
        if (slot.State == ExecutionEvaluationAdviceState.Unused) return slot == ExecutionEvaluationAdviceRecord.Unused;
        var c = slot.Context;
        if (c is null || c.Policy != policy || !ValidRequest(c.Request) || !Text(c.ManifestIdentity) ||
            !Text(c.ProjectionDigest) || c.Runtime is null || !Text(c.Runtime.ProviderName) ||
            !Text(c.Runtime.ModelName) || !Text(c.Runtime.CapabilityIdentity) ||
            !Text(c.Runtime.ModelConfigurationRevision) || !Text(c.Runtime.RuntimeIdentity) ||
            c.EvaluationId != EvaluationId(c.Request, c.ManifestIdentity, c.ProjectionDigest, c.Policy, c.Runtime) ||
            slot.CreatedAtUtc <= DateTimeOffset.UnixEpoch || slot.UpdatedAtUtc < slot.CreatedAtUtc) return false;
        if (slot.State == ExecutionEvaluationAdviceState.Charged)
            return slot.Version == 2 && slot.Advice is null && !slot.FromModel &&
                slot.AdviceDigest is null && slot.DiagnosticCode is null && slot.CreatedAtUtc == slot.UpdatedAtUtc;
        if (slot.Version != 3 || slot.DiagnosticCode is not null &&
            (!slot.DiagnosticCode.StartsWith("evaluation_advice.", StringComparison.Ordinal) ||
             slot.DiagnosticCode.Length > 96 || slot.DiagnosticCode.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_'))))
            return false;
        if (slot.State == ExecutionEvaluationAdviceState.Unknown)
            return slot.Advice is null && !slot.FromModel && slot.AdviceDigest is null;
        return slot.Advice is { } advice && ValidAdvice(advice) &&
            (slot.FromModel || advice.Conclusion == ExecutionEvaluationAdviceConclusion.InsufficientInformation && advice.EvidenceIndices.Count == 0) &&
            slot.AdviceDigest == AdviceDigest(advice, slot.FromModel);
    }

    internal static bool ValidAdvice(ExecutionEvaluationAdvice advice) =>
        Enum.IsDefined(advice.Conclusion) && advice.EvidenceIndices is not null && advice.Gaps is not null &&
        advice.EvidenceIndices.Count <= MaximumEvidence && advice.EvidenceIndices.All(i => i >= 0 && i < MaximumEvidence) &&
        advice.EvidenceIndices.Distinct().Count() == advice.EvidenceIndices.Count &&
        advice.Gaps.Count <= 8 && advice.Gaps.All(Enum.IsDefined) && advice.Gaps.Distinct().Count() == advice.Gaps.Count &&
        (advice.Conclusion == ExecutionEvaluationAdviceConclusion.InsufficientInformation || advice.EvidenceIndices.Count > 0);

    private static bool ValidRequest(ExecutionVerificationRequest? r) => r is not null && r.Scope is not null &&
        Text(r.Scope.SessionId) && Text(r.Scope.AgentId) && Text(r.AgentExecutionId) && Text(r.StartRequestId) &&
        r.ExpectedExecutionVersion > 0 && r.EntryVersion > 0 && Text(r.AcceptedExitReceiptId) &&
        Text(r.PolicyFingerprint) && Text(r.ControlChainIdentity) && Text(r.RunId) && Text(r.AdmissionId) &&
        Text(r.ActivationId) && Text(r.EntryFingerprint) && ExecutionVerificationFeedbackRules.ValidatePolicy(r.Policy);
    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 2048;
    private static string Identity<T>(string domain, T value) =>
        AgentDecisionValidationRules.Hash(JsonSerializer.Serialize(new { domain, value }));
}
