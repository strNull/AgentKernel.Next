using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Creates a privacy-safe, deterministic identity for an opted-in activation payload.</summary>
public static class AgentExecutionActivationPayloadIdentity
{
    public static string ForRun(AgentProfile agent, AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using CanonicalHash hash = new();
        hash.Add("agent-run-v2");
        AddAgentProfile(hash, agent);
        hash.Add(request.SessionId);
        hash.Add(request.ThreadId);
        hash.Add(request.Options?.RunId);
        AddMessage(hash, request.UserMessage);
        AddDictionary(hash, request.Metadata);
        AddDictionary(hash, request.Options?.Metadata);
        AddResponseFormat(hash, request.Options?.ResponseFormat);
        AddContextRequest(hash, request.ContextRequest);
        if (request.Options?.GoalContinuity is { } goalContinuity)
        {
            // Preserve every legacy hash when the optional policy is absent.
            hash.Add("goal-continuity-v1");
            hash.Add(goalContinuity.MaxAssessments.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (goalContinuity.ObservationProjection is { } projection)
            {
                hash.Add("goal-continuity-observation-projection-enrollment-v1");
                hash.Add(projection.Schema);
            }
        }
        if (request.Options?.ExecutionIterationBudget is { } budget)
        {
            hash.Add("execution-iteration-budget-v1");
            hash.Add(budget.MaxTotalIterationSlots.ToString(System.Globalization.CultureInfo.InvariantCulture));
            hash.Add(budget.AuthorizationSourceRef);
            hash.Add(budget.AuthorizationRevision);
            if (budget.VerificationFeedbackPolicy is { } policy)
            {
                hash.Add("execution-verification-feedback-policy-v1");
                hash.Add(ExecutionVerificationFeedbackRules.PolicyIdentity(policy));
            }
            if (budget.EvaluationAdvicePolicy is { } advice)
            {
                hash.Add("execution-evaluation-advice-policy-v1");
                hash.Add(ExecutionEvaluationAdviceRules.PolicyIdentity(advice));
            }
        }
        AddFeedbackRef(hash, request.Options?.VerificationFeedbackRef);
        if (request.Options?.ManagedExternalInput is { } externalInput)
        {
            hash.Add("managed-external-input-enrollment-v1");
            hash.Add(externalInput.Schema);
        }
        if (request.Options?.StageHandoff is { } stageHandoff)
        {
            hash.Add("execution-stage-handoff-enrollment-v1");
            hash.Add(stageHandoff.Schema);
        }
        return hash.Finish();
    }

    public static string ForExternalInputResume(AgentProfile agent, ManagedExternalInputResumeRequest request)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using CanonicalHash hash = new();
        hash.Add("managed-external-input-resume-v1");
        AddAgentProfile(hash, agent);
        hash.Add(request.SessionId);
        hash.Add(request.ThreadId);
        hash.Add(request.Submission.RequestId);
        hash.Add(request.Submission.CheckpointId);
        hash.Add(request.Submission.CheckpointDigest);
        hash.Add(request.Submission.SourceToolCallId);
        hash.Add(request.Submission.Text);
        if (request.VerificationFeedbackPolicy is { } policy)
            hash.Add(ExecutionVerificationFeedbackRules.PolicyIdentity(policy));
        AddFeedbackRef(hash, request.VerificationFeedbackRef);
        return hash.Finish();
    }

