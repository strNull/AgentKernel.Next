using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认 Agent 配置校验器。
/// 只检查通用配置一致性，不绑定任何垂直业务。
/// </summary>
public sealed class DefaultAgentProfileValidator : IAgentProfileValidator
{
    public static DefaultAgentProfileValidator Instance { get; } = new();

    private DefaultAgentProfileValidator()
    {
    }

    public async Task<AgentProfileValidationResult> ValidateAsync(
        AgentProfileValidationRequest request,
        IToolCatalog toolCatalog,
        ICapabilityRegistry capabilityRegistry,
        ISkillRegistry skillRegistry,
        IAgentPolicyEvaluator policyEvaluator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(toolCatalog);
        ArgumentNullException.ThrowIfNull(capabilityRegistry);
        ArgumentNullException.ThrowIfNull(skillRegistry);
        ArgumentNullException.ThrowIfNull(policyEvaluator);
        cancellationToken.ThrowIfCancellationRequested();

        AgentProfile agent = request.Agent;
        List<AgentProfileValidationIssue> issues = new();

        ValidateRequiredFields(agent, issues);
        ValidateExecutionPolicy(agent, issues);
        ValidateAllowedTools(agent, toolCatalog, policyEvaluator, issues);
        await ValidateEnabledSkillsAsync(agent, skillRegistry, issues, cancellationToken);
        ValidateCapabilityGrants(agent, capabilityRegistry, issues);

        return new AgentProfileValidationResult(agent, issues);
    }

    private static void ValidateRequiredFields(
        AgentProfile agent,
        List<AgentProfileValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(agent.AgentId))
        {
            issues.Add(Issue(
                AgentProfileValidationIssueCodes.AgentIdRequired,
                AgentProfileValidationSeverity.Error,
                AgentProfileValidationIssueKind.RequiredField,
                "Agent id is required."));
        }

        if (string.IsNullOrWhiteSpace(agent.DisplayName))
        {
            issues.Add(Issue(
                AgentProfileValidationIssueCodes.DisplayNameRequired,
                AgentProfileValidationSeverity.Error,
                AgentProfileValidationIssueKind.RequiredField,
                "Agent display name is required."));
        }

