using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default collection-level policy for long-term memory access.
/// </summary>
public sealed class DefaultMemoryAccessPolicy : IMemoryAccessPolicy
{
    public MemoryAccessPolicyDecision Evaluate(MemoryAccessPolicyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Collection))
        {
            return MemoryAccessPolicyDecision.Deny(
                "Memory collection is required.",
                MemoryAccessPolicyDecisionCodes.CollectionMissing);
        }

        if (request.Agent is null ||
            request.Agent.CapabilityGrants is null ||
            request.Agent.CapabilityGrants.Count == 0)
        {
            return MemoryAccessPolicyDecision.Allow("Memory access is allowed because no capability grants are configured.");
        }

        string capabilityId = ResolveCapabilityId(request);
        AgentCapabilityGrant[] candidateGrants = request.Agent.CapabilityGrants.Where(grant =>
            grant.CapabilityId.Equals(capabilityId, StringComparison.OrdinalIgnoreCase) &&
            grant.Permission >= request.RequiredPermission).ToArray();
        if (candidateGrants.Length == 0)
        {
            return MemoryAccessPolicyDecision.Deny(
                $"Memory access was denied because the agent lacks '{capabilityId}' with '{request.RequiredPermission}' permission.",
                MemoryAccessPolicyDecisionCodes.CapabilityGrantMissing,
                new Dictionary<string, string>
                {
                    [PolicyDecisionMetadataKeys.CapabilityId] = capabilityId,
                    [PolicyDecisionMetadataKeys.RequiredPermission] = request.RequiredPermission.ToString()
                });
        }

        foreach (CapabilityScope requiredScope in ResolveRequiredScopes(request))
        {
            if (!candidateGrants.Any(grant => IsScopeAllowed(grant, requiredScope)))
            {
                return MemoryAccessPolicyDecision.Deny(
                    $"Memory access was denied because capability scope '{requiredScope.ScopeType}:{requiredScope.Value}' is not granted.",
                    MemoryAccessPolicyDecisionCodes.CapabilityScopeDenied,
                    new Dictionary<string, string>
                    {
                        [PolicyDecisionMetadataKeys.CapabilityId] = capabilityId,
                        [PolicyDecisionMetadataKeys.ScopeType] = requiredScope.ScopeType,
                        [PolicyDecisionMetadataKeys.ScopeValue] = requiredScope.Value,
                        [PolicyDecisionMetadataKeys.ScopeMatchKind] = requiredScope.MatchKind.ToString()
                    });
            }
        }

        return MemoryAccessPolicyDecision.Allow("Memory access is allowed by the agent capability grant.");
    }

    public static string ResolveCapabilityId(MemoryAccessPolicyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return !string.IsNullOrWhiteSpace(request.CapabilityId)
            ? request.CapabilityId
            : $"memory:{request.Collection}";
    }

    private static IReadOnlyList<CapabilityScope> ResolveRequiredScopes(MemoryAccessPolicyRequest request)
    {
        if (request.RequiredScopes is { Count: > 0 })
        {
            return request.RequiredScopes;
        }

        return new[]
        {
            new CapabilityScope("memory.collection", request.Collection)
        };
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
}
