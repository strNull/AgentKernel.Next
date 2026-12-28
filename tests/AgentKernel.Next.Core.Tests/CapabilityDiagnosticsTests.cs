using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class CapabilityDiagnosticsTests
{
    [Fact]
    public void EvaluateToolUse_ToolWithoutCapability_ReportsNotRequired()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = AgentProfile.CreateBasic(
            "diagnostic-basic",
            "Diagnostic Basic",
            "Test agent.");
        ToolDefinition tool = new(
            "utility.describe",
            "Describe",
            "Describe a value.",
            ToolRiskLevel.Low);

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(
            new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.Allowed, decision.Code);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.NotRequired,
            decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal("utility.describe", decision.Metadata?[PolicyDecisionMetadataKeys.ToolId]);
        Assert.Equal(
            ToolPolicyDecisionStages.CapabilityPolicy,
            decision.Metadata?[PolicyDecisionMetadataKeys.DecisionStage]);
    }

    [Fact]
    public void EvaluateToolUse_RequiredCapabilityWithGrant_ReportsAllowed()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(
            new AgentCapabilityGrant("documents", CapabilityPermission.Read));
        ToolDefinition tool = CreateCapabilityTool(
            "documents.read",
            "documents",
            CapabilityPermission.Read);

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(
            new ToolPolicyEvaluationRequest(agent, tool));

        Assert.True(decision.IsAllowed);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.Allowed,
            decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal("documents", decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityId]);
        Assert.Equal("Read", decision.Metadata?[PolicyDecisionMetadataKeys.RequiredPermission]);
        Assert.Equal("documents:Read", decision.Metadata?[PolicyDecisionMetadataKeys.RequiredGrant]);
        Assert.Equal(
            nameof(DefaultAgentPolicyEvaluator),
            decision.Metadata?[PolicyDecisionMetadataKeys.EvaluatedPolicy]);
    }

    [Fact]
    public void EvaluateToolUse_RequiredCapabilityWithoutMatchingGrant_ReportsDenial()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = CreateAgent(
            new AgentCapabilityGrant("unrelated", CapabilityPermission.Admin));
        ToolDefinition tool = CreateCapabilityTool(
            "documents.read",
            "documents",
            CapabilityPermission.Read);

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(
            new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, decision.Code);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal("documents", decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityId]);
        Assert.Equal("Read", decision.Metadata?[PolicyDecisionMetadataKeys.RequiredPermission]);
        Assert.Equal("documents:Read", decision.Metadata?[PolicyDecisionMetadataKeys.RequiredGrant]);
        Assert.Contains("documents:Read", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluateToolUse_NoConfiguredGrants_DeniesRequiredCapability()
    {
        DefaultAgentPolicyEvaluator evaluator = new();
        AgentProfile agent = AgentProfile.CreateBasic(
            "diagnostic-default-deny",
            "Diagnostic Default Deny",
            "Test agent.");
        ToolDefinition tool = CreateCapabilityTool(
            "documents.read",
            "documents",
            CapabilityPermission.Read);

        ToolPolicyDecision decision = evaluator.EvaluateToolUse(
            new ToolPolicyEvaluationRequest(agent, tool));

        Assert.False(decision.IsAllowed);
        Assert.False(decision.RequiresApproval);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, decision.Code);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            decision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal("documents:Read", decision.Metadata?[PolicyDecisionMetadataKeys.RequiredGrant]);
        Assert.Contains("documents:Read", decision.Reason, StringComparison.Ordinal);
    }

    private static AgentProfile CreateAgent(params AgentCapabilityGrant[] grants)
    {
        return AgentProfile.CreateWithCapabilities(
            "diagnostic-agent",
            "Diagnostic Agent",
            "Test agent.",
            grants);
    }

    private static ToolDefinition CreateCapabilityTool(
        string toolId,
        string capabilityId,
        CapabilityPermission requiredPermission)
    {
        return new ToolDefinition(
            toolId,
            toolId,
            "Test tool.",
            ToolRiskLevel.Low,
            CapabilityId: capabilityId,
            RequiredPermission: requiredPermission);
    }
}
