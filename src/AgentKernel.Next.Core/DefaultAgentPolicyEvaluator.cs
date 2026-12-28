using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default generic policy evaluator for agent tool use.
/// </summary>
public sealed class DefaultAgentPolicyEvaluator : IAgentPolicyEvaluator
{
    private const string EvaluatedPolicyName = nameof(DefaultAgentPolicyEvaluator);

    public ToolPolicyDecision EvaluateToolUse(ToolPolicyEvaluationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        AgentProfile agent = request.Agent;
        ToolDefinition toolDefinition = request.ToolDefinition;

        if (!agent.ExecutionPolicy.AllowToolCalls)
        {
            return ToolPolicyDecision.Deny(
                "Tool calls are disabled by the agent execution policy.",
                ToolPolicyDecisionCodes.ToolCallsDisabled,
                CreateDiagnosticMetadata(
                    toolDefinition,
                    CapabilityPolicyDecisionCodes.NotEvaluated,
                    ToolPolicyDecisionStages.RequestMode));
        }

        if (agent.AllowedToolIds is { Count: > 0 } &&
            !agent.AllowedToolIds.Contains(toolDefinition.ToolId, StringComparer.OrdinalIgnoreCase))
        {
            return ToolPolicyDecision.Deny(
                "Tool call was denied because the tool is not in the agent allowlist.",
                ToolPolicyDecisionCodes.ToolNotAllowed,
                CreateDiagnosticMetadata(
                    toolDefinition,
                    CapabilityPolicyDecisionCodes.NotEvaluated,
                    ToolPolicyDecisionStages.AgentAllowlist));
        }

        CapabilityGrantMatch grantMatch = MatchRequiredCapabilityGrant(agent, toolDefinition);
        if (!grantMatch.IsAllowed)
        {
            return ToolPolicyDecision.Deny(
                grantMatch.Reason ?? "Tool call was denied because the agent lacks the required capability grant.",
                grantMatch.Code,
                grantMatch.Metadata);
        }

        bool requiresApproval = RequiresApproval(agent, toolDefinition);
        return ToolPolicyDecision.Allow(
            requiresApproval,
            grantMatch.Reason ?? "Tool call is allowed by the default agent policy.",
            grantMatch.Metadata,
            code: requiresApproval ? ToolPolicyDecisionCodes.ApprovalRequired : ToolPolicyDecisionCodes.Allowed);
    }

    private static CapabilityGrantMatch MatchRequiredCapabilityGrant(AgentProfile agent, ToolDefinition toolDefinition)
    {
        if (string.IsNullOrWhiteSpace(toolDefinition.CapabilityId))
        {
            return CapabilityGrantMatch.Allow(
                "Tool call is allowed because the tool does not require a capability grant.",
                CreateDiagnosticMetadata(
                    toolDefinition,
                    CapabilityPolicyDecisionCodes.NotRequired,
                    ToolPolicyDecisionStages.CapabilityPolicy));
        }

        AgentCapabilityGrant[] candidateGrants = agent.CapabilityGrants?.Where(grant =>
            grant.CapabilityId.Equals(toolDefinition.CapabilityId, StringComparison.OrdinalIgnoreCase) &&
            grant.Permission >= toolDefinition.RequiredPermission).ToArray()
            ?? Array.Empty<AgentCapabilityGrant>();
        if (candidateGrants.Length == 0)
        {
            return CapabilityGrantMatch.Deny(
                $"Tool '{toolDefinition.ToolId}' was denied because the agent does not have capability grant '{FormatRequiredGrant(toolDefinition)}'.",
                ToolPolicyDecisionCodes.CapabilityGrantMissing,
                CreateDiagnosticMetadata(
                    toolDefinition,
                    CapabilityPolicyDecisionCodes.DeniedMissingGrant,
                    ToolPolicyDecisionStages.CapabilityPolicy));
        }

        if (toolDefinition.RequiredScopes is null || toolDefinition.RequiredScopes.Count == 0)
        {
            return CapabilityGrantMatch.Allow(
                $"Tool call is allowed by capability grant '{FormatRequiredGrant(toolDefinition)}'.",
                CreateDiagnosticMetadata(
                    toolDefinition,
                    CapabilityPolicyDecisionCodes.Allowed,
                    ToolPolicyDecisionStages.CapabilityPolicy));
        }

        foreach (CapabilityScope requiredScope in toolDefinition.RequiredScopes)
        {
            if (!candidateGrants.Any(grant => IsScopeAllowed(grant, requiredScope)))
            {
                return CapabilityGrantMatch.Deny(
                    $"Tool call was denied because capability scope '{requiredScope.ScopeType}:{requiredScope.Value}' is not granted.",
                    ToolPolicyDecisionCodes.CapabilityScopeDenied,
                    CreateDiagnosticMetadata(
                        toolDefinition,
                        CapabilityPolicyDecisionCodes.DeniedScope,
                        ToolPolicyDecisionStages.CapabilityPolicy,
                        requiredScope));
            }
        }

        return CapabilityGrantMatch.Allow(
            $"Tool call is allowed by scoped capability grant '{FormatRequiredGrant(toolDefinition)}'.",
            CreateDiagnosticMetadata(
                toolDefinition,
                CapabilityPolicyDecisionCodes.Allowed,
                ToolPolicyDecisionStages.CapabilityPolicy));
    }

