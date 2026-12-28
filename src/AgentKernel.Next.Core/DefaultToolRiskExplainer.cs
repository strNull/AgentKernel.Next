using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 默认工具风险解释器。
/// 只解释工具定义和策略决策中的通用风险，不绑定任何垂直业务。
/// </summary>
public sealed class DefaultToolRiskExplainer : IToolRiskExplainer
{
    public static DefaultToolRiskExplainer Instance { get; } = new();

    private DefaultToolRiskExplainer()
    {
    }

    public ToolRiskSummary Explain(
        ToolRiskExplainRequest request,
        ToolDefinition definition,
        ToolPolicyDecision? policyDecision = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(definition);

        List<ToolRiskFactor> factors = new()
        {
            Factor(
                ToolRiskFactorCodes.DeclaredRisk,
                ToolRiskFactorKind.DeclaredRisk,
                definition.RiskLevel,
                "Declared risk",
                $"Tool declares {definition.RiskLevel} risk.",
                new Dictionary<string, string>
                {
                    ["riskLevel"] = definition.RiskLevel.ToString()
                })
        };

        if (policyDecision is { IsAllowed: false })
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.PolicyDenied,
                ToolRiskFactorKind.PolicyDecision,
                ToolRiskLevel.Critical,
                "Policy denied",
                policyDecision.Reason ?? "The current agent policy denies this tool.",
                BuildPolicyMetadata(policyDecision)));
        }
        else if (policyDecision is { RequiresApproval: true })
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.PolicyApprovalRequired,
                ToolRiskFactorKind.PolicyDecision,
                ToolRiskLevel.High,
                "Policy requires approval",
                policyDecision.Reason ?? "The current agent policy requires approval before this tool can run.",
                BuildPolicyMetadata(policyDecision)));
        }

        if (definition.RequiresConfirmation)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.ConfirmationRequired,
                ToolRiskFactorKind.Confirmation,
                ToolRiskLevel.High,
                "Confirmation required",
                "Tool definition requires explicit confirmation before execution."));
        }

        if (definition.SideEffectKind is not ToolSideEffectKind.None and not ToolSideEffectKind.Read)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.HasSideEffect,
                ToolRiskFactorKind.SideEffect,
                RiskForSideEffect(definition.SideEffectKind),
                "Side effect",
                $"Tool may produce a {definition.SideEffectKind} side effect.",
                new Dictionary<string, string>
                {
                    ["sideEffectKind"] = definition.SideEffectKind.ToString()
                }));
        }

        if (definition.IsDestructive)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.Destructive,
                ToolRiskFactorKind.Destructive,
                ToolRiskLevel.Critical,
                "Destructive operation",
                "Tool definition marks the operation as destructive."));
        }

        if (definition.RequiredPermission > CapabilityPermission.Observe)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.RequiresPermission,
                ToolRiskFactorKind.Permission,
                RiskForPermission(definition.RequiredPermission),
                "Required permission",
                $"Tool requires {definition.RequiredPermission} permission.",
                new Dictionary<string, string>
                {
                    [PolicyDecisionMetadataKeys.RequiredPermission] = definition.RequiredPermission.ToString()
                }));
        }

        if (definition.RequiredScopes is { Count: > 0 })
        {
            foreach (CapabilityScope scope in definition.RequiredScopes)
            {
                factors.Add(Factor(
                    ToolRiskFactorCodes.RequiresScope,
                    ToolRiskFactorKind.Scope,
                    RiskForPermission(definition.RequiredPermission),
                    "Required scope",
                    $"Tool is limited to scope {scope.ScopeType}:{scope.Value}.",
                    new Dictionary<string, string>
                    {
                        [PolicyDecisionMetadataKeys.ScopeType] = scope.ScopeType,
                        [PolicyDecisionMetadataKeys.ScopeValue] = scope.Value,
                        [PolicyDecisionMetadataKeys.ScopeMatchKind] = scope.MatchKind.ToString()
                    }));
            }
        }

        if (definition.DefaultTimeoutSeconds is > 0)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.HasTimeout,
                ToolRiskFactorKind.Timeout,
                ToolRiskLevel.Low,
                "Execution timeout",
                $"Tool has a default timeout of {definition.DefaultTimeoutSeconds.Value} seconds.",
                new Dictionary<string, string>
                {
                    [ToolExecutionMetadataKeys.Timeout] = definition.DefaultTimeoutSeconds.Value.ToString()
                }));
        }

        if (!definition.SupportsCancellation)
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.NotCancellable,
                ToolRiskFactorKind.Cancellation,
                ToolRiskLevel.Medium,
                "Not cancellable",
                "Tool definition says the execution cannot be cancelled once started.",
                new Dictionary<string, string>
                {
                    [ToolExecutionMetadataKeys.SupportsCancellation] = bool.FalseString
                }));
        }

        if (!string.IsNullOrWhiteSpace(definition.CapabilityId))
        {
            factors.Add(Factor(
                ToolRiskFactorCodes.UsesCapability,
                ToolRiskFactorKind.Capability,
                ToolRiskLevel.Low,
                "Capability",
                $"Tool belongs to capability '{definition.CapabilityId}'.",
                new Dictionary<string, string>
                {
                    [PolicyDecisionMetadataKeys.CapabilityId] = definition.CapabilityId
                }));
        }

        ToolRiskLevel effectiveRiskLevel = factors
            .Select(factor => factor.RiskLevel)
            .DefaultIfEmpty(definition.RiskLevel)
            .Max();
        bool requiresApproval =
            policyDecision?.RequiresApproval ??
            definition.RequiresConfirmation ||
            definition.RiskLevel >= ToolRiskLevel.High ||
            definition.IsDestructive;

        return new ToolRiskSummary(
            definition.ToolId,
            definition.DisplayName,
            definition.Description,
            definition.RiskLevel,
            effectiveRiskLevel,
            policyDecision?.IsAllowed ?? true,
            requiresApproval,
            definition.RequiresConfirmation,
            definition.SideEffectKind,
            definition.IsDestructive,
            definition.RequiredPermission,
            definition.CapabilityId,
            definition.RequiredScopes ?? Array.Empty<CapabilityScope>(),
            factors,
            policyDecision?.Code,
            policyDecision?.Reason,
            definition.Metadata);
    }

    private static ToolRiskFactor Factor(
        string code,
        ToolRiskFactorKind kind,
        ToolRiskLevel riskLevel,
        string title,
        string description,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new ToolRiskFactor(code, kind, riskLevel, title, description, metadata);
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

    private static ToolRiskLevel RiskForSideEffect(ToolSideEffectKind sideEffectKind)
    {
        return sideEffectKind switch
        {
            ToolSideEffectKind.Modify => ToolRiskLevel.High,
            ToolSideEffectKind.External => ToolRiskLevel.High,
            ToolSideEffectKind.Administrative => ToolRiskLevel.Critical,
            ToolSideEffectKind.Execute => ToolRiskLevel.Medium,
            _ => ToolRiskLevel.Low
        };
    }

    private static ToolRiskLevel RiskForPermission(CapabilityPermission permission)
    {
        return permission switch
        {
            CapabilityPermission.Admin => ToolRiskLevel.Critical,
            CapabilityPermission.Modify => ToolRiskLevel.High,
            CapabilityPermission.Execute => ToolRiskLevel.Medium,
            CapabilityPermission.Read => ToolRiskLevel.Low,
            _ => ToolRiskLevel.Low
        };
    }
}
