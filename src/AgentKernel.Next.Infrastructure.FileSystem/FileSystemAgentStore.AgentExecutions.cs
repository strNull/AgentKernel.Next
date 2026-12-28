using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore
{
    // A single cross-process lock protects both version CAS and the active-thread
    // uniqueness constraint. The canonical JSON files are the only index.
    private string AgentExecutionLockPath => Path.Combine(AgentExecutionsDirectory, ".executions.lock");

    private string AgentExecutionPath(string agentExecutionId)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentExecutionId)));
        return Path.Combine(AgentExecutionsDirectory, $"{digest}.json");
    }

    public async Task<AgentExecutionWriteResult> CreateAsync(
        AgentExecutionCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateCreate(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? existing = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (existing is not null)
            {
                return AgentExecutionStoreRules.SameCreate(existing, request)
                    ? new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Idempotent, existing)
                    : new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
            }

            foreach (string candidatePath in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
            {
                AgentExecutionSnapshot? candidate = await ReadJsonAsync<AgentExecutionSnapshot>(
                    candidatePath, cancellationToken);
                if (candidate is not null && candidate.Scope == request.Scope &&
                    candidate.Record.PrimaryThreadId == request.PrimaryThreadId &&
                    !AgentExecutionStoreRules.IsTerminal(candidate.Record.LifecycleState))
                {
                    return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
                }
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentExecutionSnapshot created = new(
                new AgentExecutionRecord(
                    request.AgentExecutionId,
                    1,
                    request.GoalAnchorRef,
                    request.PrimaryThreadId,
                    request.ExternalCorrelation,
                    AgentExecutionLifecycleState.Created,
                    now,
                    now),
                request.Scope,
                AgentExecutionReferences.Empty);
            await WriteJsonAtomicallyAsync(path, created, cancellationToken);
            return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Created, created);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<AgentExecutionSnapshot?> IAgentExecutionStore.GetAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentExecutionId);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            AgentExecutionSnapshot? snapshot = await ReadJsonAsync<AgentExecutionSnapshot>(
                AgentExecutionPath(agentExecutionId), cancellationToken);
            return snapshot is not null && snapshot.Scope == scope &&
                snapshot.Record.AgentExecutionId == agentExecutionId
                ? snapshot
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentExecutionWriteResult> UpdateCasAsync(
        AgentExecutionUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateUpdate(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? existing = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (existing is null || existing.Scope != request.Scope ||
                existing.Record.AgentExecutionId != request.AgentExecutionId)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.NotFound);
            }
            if (existing.Record.Version != request.ExpectedVersion)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict, existing);
            }

            AgentExecutionStoreRules.ValidateUpdateAgainst(existing, request);
            foreach (string candidatePath in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AgentExecutionSnapshot? candidate = await ReadJsonAsync<AgentExecutionSnapshot>(
                    candidatePath, cancellationToken);
                if (candidate is not null &&
                    candidate.Record.AgentExecutionId != request.AgentExecutionId &&
                    HasOverlappingAuthorityReferences(candidate.References, request.References))
                {
                    return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
                }
            }

            AgentExecutionSnapshot updated = existing with
            {
                Record = existing.Record with
                {
                    Version = checked(existing.Record.Version + 1),
                    LifecycleState = request.LifecycleState,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                References = request.References
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Updated, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionWriteResult> TryReserveAdmissionAsync(
        ExecutionAdmissionReserveRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionReserve(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(
                path, cancellationToken);
            if (current is null || current.Scope != request.Scope ||
                current.Record.AgentExecutionId != request.AgentExecutionId)
            {
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound);
            }

            if (!ExecutionContinuationRules.Allows(current, request))
                return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            if (current.Admission is not null)
            {
                if (AgentExecutionStoreRules.IsSameAdmission(current.Admission, request) &&
                    current.Admission.ExecutionVersion == current.Record.Version)
                {
                    return new ExecutionAdmissionWriteResult(
                        ExecutionAdmissionWriteOutcome.Idempotent, current.Admission, current);
                }
                if (current.Admission.Phase != ExecutionAdmissionPhase.Closed)
                {
                    return new ExecutionAdmissionWriteResult(
                        ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
                }
            }

            if (!ExecutionBoundaryRules.CanReserve(current, request) ||
                current.Record.Version != request.ExpectedExecutionVersion ||
                await HasRunIdentityConflictAsync(
                    request.AgentExecutionId, request.RunId, cancellationToken))
            {
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            }

            long version = checked(current.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionAdmissionClaim claim = new(
                request.AdmissionId, request.AgentExecutionId, version, request.RunId,
                request.Scope, ExecutionAdmissionPhase.Reserved, now, now);
            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with { Version = version, UpdatedAt = now },
                Admission = claim,
                References = current.References with { RunIds = current.References.RunIds.Append(request.RunId).Distinct(StringComparer.Ordinal).ToArray() }
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Reserved, claim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<ExecutionAdmissionClaim?> IAgentExecutionAdmissionStore.GetAdmissionAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentExecutionId);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            AgentExecutionSnapshot? snapshot = await ReadJsonAsync<AgentExecutionSnapshot>(
                AgentExecutionPath(agentExecutionId), cancellationToken);
            return snapshot is not null && snapshot.Scope == scope &&
                snapshot.Record.AgentExecutionId == agentExecutionId
                ? snapshot.Admission
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionWriteResult> UpdateAdmissionPhaseAsync(
        ExecutionAdmissionPhaseUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionPhaseUpdate(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(
                path, cancellationToken);
            if (current is null || current.Scope != request.Scope ||
                current.Record.AgentExecutionId != request.AgentExecutionId)
            {
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound);
            }

            if (!ExecutionContinuationRules.Allows(current, request)) return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            ExecutionAdmissionClaim? claim = current.Admission;
            if (claim is null || claim.AdmissionId != request.AdmissionId)
            {
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, claim, current);
            }
            if (claim.Phase == request.Phase && claim.Phase == request.ExpectedPhase)
            {
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, current);
            }
            if (current.Record.Version != request.ExpectedExecutionVersion ||
                claim.Phase != request.ExpectedPhase)
            {
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, claim, current);
            }

            long version = checked(current.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionAdmissionClaim updatedClaim = claim with
            {
                Phase = request.Phase,
                UpdatedAt = now
            };
            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with { Version = version, UpdatedAt = now },
                Admission = updatedClaim
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionWriteResult> TryMarkAdmissionReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionReady(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(
                path, cancellationToken);
            if (current is null || current.Scope != request.Scope ||
                current.Record.AgentExecutionId != request.AgentExecutionId)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound);

            if (!ExecutionContinuationRules.Allows(current, request)) return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(claim, request.AdmissionId, request.AdmissionGeneration, request.RunId))
                return Conflict(current);
            if (claim!.ReadyReceipt is not null &&
                MatchesReadyReceipt(claim.ReadyReceipt, request) &&
                claim.Phase is ExecutionAdmissionPhase.Ready or ExecutionAdmissionPhase.Activated)
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, current);
            if (current.Record.Version != request.ExpectedExecutionVersion ||
                current.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
                claim.Phase != ExecutionAdmissionPhase.Reserved ||
                claim.ReadyReceipt is not null || claim.ActivationReceipt is not null)
                return Conflict(current);

            long version = checked(current.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionAdmissionReadyReceipt receipt = new(
                request.AgentExecutionId, request.AdmissionId, request.AdmissionGeneration,
                version, request.RunId, request.ExpectedPrimaryThreadId, request.Kind,
                request.ApprovalId, now);
            ExecutionAdmissionClaim updatedClaim = claim with
            {
                Phase = ExecutionAdmissionPhase.Ready,
                UpdatedAt = now,
                ReadyReceipt = receipt
            };
            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with { Version = version, UpdatedAt = now },
                Admission = updatedClaim
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionWriteResult> TryActivateAdmissionAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionActivation(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(
                path, cancellationToken);
            if (current is null || current.Scope != request.Scope ||
                current.Record.AgentExecutionId != request.AgentExecutionId)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound);

            if (!ExecutionContinuationRules.Allows(current, request)) return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(claim, request.AdmissionId, request.AdmissionGeneration, request.RunId))
                return Conflict(current);
            if (claim!.ActivationReceipt is not null &&
                MatchesActivationReceipt(claim.ActivationReceipt, request) &&
                claim.Phase == ExecutionAdmissionPhase.Activated)
                return new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, current);
            if (current.Record.Version != request.ExpectedExecutionVersion ||
                current.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
                claim.Phase != request.ExpectedPhase ||
                !ExecutionBoundaryRules.IsActivationIdentityAvailable(current, request.ActivationId) ||
                claim.ActivationReceipt is not null || claim.ReadyReceipt is null ||
                !MatchesReadyReceipt(claim.ReadyReceipt, request))
                return Conflict(current);

            long version = checked(current.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionActivationReceipt receipt = new(
                request.AgentExecutionId, request.AdmissionId, request.AdmissionGeneration,
                version, request.RunId, request.ActivationId, request.PayloadIdentity,
                request.ExpectedPrimaryThreadId, request.Kind, request.ApprovalId, now);
            ExecutionAdmissionClaim updatedClaim = claim with
            {
                Phase = ExecutionAdmissionPhase.Activated,
                UpdatedAt = now,
                ActivationReceipt = receipt
            };
            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with { Version = version, UpdatedAt = now },
                Admission = updatedClaim
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionWriteResult> TryEnterActivatedAdmissionAsync(
        ExecutionActivationEntryRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateActivationEntry(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(
                path, cancellationToken);
            if (current is null || current.Scope != request.Scope ||
                current.Record.AgentExecutionId != request.AgentExecutionId)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.NotFound);

            if (!ExecutionContinuationRules.Allows(current, request)) return new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(
                    claim, request.AdmissionId, request.AdmissionGeneration, request.RunId) ||
                claim!.Phase != ExecutionAdmissionPhase.Activated ||
                claim.ActivationReceipt is null ||
                !MatchesActivationReceipt(claim.ActivationReceipt, request))
                return Conflict(current);
            if (claim.EntryReceipt is not null)
                return new ExecutionAdmissionWriteResult(
                    MatchesEntryReceipt(claim.EntryReceipt, request)
                        ? ExecutionAdmissionWriteOutcome.Idempotent
                        : ExecutionAdmissionWriteOutcome.Conflict,
                    claim,
                    current);
            if (current.Record.Version != request.ExpectedExecutionVersion)
                return Conflict(current);

            long version = checked(current.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionActivationEntryReceipt receipt = new(
                request.AgentExecutionId,
                request.AdmissionId,
                request.AdmissionGeneration,
                version,
                request.RunId,
                request.ActivationId,
                request.PayloadIdentity,
                request.DeliveryKind,
                request.DeliveryId,
                now);
            ExecutionAdmissionClaim updatedClaim = claim with
            {
                UpdatedAt = now,
                EntryReceipt = receipt
            };
            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with { Version = version, UpdatedAt = now },
                Admission = updatedClaim
            };
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> HasRunIdentityConflictAsync(
        string agentExecutionId,
        string runId,
        CancellationToken cancellationToken)
    {
        foreach (string candidatePath in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AgentExecutionSnapshot? candidate = await ReadJsonAsync<AgentExecutionSnapshot>(
                candidatePath, cancellationToken);
            if (candidate is not null &&
                candidate.Record.AgentExecutionId != agentExecutionId &&
                (candidate.Admission?.RunId == runId ||
                 candidate.References.RunIds.Contains(runId, StringComparer.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static ExecutionAdmissionWriteResult Conflict(AgentExecutionSnapshot current) =>
        new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, current);

    private static bool MatchesAdmission(
        ExecutionAdmissionClaim? claim, string admissionId, long generation, string runId) =>
        claim is not null && claim.AdmissionId == admissionId &&
        claim.ExecutionVersion == generation && claim.RunId == runId;

    private static bool MatchesReadyReceipt(
        ExecutionAdmissionReadyReceipt receipt, ExecutionAdmissionReadyRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesReadyReceipt(
        ExecutionAdmissionReadyReceipt receipt, ExecutionAdmissionActivationRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesActivationReceipt(
        ExecutionActivationReceipt receipt, ExecutionAdmissionActivationRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId && receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesActivationReceipt(
        ExecutionActivationReceipt receipt, ExecutionActivationEntryRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity;

    private static bool MatchesEntryReceipt(
        ExecutionActivationEntryReceipt receipt, ExecutionActivationEntryRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity &&
        receipt.DeliveryKind == request.DeliveryKind &&
        receipt.DeliveryId == request.DeliveryId;

    private static bool HasOverlappingAuthorityReferences(
        AgentExecutionReferences left,
        AgentExecutionReferences right) =>
        left.RunIds.Intersect(right.RunIds, StringComparer.Ordinal).Any() ||
        left.JobIds.Intersect(right.JobIds, StringComparer.Ordinal).Any() ||
        left.ApprovalIds.Intersect(right.ApprovalIds, StringComparer.Ordinal).Any() ||
        left.ToolExecutionIds.Intersect(right.ToolExecutionIds, StringComparer.Ordinal).Any() ||
        (left.WorkflowCheckpointId is not null &&
         left.WorkflowCheckpointId == right.WorkflowCheckpointId);

    public async Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(
        AgentExecutionScope scope,
        AgentExecutionCorrelation correlation,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentNullException.ThrowIfNull(correlation);
        AgentExecutionStoreRules.ValidateCorrelation(correlation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            List<AgentExecutionSnapshot> matches = new();
            foreach (string path in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AgentExecutionSnapshot? snapshot = await ReadJsonAsync<AgentExecutionSnapshot>(
                    path, cancellationToken);
                if (snapshot is not null && snapshot.Scope == scope &&
                    snapshot.Record.ExternalCorrelation == correlation)
                {
                    matches.Add(snapshot);
                }
            }
            return matches
                .OrderBy(item => item.Record.CreatedAt)
                .ThenBy(item => item.Record.AgentExecutionId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }
}
