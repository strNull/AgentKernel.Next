using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// 内存版审批存储。
/// </summary>
/// <remarks>
/// 当前用于验证 Approval/Resume 流程。
/// 生产环境应换成持久化实现，以便支持审计、重启恢复和跨进程审批。
/// </remarks>
public sealed class InMemoryApprovalStore : IApprovalStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ApprovalRequest> _requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApprovalResolution> _resolutions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApprovalContinuation> _continuations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 保存审批请求。
    /// </summary>
    /// <param name="request">审批请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public Task SaveAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_requests.TryGetValue(request.ApprovalId, out ApprovalRequest? existing))
            {
                if (HasSameApprovalSnapshot(existing, request))
                {
                    return Task.CompletedTask;
                }

                if (_resolutions.ContainsKey(request.ApprovalId) ||
                    HasExecutablePayload(existing) ||
                    HasExecutablePayload(request))
                {
                    throw new InvalidOperationException(
                        $"Approval '{request.ApprovalId}' is immutable after an executable payload or decision is persisted.");
                }
            }

            _requests[request.ApprovalId] = request;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取审批请求。
    /// </summary>
    /// <param name="approvalId">审批 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>审批请求；不存在则返回 null。</returns>
    public Task<ApprovalRequest?> GetAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _requests.TryGetValue(approvalId, out ApprovalRequest? request);
            return Task.FromResult(request);
        }
    }

    public Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<ApprovalRequest>>(Array.Empty<ApprovalRequest>());
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            IReadOnlyList<ApprovalRequest> approvals = _requests.Values
                .Where(request => MatchesQuery(request, query))
                .OrderByDescending(request => request.CreatedAtUtc)
                .ThenBy(request => request.ApprovalId, StringComparer.Ordinal)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();

            return Task.FromResult(approvals);
        }
    }

    /// <summary>
    /// 保存审批结果。
    /// </summary>
    /// <param name="resolution">审批结果。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
        ApprovalRequest expectedApproval,
        ApprovalResolution resolution,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedApproval);
        ArgumentNullException.ThrowIfNull(resolution);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (!_requests.TryGetValue(resolution.ApprovalId, out ApprovalRequest? approval) ||
                !string.Equals(approval.ApprovalId, resolution.ApprovalId, StringComparison.Ordinal))
            {
                return Task.FromResult(new ApprovalDecisionCommitResult(
                    ApprovalDecisionCommitOutcome.ApprovalNotFound));
            }

            if (!string.Equals(expectedApproval.ApprovalId, resolution.ApprovalId, StringComparison.Ordinal) ||
                !HasSameApprovalSnapshot(approval, expectedApproval))
            {
                return Task.FromResult(new ApprovalDecisionCommitResult(
                    ApprovalDecisionCommitOutcome.ApprovalChanged));
            }

            if (_resolutions.TryGetValue(resolution.ApprovalId, out ApprovalResolution? existingResolution))
            {
                return Task.FromResult(new ApprovalDecisionCommitResult(
                    existingResolution.Decision == resolution.Decision
                        ? ApprovalDecisionCommitOutcome.Idempotent
                        : ApprovalDecisionCommitOutcome.Conflict,
                    existingResolution));
            }

            _resolutions.Add(resolution.ApprovalId, resolution);
            return Task.FromResult(new ApprovalDecisionCommitResult(
                ApprovalDecisionCommitOutcome.Recorded,
                resolution));
        }
    }

    public Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
        ApprovalContinuationClaimRequest claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (!_requests.TryGetValue(claim.ApprovalId, out ApprovalRequest? approval) ||
                !string.Equals(approval.ApprovalId, claim.ApprovalId, StringComparison.Ordinal))
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.ApprovalNotFound));
            }

            if (!ClaimMatchesApproval(approval, claim))
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.IdentityMismatch));
            }

            if (!_resolutions.TryGetValue(claim.ApprovalId, out ApprovalResolution? resolution))
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionMissing));
            }

            if (resolution.Decision != ApprovalDecisionKind.Approved)
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionNotApproved));
            }

            if (!HasContinuationProtocol(resolution))
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionProtocolUnknown));
            }

            if (_continuations.TryGetValue(claim.ApprovalId, out ApprovalContinuation? existingContinuation))
            {
                return Task.FromResult(new ApprovalContinuationClaimResult(
                    existingContinuation.State == ApprovalContinuationState.Applied
                        ? ApprovalContinuationClaimOutcome.AlreadyApplied
                        : ApprovalContinuationClaimOutcome.AlreadyClaimed,
                    existingContinuation));
            }

            ApprovalContinuation continuation = ToContinuation(claim);
            _continuations.Add(continuation.ApprovalId, continuation);
            return Task.FromResult(new ApprovalContinuationClaimResult(
                ApprovalContinuationClaimOutcome.Claimed,
                continuation));
        }
    }

    /// <summary>
    /// 获取审批结果。
    /// </summary>
    /// <param name="approvalId">审批 id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>审批结果；不存在则返回 null。</returns>
    public Task<ApprovalResolution?> GetResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _resolutions.TryGetValue(approvalId, out ApprovalResolution? resolution);
            return Task.FromResult(resolution);
        }
    }

    public Task<ApprovalContinuation?> GetContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(GetContinuationOrNull(approvalId));
        }
    }

    public Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
        ApprovalContinuationClaimIdentity claim,
        DateTimeOffset appliedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_continuations.TryGetValue(claim.ApprovalId, out ApprovalContinuation? continuation) ||
                !string.Equals(continuation.ApprovalId, claim.ApprovalId, StringComparison.Ordinal))
            {
                return Task.FromResult(ApprovalContinuationCompletionOutcome.NotFound);
            }

            if (!string.Equals(continuation.ClaimId, claim.ClaimId, StringComparison.Ordinal))
            {
                return Task.FromResult(ApprovalContinuationCompletionOutcome.StaleClaim);
            }

            if (continuation.State == ApprovalContinuationState.Claimed)
            {
                _continuations[claim.ApprovalId] = continuation with
                {
                    State = ApprovalContinuationState.Applied,
                    AppliedAtUtc = appliedAtUtc
                };
            }

            return Task.FromResult(
                continuation.State == ApprovalContinuationState.Applied
                    ? ApprovalContinuationCompletionOutcome.Idempotent
                    : ApprovalContinuationCompletionOutcome.Applied);
        }
    }

    private ApprovalContinuation? GetContinuationOrNull(string approvalId)
    {
        _continuations.TryGetValue(approvalId, out ApprovalContinuation? continuation);
        return continuation;
    }

    private static ApprovalContinuation ToContinuation(ApprovalContinuationClaimRequest claim) =>
        new(
            claim.ApprovalId,
            claim.ClaimId,
            claim.SessionId,
            claim.ThreadId,
            claim.AgentId,
            claim.CheckpointId,
            claim.SourceRunId,
            claim.ToolCallId,
            claim.ClaimedAtUtc,
            ApprovalContinuationState.Claimed);

    private static bool ClaimMatchesApproval(
        ApprovalRequest approval,
        ApprovalContinuationClaimRequest claim)
    {
        if (string.IsNullOrWhiteSpace(claim.ClaimId))
        {
            return false;
        }

        string? sourceRunId = ReadSourceRunId(approval);
        return Same(approval.ApprovalId, claim.ApprovalId) &&
               Same(approval.Session.SessionId, claim.SessionId) &&
               Same(approval.Thread.ThreadId, claim.ThreadId) &&
               Same(approval.Thread.AgentId, claim.AgentId) &&
               Same(approval.Checkpoint.CheckpointId, claim.CheckpointId) &&
               Same(sourceRunId, claim.SourceRunId) &&
               Same(approval.ToolCall?.CallId, claim.ToolCallId);
    }

    private static bool HasContinuationProtocol(ApprovalResolution resolution) =>
        resolution.Metadata is not null &&
        resolution.Metadata.TryGetValue(ApprovalMetadataKeys.ContinuationProtocol, out string? protocol) &&
        string.Equals(protocol, ApprovalContinuationProtocols.DecisionClaimV1, StringComparison.Ordinal);

    private static bool HasSameApprovalSnapshot(ApprovalRequest left, ApprovalRequest right) =>
        string.Equals(
            JsonSerializer.Serialize(left),
            JsonSerializer.Serialize(right),
            StringComparison.Ordinal);

    private static bool HasExecutablePayload(ApprovalRequest approval) =>
        approval.ToolDefinition is not null || approval.ToolCall is not null;

    private static string? ReadSourceRunId(ApprovalRequest approval) =>
        approval.Checkpoint.Metadata is not null &&
        approval.Checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? runId)
            ? runId
            : null;

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private bool MatchesQuery(ApprovalRequest request, ApprovalQuery query)
    {
        return Matches(request.Session.SessionId, query.SessionId) &&
               Matches(request.Thread.ThreadId, query.ThreadId) &&
               Matches(request.Thread.AgentId, query.AgentId) &&
               (query.SubjectKind is null || request.SubjectKind == query.SubjectKind) &&
               (query.State is null || ResolveState(request.ApprovalId) == query.State) &&
               (query.FromUtc is null || request.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || request.CreatedAtUtc <= query.ToUtc);
    }

    private ApprovalState ResolveState(string approvalId)
    {
        return _resolutions.TryGetValue(approvalId, out ApprovalResolution? resolution)
            ? ToState(resolution.Decision)
            : ApprovalState.Pending;
    }

    private static ApprovalState ToState(ApprovalDecisionKind decision)
    {
        return decision switch
        {
            ApprovalDecisionKind.Approved => ApprovalState.Approved,
            ApprovalDecisionKind.Cancelled => ApprovalState.Cancelled,
            _ => ApprovalState.Rejected
        };
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
