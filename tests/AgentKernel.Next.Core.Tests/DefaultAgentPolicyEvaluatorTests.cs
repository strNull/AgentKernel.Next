using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class DefaultAgentPolicyEvaluatorTests
{
    [Fact]
    public void EvaluateToolUse_AllowsScopedToolWhenGrantHasNoScopes()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant("files", CapabilityPermission.Read)
        });
        ToolDefinition tool = CreateTool(new[]
        {
            new CapabilityScope("filesystem.path", "X:\\synthetic-scope")
        });

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.Allowed, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_AllowsScopedToolWhenGrantScopeMatchesExactly()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "files",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("filesystem.path", "X:\\synthetic-scope")
                })
        });
        ToolDefinition tool = CreateTool(new[]
        {
            new CapabilityScope("filesystem.path", "X:\\synthetic-scope")
        });

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.Allowed, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_AllowsScopedToolWhenGrantScopeMatchesPrefix()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "files",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("filesystem.path", "X:\\synthetic-scope", CapabilityScopeMatchKind.Prefix)
                })
        });
        ToolDefinition tool = CreateTool(new[]
        {
            new CapabilityScope("filesystem.path", "X:\\synthetic-scope\\project")
        });

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.Allowed, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_DeniesScopedToolWhenGrantScopeDoesNotMatch()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "files",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("filesystem.path", "D:\\allowed", CapabilityScopeMatchKind.Prefix)
                })
        });
        ToolDefinition tool = CreateTool(new[]
        {
            new CapabilityScope("filesystem.path", "D:\\denied")
        });

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityScopeDenied, decision.Code);
        Assert.Equal("filesystem.path", decision.Metadata?[PolicyDecisionMetadataKeys.ScopeType]);
        Assert.Equal("D:\\denied", decision.Metadata?[PolicyDecisionMetadataKeys.ScopeValue]);
        Assert.Contains("filesystem.path:D:\\denied", decision.Reason);
    }

    [Fact]
    public void EvaluateToolUse_AllowsScopedToolWhenAnyMatchingGrantCoversScope()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "files",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("filesystem.path", "D:\\other")
                }),
            new AgentCapabilityGrant(
                "files",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("filesystem.path", "D:\\allowed")
                })
        });
        ToolDefinition tool = CreateTool(new[]
        {
            new CapabilityScope("filesystem.path", "D:\\allowed")
        });

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.Allowed, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_DeniesWhenToolIsNotInAllowlist_WithStableCode()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-policy-allowlist",
            "Policy Allowlist",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("files", CapabilityPermission.Read)
            },
            allowedToolIds: new[] { "files.other" });
        ToolDefinition tool = CreateTool(Array.Empty<CapabilityScope>());

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.ToolNotAllowed, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_DeniesWhenCapabilityGrantIsMissing_WithStableCode()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant("files", CapabilityPermission.Observe)
        });
        ToolDefinition tool = CreateTool(Array.Empty<CapabilityScope>());

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_DeniesBeforeApprovalWhenCapabilityGrantIsMissing()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-policy-default-deny",
            "Policy Default Deny",
            "Test agent.");
        ToolDefinition tool = CreateTool(Array.Empty<CapabilityScope>()) with
        {
            RiskLevel = ToolRiskLevel.High,
            RequiresConfirmation = true
        };

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.False(decision.RequiresApproval);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, decision.Code);
    }

    [Fact]
    public void EvaluateToolUse_GrantedHighRiskToolRequiresApproval()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant("files", CapabilityPermission.Read)
        });
        ToolDefinition tool = CreateTool(Array.Empty<CapabilityScope>()) with
        {
            RiskLevel = ToolRiskLevel.High
        };

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.True(decision.RequiresApproval);
        Assert.Equal(ToolPolicyDecisionCodes.ApprovalRequired, decision.Code);
    }

    private static AgentProfile CreateAgent(IReadOnlyList<AgentCapabilityGrant> grants)
    {
        return AgentProfile.CreateWithCapabilities(
            "agent-policy-scope",
            "Policy Scope",
            "Test agent.",
            grants);
    }

    private static ToolDefinition CreateTool(IReadOnlyList<CapabilityScope> requiredScopes)
    {
        return new ToolDefinition(
            "files.read",
            "Read Files",
            "Read files.",
            ToolRiskLevel.Low,
            CapabilityId: "files",
            RequiredPermission: CapabilityPermission.Read,
            RequiredScopes: requiredScopes);
    }
}