    private static IReadOnlyDictionary<string, string> CreateDiagnosticMetadata(
        ToolDefinition toolDefinition,
        string capabilityDecision,
        string decisionStage,
        CapabilityScope? requiredScope = null)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [PolicyDecisionMetadataKeys.ToolId] = toolDefinition.ToolId,
            [PolicyDecisionMetadataKeys.CapabilityDecision] = capabilityDecision,
            [PolicyDecisionMetadataKeys.EvaluatedPolicy] = EvaluatedPolicyName,
            [PolicyDecisionMetadataKeys.DecisionStage] = decisionStage
        };

        if (!string.IsNullOrWhiteSpace(toolDefinition.CapabilityId))
        {
            metadata[PolicyDecisionMetadataKeys.CapabilityId] = toolDefinition.CapabilityId;
            metadata[PolicyDecisionMetadataKeys.RequiredPermission] = toolDefinition.RequiredPermission.ToString();
            metadata[PolicyDecisionMetadataKeys.RequiredGrant] = FormatRequiredGrant(toolDefinition);
        }

        if (requiredScope is not null)
        {
            metadata[PolicyDecisionMetadataKeys.ScopeType] = requiredScope.ScopeType;
            metadata[PolicyDecisionMetadataKeys.ScopeValue] = requiredScope.Value;
            metadata[PolicyDecisionMetadataKeys.ScopeMatchKind] = requiredScope.MatchKind.ToString();
        }

        return metadata;
    }

    private static string FormatRequiredGrant(ToolDefinition toolDefinition)
    {
        return $"{toolDefinition.CapabilityId}:{toolDefinition.RequiredPermission}";
    }

    private static bool RequiresApproval(AgentProfile agent, ToolDefinition toolDefinition)
    {
        if (toolDefinition.RequiresConfirmation)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(toolDefinition.CapabilityId) &&
            agent.CapabilityGrants?.Any(grant =>
                grant.RequiresApproval &&
                grant.CapabilityId.Equals(toolDefinition.CapabilityId, StringComparison.OrdinalIgnoreCase) &&
                grant.Permission >= toolDefinition.RequiredPermission) == true)
        {
            return true;
        }

        if (!agent.ExecutionPolicy.RequireConfirmationForHighRiskTools)
        {
            return false;
        }

        return toolDefinition.RiskLevel >= ToolRiskLevel.High;
    }

    private static bool IsScopeAllowed(AgentCapabilityGrant grant, CapabilityScope requiredScope)
    {
        if (grant.Scopes is null || grant.Scopes.Count == 0)
        {
            return true;
        }

        return grant.Scopes.Any(grantedScope => ScopeMatches(grantedScope, requiredScope));
    }

    private static bool ScopeMatches(CapabilityScope grantedScope, CapabilityScope requiredScope)
    {
        if (!grantedScope.ScopeType.Equals(requiredScope.ScopeType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return grantedScope.MatchKind switch
        {
            CapabilityScopeMatchKind.Any => true,
            CapabilityScopeMatchKind.Prefix => requiredScope.Value.StartsWith(grantedScope.Value, StringComparison.OrdinalIgnoreCase),
            _ => grantedScope.Value.Equals(requiredScope.Value, StringComparison.OrdinalIgnoreCase)
        };
    }

    private sealed record CapabilityGrantMatch(
        bool IsAllowed,
        string? Reason = null,
        string? Code = null,
        IReadOnlyDictionary<string, string>? Metadata = null)
    {
        public static CapabilityGrantMatch Allow(
            string reason,
            IReadOnlyDictionary<string, string> metadata)
        {
            return new CapabilityGrantMatch(true, reason, Metadata: metadata);
        }

        public static CapabilityGrantMatch Deny(
            string reason,
            string? code = null,
            IReadOnlyDictionary<string, string>? metadata = null)
        {
            return new CapabilityGrantMatch(false, reason, code, metadata);
        }
    }
}
