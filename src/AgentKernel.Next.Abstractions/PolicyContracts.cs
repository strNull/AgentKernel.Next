namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Request used to evaluate whether an agent may use a tool.
/// </summary>
public sealed record ToolPolicyEvaluationRequest(
    AgentProfile Agent,
    ToolDefinition ToolDefinition,
    ToolCall? ToolCall = null,
    SessionDescriptor? Session = null,
    ConversationThread? Thread = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public static class ToolPolicyDecisionCodes
{
    public const string Allowed = "tool.policy.allowed";
    public const string ApprovalRequired = "tool.policy.approvalRequired";
    public const string ToolNotFound = "tool.policy.toolNotFound";
    public const string ToolCallsDisabled = "tool.policy.toolCallsDisabled";
    public const string ToolNotAllowed = "tool.policy.toolNotAllowed";
    public const string CapabilityGrantMissing = "tool.policy.capabilityGrantMissing";
    public const string CapabilityScopeDenied = "tool.policy.capabilityScopeDenied";
}

/// <summary>
/// Metadata keys used by generic policy decisions and policy audit records.
/// </summary>
public static class PolicyDecisionMetadataKeys
{
    public const string PolicyCode = "policyCode";
    public const string ToolId = "toolId";
    public const string CapabilityId = "capabilityId";
    public const string RequiredPermission = "requiredPermission";
    public const string RequiredGrant = "requiredGrant";
    public const string CapabilityDecision = "capabilityDecision";
    public const string EvaluatedPolicy = "evaluatedPolicy";
    public const string DecisionStage = "decisionStage";
    public const string ScopeType = "scopeType";
    public const string ScopeValue = "scopeValue";
    public const string ScopeMatchKind = "scopeMatchKind";
}

/// <summary>
/// Stable diagnostic codes describing the capability-specific part of a tool policy decision.
/// </summary>
public static class CapabilityPolicyDecisionCodes
{
    public const string NotEvaluated = "capability.notEvaluated";
    public const string NotRequired = "capability.notRequired";
    public const string Allowed = "capability.allowed";
    public const string DeniedMissingGrant = "capability.deniedMissingGrant";
    public const string DeniedScope = "capability.deniedScope";
}

/// <summary>
/// Stable stages used to identify where a tool policy decision was produced.
/// </summary>
public static class ToolPolicyDecisionStages
{
    public const string RequestMode = "requestMode";
    public const string AgentAllowlist = "agentAllowlist";
    public const string CapabilityPolicy = "capabilityPolicy";
}

/// <summary>
/// Decision returned by an agent policy evaluator for a tool.
/// </summary>
public sealed record ToolPolicyDecision(
    bool IsAllowed,
    bool RequiresApproval,
    string? Reason = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? Code = null)
{
    public static ToolPolicyDecision Allow(
        bool requiresApproval = false,
        string? reason = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string? code = null)
    {
        return new ToolPolicyDecision(
            true,
            requiresApproval,
            reason,
            metadata,
            code ?? (requiresApproval ? ToolPolicyDecisionCodes.ApprovalRequired : ToolPolicyDecisionCodes.Allowed));
    }

    public static ToolPolicyDecision Deny(
        string reason,
        string? code = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ToolPolicyDecision(false, false, reason, metadata, code);
    }
}

/// <summary>
/// Evaluates generic agent execution policy for tool use.
/// </summary>
public interface IAgentPolicyEvaluator
{
    ToolPolicyDecision EvaluateToolUse(ToolPolicyEvaluationRequest request);
}