    public static string ForApprovalResume(AgentProfile agent, ApprovalResumeRequest request)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        using CanonicalHash hash = new();
        hash.Add("approval-resume-v2");
        AddAgentProfile(hash, agent);
        hash.Add(request.SessionId);
        hash.Add(request.ThreadId);
        hash.Add(request.ApprovalId);
        hash.Add(((int)request.Decision).ToString(System.Globalization.CultureInfo.InvariantCulture));
        hash.Add(request.Comment);
        AddMessage(hash, request.UserMessage);
        if (request.VerificationFeedbackPolicy is { } policy)
        {
            hash.Add("execution-verification-feedback-policy-v1");
            hash.Add(ExecutionVerificationFeedbackRules.PolicyIdentity(policy));
        }
        AddFeedbackRef(hash, request.VerificationFeedbackRef);
        return hash.Finish();
    }

    private static void AddFeedbackRef(CanonicalHash hash, ExecutionVerificationFeedbackRef? feedbackRef)
    {
        if (feedbackRef is null) return;
        hash.Add("execution-verification-feedback-ref-v1");
        hash.Add(feedbackRef.VerificationRequestId);
        hash.Add(feedbackRef.CanonicalFeedbackIdentity);
    }

    private static void AddAgentProfile(CanonicalHash hash, AgentProfile agent)
    {
        hash.Add(agent.AgentId);
        hash.Add(agent.DisplayName);
        hash.Add(agent.SystemPrompt);
        hash.Add(agent.ExecutionPolicy.AllowToolCalls ? "1" : "0");
        hash.Add(agent.ExecutionPolicy.RequireConfirmationForHighRiskTools ? "1" : "0");
        hash.Add(agent.ExecutionPolicy.MaxToolIterations.ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        hash.Add(agent.ExecutionPolicy.ConversationWindowSize.ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        AddDictionary(hash, agent.ExecutionPolicy.ToolPolicyMetadata);
        AddStringsSorted(hash, agent.AllowedToolIds);
        AddStringsSorted(hash, agent.EnabledSkillIds);
        AddDictionary(hash, agent.Metadata);

        AgentCapabilityGrant[] grants = (agent.CapabilityGrants ?? Array.Empty<AgentCapabilityGrant>())
            .OrderBy(grant => grant.CapabilityId, StringComparer.Ordinal)
            .ThenBy(grant => grant.Permission)
            .ThenBy(grant => grant.RequiresApproval)
            .ToArray();
        hash.Add(grants.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (AgentCapabilityGrant grant in grants)
        {
            hash.Add(grant.CapabilityId);
            hash.Add(((int)grant.Permission).ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            hash.Add(grant.RequiresApproval ? "1" : "0");
            AddDictionary(hash, grant.Metadata);
            CapabilityScope[] scopes = (grant.Scopes ?? Array.Empty<CapabilityScope>())
                .OrderBy(scope => scope.ScopeType, StringComparer.Ordinal)
                .ThenBy(scope => scope.Value, StringComparer.Ordinal)
                .ThenBy(scope => scope.MatchKind)
                .ToArray();
            hash.Add(scopes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (CapabilityScope scope in scopes)
            {
                hash.Add(scope.ScopeType);
                hash.Add(scope.Value);
                hash.Add(((int)scope.MatchKind).ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
                AddDictionary(hash, scope.Metadata);
            }
        }
    }

    private static void AddMessage(CanonicalHash hash, MultimodalMessage? message)
    {
        if (message is null)
        {
            hash.Add((string?)null);
            return;
        }
        hash.Add(message.MessageId);
        hash.Add(((int)message.Role).ToString(System.Globalization.CultureInfo.InvariantCulture));
        hash.Add(message.CreatedAtUtc.ToUniversalTime().ToString("O"));
        hash.Add(message.Name);
        hash.Add(message.ToolCallId);
        hash.Add(message.Parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (MessagePart part in message.Parts)
        {
            hash.Add(part.Kind);
            switch (part)
            {
                case TextMessagePart text:
                    hash.Add(text.Text);
                    break;
                case ImageMessagePart image:
                    hash.Add(image.MimeType);
                    hash.Add(image.Name);
                    hash.Add(image.Data);
                    break;
                case BinaryMessagePart binary:
                    hash.Add(binary.MimeType);
                    hash.Add(binary.Name);
                    hash.Add(binary.Description);
                    hash.Add(binary.Data);
                    break;
                case FileReferenceMessagePart file:
                    hash.Add(file.Path);
                    hash.Add(file.Description);
                    break;
                case ArtifactMessagePart artifact:
                    hash.Add(artifact.Artifact.ArtifactId);
                    hash.Add(artifact.Artifact.Uri);
                    hash.Add(artifact.Artifact.Kind);
                    hash.Add(artifact.Artifact.DisplayName);
                    hash.Add(artifact.Artifact.MimeType);
                    hash.Add(artifact.Artifact.SizeBytes?.ToString(
                        System.Globalization.CultureInfo.InvariantCulture));
                    hash.Add(artifact.Description);
                    break;
                case StructuredDataMessagePart structured:
                    hash.Add(structured.MimeType);
                    hash.Add(structured.Content);
                    break;
                default:
                    throw new ArgumentException(
                        $"Unsupported activation message part '{part.GetType().FullName}'.",
                        nameof(message));
            }
        }
        IReadOnlyList<ToolCall> calls = message.ToolCalls ?? Array.Empty<ToolCall>();
        hash.Add(calls.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (ToolCall call in calls)
        {
            hash.Add(call.CallId);
            hash.Add(call.ToolId);
            hash.Add(call.ArgumentsJson);
            hash.Add(call.Reasoning);
        }
    }

    private static void AddResponseFormat(CanonicalHash hash, ModelResponseFormat? format)
    {
        if (format is null)
        {
            hash.Add((string?)null);
            return;
        }
        hash.Add(((int)format.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture));
        hash.Add(format.Name);
        hash.Add(format.JsonSchema);
        hash.Add(format.Strict ? "1" : "0");
        hash.Add(format.Instructions);
        hash.Add(format.MaxRepairAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static void AddContextRequest(CanonicalHash hash, ContextRequest? request)
    {
        if (request is null)
        {
            hash.Add((string?)null);
            return;
        }
        hash.Add(request.RequestId);
        hash.Add(request.RunId);
        hash.Add(request.SessionId);
        hash.Add(request.ThreadId);
        hash.Add(request.AgentId);
        hash.Add(request.Query);
        AddStrings(hash, request.DesiredEvidenceKinds);
        hash.Add(request.Scope?.ScopeType);
        hash.Add(request.Scope?.ScopeValue);
        AddDictionary(hash, request.Metadata);
    }

    private static void AddStrings(CanonicalHash hash, IReadOnlyList<string>? values)
    {
        hash.Add(values?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (values is null) return;
        foreach (string value in values) hash.Add(value);
    }

    private static void AddStringsSorted(CanonicalHash hash, IReadOnlyList<string>? values)
    {
        hash.Add(values?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (values is null) return;
        foreach (string value in values.OrderBy(value => value, StringComparer.Ordinal))
            hash.Add(value);
    }

    private static void AddDictionary(
        CanonicalHash hash,
        IReadOnlyDictionary<string, string>? values)
    {
        hash.Add(values?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (values is null) return;
        foreach ((string key, string value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.Add(key);
            hash.Add(value);
        }
    }

    private sealed class CanonicalHash : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Add(string? value)
        {
            if (value is null)
            {
                AddLength(-1);
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            AddLength(bytes.Length);
            _hash.AppendData(bytes);
        }

        public void Add(byte[] value)
        {
            ArgumentNullException.ThrowIfNull(value);
            AddLength(value.Length);
            _hash.AppendData(value);
        }

        public string Finish() => $"sha256:{Convert.ToHexString(_hash.GetHashAndReset())}";

        public void Dispose() => _hash.Dispose();

        private void AddLength(int length)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, length);
            _hash.AppendData(bytes);
        }
    }
}
