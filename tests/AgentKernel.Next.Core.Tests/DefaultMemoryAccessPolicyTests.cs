using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class DefaultMemoryAccessPolicyTests
{
    [Fact]
    public void Evaluate_AllowsCollectionWhenGrantHasNoScopes()
    {
        DefaultMemoryAccessPolicy policy = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant("memory", CapabilityPermission.Read)
        });

        MemoryAccessPolicyDecision decision = policy.Evaluate(new MemoryAccessPolicyRequest(
            MemoryAccessKind.Retrieve,
            "support",
            CapabilityPermission.Read,
            Agent: agent,
            CapabilityId: "memory"));

        Assert.True(decision.IsAllowed);
        Assert.Equal(MemoryAccessPolicyDecisionCodes.Allowed, decision.Code);
    }

    [Fact]
    public void Evaluate_AllowsCollectionWhenGrantScopeMatches()
    {
        DefaultMemoryAccessPolicy policy = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "memory",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("memory.collection", "support")
                })
        });

        MemoryAccessPolicyDecision decision = policy.Evaluate(new MemoryAccessPolicyRequest(
            MemoryAccessKind.Retrieve,
            "support",
            CapabilityPermission.Read,
            Agent: agent,
            CapabilityId: "memory"));

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void Evaluate_DeniesCollectionWhenGrantScopeDoesNotMatch()
    {
        DefaultMemoryAccessPolicy policy = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "memory",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("memory.collection", "public")
                })
        });

        MemoryAccessPolicyDecision decision = policy.Evaluate(new MemoryAccessPolicyRequest(
            MemoryAccessKind.Retrieve,
            "private",
            CapabilityPermission.Read,
            Agent: agent,
            CapabilityId: "memory"));

        Assert.False(decision.IsAllowed);
        Assert.Equal(MemoryAccessPolicyDecisionCodes.CapabilityScopeDenied, decision.Code);
        Assert.Equal("memory.collection", decision.Metadata?[PolicyDecisionMetadataKeys.ScopeType]);
        Assert.Equal("private", decision.Metadata?[PolicyDecisionMetadataKeys.ScopeValue]);
    }

    [Fact]
    public void Evaluate_UsesExplicitRequiredScopes()
    {
        DefaultMemoryAccessPolicy policy = new();
        AgentProfile agent = CreateAgent(new[]
        {
            new AgentCapabilityGrant(
                "memory",
                CapabilityPermission.Read,
                Scopes: new[]
                {
                    new CapabilityScope("tenant", "tenant-a")
                })
        });

        MemoryAccessPolicyDecision decision = policy.Evaluate(new MemoryAccessPolicyRequest(
            MemoryAccessKind.Retrieve,
            "support",
            CapabilityPermission.Read,
            Agent: agent,
            CapabilityId: "memory",
            RequiredScopes: new[]
            {
                new CapabilityScope("tenant", "tenant-a")
            }));

        Assert.True(decision.IsAllowed);
    }

    private static AgentProfile CreateAgent(IReadOnlyList<AgentCapabilityGrant> grants)
    {
        return AgentProfile.CreateWithCapabilities(
            "agent-memory-scope",
            "Memory Scope",
            "Test agent.",
            grants);
    }
}
