using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal static class ToolExecutionIdentity
{
    public static string Create(
        string threadId,
        string runId,
        int iteration,
        int toolOrdinal,
        ApprovalContinuationClaimIdentity? approvalClaim)
    {
        static string Segment(string value) => $"{value.Length}:{value}";

        string source = approvalClaim is null
            ? $"v1|direct|{Segment(threadId)}|{Segment(runId)}|{iteration}|{toolOrdinal}"
            : $"v1|approved|{Segment(approvalClaim.ApprovalId)}|{Segment(approvalClaim.ClaimId)}";
        return $"tex-v1-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant()}";
    }
}
