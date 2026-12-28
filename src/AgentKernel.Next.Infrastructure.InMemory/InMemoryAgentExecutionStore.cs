using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>Thread-safe, scoped storage for long-lived execution identities.</summary>
public sealed partial class InMemoryAgentExecutionStore : IAgentExecutionAdmissionStore
{
    private readonly Dictionary<string, AgentExecutionSnapshot> _executions = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<AgentExecutionWriteResult> CreateAsync(
        AgentExecutionCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateCreate(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            string key = request.AgentExecutionId;
            if (_executions.TryGetValue(key, out AgentExecutionSnapshot? existing))
            {
                if (existing.Scope != request.Scope)
                {
                    return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict));
                }

                return Task.FromResult(new AgentExecutionWriteResult(
                    AgentExecutionStoreRules.SameCreate(existing, request)
                        ? AgentExecutionWriteOutcome.Idempotent
                        : AgentExecutionWriteOutcome.Conflict,
                    Copy(existing)));
            }

            if (_executions.Values.Any(snapshot =>
                    snapshot.Scope == request.Scope &&
                    snapshot.Record.PrimaryThreadId == request.PrimaryThreadId &&
                    !AgentExecutionStoreRules.IsTerminal(snapshot.Record.LifecycleState)))
            {
                return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict));
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentExecutionRecord record = new(
                request.AgentExecutionId, 1, request.GoalAnchorRef, request.PrimaryThreadId,
                request.ExternalCorrelation, AgentExecutionLifecycleState.Created, now, now);
            AgentExecutionSnapshot created = new(record, request.Scope, Copy(AgentExecutionReferences.Empty));
            _executions.Add(key, created);
            return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Created, Copy(created)));
        }
    }

    public Task<AgentExecutionSnapshot?> GetAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentExecutionId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_executions.TryGetValue(agentExecutionId, out AgentExecutionSnapshot? snapshot) &&
                snapshot.Scope == scope
                ? Copy(snapshot)
                : null);
        }
    }

    public Task<AgentExecutionWriteResult> UpdateCasAsync(
        AgentExecutionUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateUpdate(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            string key = request.AgentExecutionId;
            if (!_executions.TryGetValue(key, out AgentExecutionSnapshot? existing) ||
                existing.Scope != request.Scope)
            {
                return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.NotFound));
            }

            if (existing.Record.Version != request.ExpectedVersion)
            {
                return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict, Copy(existing)));
            }

            AgentExecutionStoreRules.ValidateUpdateAgainst(existing, request);
            if (_executions.Values.Any(snapshot =>
                    snapshot.Record.AgentExecutionId != request.AgentExecutionId &&
                    HasAuthorityReferenceCollision(request.References, snapshot.References)))
            {
                return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict, Copy(existing)));
            }

            AgentExecutionRecord updatedRecord = existing.Record with
            {
                Version = checked(existing.Record.Version + 1),
                LifecycleState = request.LifecycleState,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            AgentExecutionSnapshot updated = existing with
            {
                Record = updatedRecord,
                References = Copy(request.References)
            };
            _executions[key] = updated;
            return Task.FromResult(new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Updated, Copy(updated)));
        }
    }

    public Task<ExecutionAdmissionWriteResult> TryReserveAdmissionAsync(
        ExecutionAdmissionReserveRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionReserve(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? existing) ||
                existing.Scope != request.Scope)
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.NotFound));
            }

            if (!ExecutionContinuationRules.Allows(existing, request))
                return Task.FromResult(Conflict(existing));
            if (existing.Admission is not null)
            {
                if (AgentExecutionStoreRules.IsSameAdmission(existing.Admission, request) &&
                    existing.Admission.ExecutionVersion == existing.Record.Version)
                {
                    return Task.FromResult(new ExecutionAdmissionWriteResult(
                        ExecutionAdmissionWriteOutcome.Idempotent, existing.Admission, Copy(existing)));
                }
                if (existing.Admission.Phase != ExecutionAdmissionPhase.Closed)
                {
                    return Task.FromResult(new ExecutionAdmissionWriteResult(
                        ExecutionAdmissionWriteOutcome.Conflict, existing.Admission, Copy(existing)));
                }
            }

            if (!ExecutionBoundaryRules.CanReserve(existing, request) ||
                existing.Record.Version != request.ExpectedExecutionVersion ||
                _executions.Values.Any(snapshot =>
                    snapshot.Record.AgentExecutionId != request.AgentExecutionId &&
                    (snapshot.Admission?.RunId == request.RunId ||
                     snapshot.References.RunIds.Contains(request.RunId, StringComparer.Ordinal))))
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, existing.Admission, Copy(existing)));
            }

            long version = checked(existing.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionAdmissionClaim claim = new(
                request.AdmissionId, request.AgentExecutionId, version, request.RunId,
                request.Scope, ExecutionAdmissionPhase.Reserved, now, now);
            AgentExecutionSnapshot updated = existing with
            {
                Record = existing.Record with { Version = version, UpdatedAt = now },
                Admission = claim,
                References = existing.References with { RunIds = existing.References.RunIds.Append(request.RunId).Distinct(StringComparer.Ordinal).ToArray() }
            };
            _executions[request.AgentExecutionId] = updated;
            return Task.FromResult(new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Reserved, claim, Copy(updated)));
        }
    }

    public async Task<ExecutionAdmissionClaim?> GetAdmissionAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken = default) =>
        (await GetAsync(scope, agentExecutionId, cancellationToken))?.Admission;

    public Task<ExecutionAdmissionWriteResult> UpdateAdmissionPhaseAsync(
        ExecutionAdmissionPhaseUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionPhaseUpdate(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? existing) ||
                existing.Scope != request.Scope)
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.NotFound));
            }

            if (!ExecutionContinuationRules.Allows(existing, request)) return Task.FromResult(Conflict(existing));
            ExecutionAdmissionClaim? claim = existing.Admission;
            if (claim is null || claim.AdmissionId != request.AdmissionId)
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, claim, Copy(existing)));
            }
            if (claim.Phase == request.Phase && claim.Phase == request.ExpectedPhase)
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, Copy(existing)));
            }
            if (existing.Record.Version != request.ExpectedExecutionVersion ||
                claim.Phase != request.ExpectedPhase)
            {
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Conflict, claim, Copy(existing)));
            }

            long version = checked(existing.Record.Version + 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionAdmissionClaim updatedClaim = claim with
            {
                Phase = request.Phase,
                UpdatedAt = now
            };
            AgentExecutionSnapshot updated = existing with
            {
                Record = existing.Record with { Version = version, UpdatedAt = now },
                Admission = updatedClaim
            };
            _executions[request.AgentExecutionId] = updated;
            return Task.FromResult(new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, Copy(updated)));
        }
    }

    public Task<ExecutionAdmissionWriteResult> TryMarkAdmissionReadyAsync(
        ExecutionAdmissionReadyRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionReady(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) ||
                current.Scope != request.Scope)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.NotFound));

            if (!ExecutionContinuationRules.Allows(current, request)) return Task.FromResult(Conflict(current));
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(claim, request.AdmissionId, request.AdmissionGeneration, request.RunId))
                return Task.FromResult(Conflict(current));
            if (claim!.ReadyReceipt is not null &&
                MatchesReadyReceipt(claim.ReadyReceipt, request) &&
                claim.Phase is ExecutionAdmissionPhase.Ready or ExecutionAdmissionPhase.Activated)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, Copy(current)));
            if (current.Record.Version != request.ExpectedExecutionVersion ||
                current.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
                claim.Phase != ExecutionAdmissionPhase.Reserved ||
                claim.ReadyReceipt is not null || claim.ActivationReceipt is not null)
                return Task.FromResult(Conflict(current));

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
            _executions[request.AgentExecutionId] = updated;
            return Task.FromResult(new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, Copy(updated)));
        }
    }

    public Task<ExecutionAdmissionWriteResult> TryActivateAdmissionAsync(
        ExecutionAdmissionActivationRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionActivation(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) ||
                current.Scope != request.Scope)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.NotFound));

            if (!ExecutionContinuationRules.Allows(current, request)) return Task.FromResult(Conflict(current));
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(claim, request.AdmissionId, request.AdmissionGeneration, request.RunId))
                return Task.FromResult(Conflict(current));
            if (claim!.ActivationReceipt is not null &&
                MatchesActivationReceipt(claim.ActivationReceipt, request) &&
                claim.Phase == ExecutionAdmissionPhase.Activated)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.Idempotent, claim, Copy(current)));
            if (current.Record.Version != request.ExpectedExecutionVersion ||
                current.Record.PrimaryThreadId != request.ExpectedPrimaryThreadId ||
                claim.Phase != request.ExpectedPhase ||
                !ExecutionBoundaryRules.IsActivationIdentityAvailable(current, request.ActivationId) ||
                claim.ActivationReceipt is not null || claim.ReadyReceipt is null ||
                !MatchesReadyReceipt(claim.ReadyReceipt, request))
                return Task.FromResult(Conflict(current));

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
            _executions[request.AgentExecutionId] = updated;
            return Task.FromResult(new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, Copy(updated)));
        }
    }

    public Task<ExecutionAdmissionWriteResult> TryEnterActivatedAdmissionAsync(
        ExecutionActivationEntryRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateActivationEntry(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_executions.TryGetValue(request.AgentExecutionId, out AgentExecutionSnapshot? current) ||
                current.Scope != request.Scope)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    ExecutionAdmissionWriteOutcome.NotFound));

            if (!ExecutionContinuationRules.Allows(current, request)) return Task.FromResult(Conflict(current));
            ExecutionAdmissionClaim? claim = current.Admission;
            if (!MatchesAdmission(
                    claim, request.AdmissionId, request.AdmissionGeneration, request.RunId) ||
                claim!.Phase != ExecutionAdmissionPhase.Activated ||
                claim.ActivationReceipt is null ||
                !MatchesActivationReceipt(claim.ActivationReceipt, request))
                return Task.FromResult(Conflict(current));
            if (claim.EntryReceipt is not null)
                return Task.FromResult(new ExecutionAdmissionWriteResult(
                    MatchesEntryReceipt(claim.EntryReceipt, request)
                        ? ExecutionAdmissionWriteOutcome.Idempotent
                        : ExecutionAdmissionWriteOutcome.Conflict,
                    claim,
                    Copy(current)));
            if (current.Record.Version != request.ExpectedExecutionVersion)
                return Task.FromResult(Conflict(current));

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
            _executions[request.AgentExecutionId] = updated;
            return Task.FromResult(new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, Copy(updated)));
        }
    }

    private static ExecutionAdmissionWriteResult Conflict(AgentExecutionSnapshot current) =>
        new(ExecutionAdmissionWriteOutcome.Conflict, current.Admission, Copy(current));

    private static bool MatchesAdmission(
        ExecutionAdmissionClaim? claim,
        string admissionId,
        long generation,
        string runId) =>
        claim is not null && claim.AdmissionId == admissionId &&
        claim.ExecutionVersion == generation && claim.RunId == runId;

    private static bool MatchesReadyReceipt(
        ExecutionAdmissionReadyReceipt receipt,
        ExecutionAdmissionReadyRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesReadyReceipt(
        ExecutionAdmissionReadyReceipt receipt,
        ExecutionAdmissionActivationRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesActivationReceipt(
        ExecutionActivationReceipt receipt,
        ExecutionAdmissionActivationRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId && receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity &&
        receipt.PrimaryThreadId == request.ExpectedPrimaryThreadId &&
        receipt.Kind == request.Kind && receipt.ApprovalId == request.ApprovalId;

    private static bool MatchesActivationReceipt(
        ExecutionActivationReceipt receipt,
        ExecutionActivationEntryRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity;

    private static bool MatchesEntryReceipt(
        ExecutionActivationEntryReceipt receipt,
        ExecutionActivationEntryRequest request) =>
        receipt.AgentExecutionId == request.AgentExecutionId &&
        receipt.AdmissionId == request.AdmissionId &&
        receipt.AdmissionGeneration == request.AdmissionGeneration &&
        receipt.ExecutionVersion - 1 == request.ExpectedExecutionVersion &&
        receipt.RunId == request.RunId &&
        receipt.ActivationId == request.ActivationId &&
        receipt.PayloadIdentity == request.PayloadIdentity &&
        receipt.DeliveryKind == request.DeliveryKind &&
        receipt.DeliveryId == request.DeliveryId;

    public Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(
        AgentExecutionScope scope,
        AgentExecutionCorrelation correlation,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentNullException.ThrowIfNull(correlation);
        AgentExecutionStoreRules.ValidateCorrelation(correlation);
        cancellationToken.ThrowIfCancellationRequested();

        if (take <= 0)
        {
            return Task.FromResult<IReadOnlyList<AgentExecutionSnapshot>>(Array.Empty<AgentExecutionSnapshot>());
        }

        lock (_gate)
        {
            IReadOnlyList<AgentExecutionSnapshot> result = _executions.Values
                .Where(snapshot => snapshot.Scope == scope && snapshot.Record.ExternalCorrelation == correlation)
                .OrderBy(snapshot => snapshot.Record.CreatedAt)
                .ThenBy(snapshot => snapshot.Record.AgentExecutionId, StringComparer.Ordinal)
                .Take(Math.Min(take, 1000))
                .Select(Copy)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    private static bool HasAuthorityReferenceCollision(
        AgentExecutionReferences proposed,
        AgentExecutionReferences bound) =>
        Overlaps(proposed.RunIds, bound.RunIds) ||
        Overlaps(proposed.JobIds, bound.JobIds) ||
        Overlaps(proposed.ApprovalIds, bound.ApprovalIds) ||
        Overlaps(proposed.ToolExecutionIds, bound.ToolExecutionIds) ||
        (proposed.WorkflowCheckpointId is not null &&
         proposed.WorkflowCheckpointId == bound.WorkflowCheckpointId);

    private static bool Overlaps(IReadOnlyList<string> proposed, IReadOnlyList<string> bound) =>
        proposed.Any(id => bound.Contains(id, StringComparer.Ordinal));

    private static AgentExecutionSnapshot Copy(AgentExecutionSnapshot snapshot) =>
        System.Text.Json.JsonSerializer.Deserialize<AgentExecutionSnapshot>(
            System.Text.Json.JsonSerializer.Serialize(snapshot))!;

    private static AgentExecutionReferences Copy(AgentExecutionReferences references) =>
        references with
        {
            RunIds = references.RunIds.ToArray(),
            JobIds = references.JobIds.ToArray(),
            ApprovalIds = references.ApprovalIds.ToArray(),
            ToolExecutionIds = references.ToolExecutionIds.ToArray(),
            EvidenceIds = references.EvidenceIds.ToArray()
        };
}