        if (string.IsNullOrWhiteSpace(agent.SystemPrompt))
        {
            issues.Add(Issue(
                AgentProfileValidationIssueCodes.SystemPromptEmpty,
                AgentProfileValidationSeverity.Warning,
                AgentProfileValidationIssueKind.RequiredField,
                "Agent system prompt is empty."));
        }
    }

    private static void ValidateExecutionPolicy(
        AgentProfile agent,
        List<AgentProfileValidationIssue> issues)
    {
        if (agent.ExecutionPolicy.MaxToolIterations <= 0)
        {
            issues.Add(Issue(
                AgentProfileValidationIssueCodes.MaxToolIterationsInvalid,
                AgentProfileValidationSeverity.Error,
                AgentProfileValidationIssueKind.ExecutionPolicy,
                "Max tool iterations must be greater than zero.",
                metadata: new Dictionary<string, string>
                {
                    [AgentExecutionPolicyMetadataKeys.MaxToolIterations] =
                        agent.ExecutionPolicy.MaxToolIterations.ToString()
                }));
        }

        if (agent.ExecutionPolicy.ConversationWindowSize <= 0)
        {
            issues.Add(Issue(
                AgentProfileValidationIssueCodes.ConversationWindowSizeInvalid,
                AgentProfileValidationSeverity.Error,
                AgentProfileValidationIssueKind.ExecutionPolicy,
                "Conversation window size must be greater than zero."));
        }
    }

    private static void ValidateAllowedTools(
        AgentProfile agent,
        IToolCatalog toolCatalog,
        IAgentPolicyEvaluator policyEvaluator,
        List<AgentProfileValidationIssue> issues)
    {
        if (agent.AllowedToolIds is null || agent.AllowedToolIds.Count == 0)
        {
            return;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string toolId in agent.AllowedToolIds)
        {
            if (string.IsNullOrWhiteSpace(toolId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.ToolIdRequired,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.ToolAllowlist,
                    "Allowed tool id is required."));
                continue;
            }

            if (!seen.Add(toolId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.DuplicateToolId,
                    AgentProfileValidationSeverity.Warning,
                    AgentProfileValidationIssueKind.ToolAllowlist,
                    $"Allowed tool '{toolId}' is duplicated.",
                    toolId: toolId));
                continue;
            }

            if (!toolCatalog.TryGetDefinition(toolId, out ToolDefinition? definition) ||
                definition is null)
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.ToolNotFound,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.ToolAllowlist,
                    $"Allowed tool '{toolId}' was not found in the tool catalog.",
                    toolId: toolId));
                continue;
            }

            ToolPolicyDecision decision = policyEvaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(
                agent,
                definition));
            if (!decision.IsAllowed)
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.ExplicitToolDeniedByPolicy,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.PolicyDecision,
                    decision.Reason ?? $"Allowed tool '{toolId}' is denied by policy.",
                    toolId: toolId,
                    capabilityId: definition.CapabilityId,
                    metadata: BuildPolicyMetadata(decision)));
            }
        }
    }

    private static async Task ValidateEnabledSkillsAsync(
        AgentProfile agent,
        ISkillRegistry skillRegistry,
        List<AgentProfileValidationIssue> issues,
        CancellationToken cancellationToken)
    {
        if (agent.EnabledSkillIds is null || agent.EnabledSkillIds.Count == 0)
        {
            return;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> availableSkillIds = (await skillRegistry.GetSkillsAsync(
                agent with { EnabledSkillIds = null },
                cancellationToken))
            .Select(skill => skill.SkillId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string skillId in agent.EnabledSkillIds)
        {
            if (string.IsNullOrWhiteSpace(skillId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.SkillIdRequired,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.SkillAllowlist,
                    "Enabled skill id is required."));
                continue;
            }

            if (!seen.Add(skillId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.DuplicateSkillId,
                    AgentProfileValidationSeverity.Warning,
                    AgentProfileValidationIssueKind.SkillAllowlist,
                    $"Enabled skill '{skillId}' is duplicated."));
                continue;
            }

            if (!availableSkillIds.Contains(skillId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.SkillNotFound,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.SkillAllowlist,
                    $"Enabled skill '{skillId}' was not found in the skill registry."));
            }
        }
    }

    private static void ValidateCapabilityGrants(
        AgentProfile agent,
        ICapabilityRegistry capabilityRegistry,
        List<AgentProfileValidationIssue> issues)
    {
        if (agent.CapabilityGrants is null || agent.CapabilityGrants.Count == 0)
        {
            return;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (AgentCapabilityGrant grant in agent.CapabilityGrants)
        {
            if (string.IsNullOrWhiteSpace(grant.CapabilityId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.CapabilityIdRequired,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.CapabilityGrant,
                    "Capability grant id is required."));
                continue;
            }

            if (!seen.Add(grant.CapabilityId))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.DuplicateCapabilityGrant,
                    AgentProfileValidationSeverity.Warning,
                    AgentProfileValidationIssueKind.CapabilityGrant,
                    $"Capability grant '{grant.CapabilityId}' is duplicated.",
                    capabilityId: grant.CapabilityId));
            }

            if (!capabilityRegistry.TryGetDefinition(grant.CapabilityId, out _))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.CapabilityNotFound,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.CapabilityGrant,
                    $"Capability grant '{grant.CapabilityId}' was not found in the capability registry.",
                    capabilityId: grant.CapabilityId));
            }

            if (grant.Permission == CapabilityPermission.None)
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.CapabilityPermissionNone,
                    AgentProfileValidationSeverity.Warning,
                    AgentProfileValidationIssueKind.CapabilityGrant,
                    $"Capability grant '{grant.CapabilityId}' grants no permission.",
                    capabilityId: grant.CapabilityId));
            }

            ValidateScopes(grant, issues);
        }
    }

    private static void ValidateScopes(
        AgentCapabilityGrant grant,
        List<AgentProfileValidationIssue> issues)
    {
        if (grant.Scopes is null || grant.Scopes.Count == 0)
        {
            return;
        }

        foreach (CapabilityScope scope in grant.Scopes)
        {
            if (string.IsNullOrWhiteSpace(scope.ScopeType))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.ScopeTypeRequired,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.CapabilityScope,
                    $"Scope type is required for capability grant '{grant.CapabilityId}'.",
                    capabilityId: grant.CapabilityId));
            }

            if (string.IsNullOrWhiteSpace(scope.Value))
            {
                issues.Add(Issue(
                    AgentProfileValidationIssueCodes.ScopeValueRequired,
                    AgentProfileValidationSeverity.Error,
                    AgentProfileValidationIssueKind.CapabilityScope,
                    $"Scope value is required for capability grant '{grant.CapabilityId}'.",
                    capabilityId: grant.CapabilityId,
                    metadata: new Dictionary<string, string>
                    {
                        [PolicyDecisionMetadataKeys.ScopeType] = scope.ScopeType
                    }));
            }
        }
    }

    private static AgentProfileValidationIssue Issue(
        string code,
        AgentProfileValidationSeverity severity,
        AgentProfileValidationIssueKind kind,
        string message,
        string? toolId = null,
        string? capabilityId = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentProfileValidationIssue(
            code,
            severity,
            kind,
            message,
            toolId,
            capabilityId,
            metadata);
    }

    private static IReadOnlyDictionary<string, string>? BuildPolicyMetadata(ToolPolicyDecision decision)
    {
        if (decision.Code is null && decision.Metadata is null)
        {
            return null;
        }

        Dictionary<string, string> metadata = decision.Metadata is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(decision.Metadata);
        if (decision.Code is not null)
        {
            metadata[PolicyDecisionMetadataKeys.PolicyCode] = decision.Code;
        }

        return metadata;
    }
}
