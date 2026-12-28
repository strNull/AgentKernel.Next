using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal static class PolicyMetadataBuilder
{
    public static IReadOnlyDictionary<string, string>? Merge(
        IReadOnlyDictionary<string, string>? baseMetadata,
        IReadOnlyDictionary<string, string>? decisionMetadata,
        string? policyCode)
    {
        Dictionary<string, string>? metadata = null;

        if (baseMetadata is not null)
        {
            metadata = new Dictionary<string, string>(baseMetadata, StringComparer.OrdinalIgnoreCase);
        }

        if (decisionMetadata is not null)
        {
            metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> pair in decisionMetadata)
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(policyCode))
        {
            metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            metadata[PolicyDecisionMetadataKeys.PolicyCode] = policyCode;
        }

        return metadata;
    }
}
