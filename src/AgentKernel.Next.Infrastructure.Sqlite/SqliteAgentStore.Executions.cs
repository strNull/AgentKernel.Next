using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore
{
    public async Task<AgentExecutionWriteResult> CreateAsync(
        AgentExecutionCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateCreate(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? existing = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, null, cancellationToken);
            if (existing is not null)
            {
                return new AgentExecutionWriteResult(
                    AgentExecutionStoreRules.SameCreate(existing, request)
                        ? AgentExecutionWriteOutcome.Idempotent
                        : AgentExecutionWriteOutcome.Conflict,
                    AgentExecutionStoreRules.SameCreate(existing, request) ? existing : null);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentExecutionSnapshot created = new(
                new AgentExecutionRecord(
                    request.AgentExecutionId, 1, request.GoalAnchorRef, request.PrimaryThreadId,
                    request.ExternalCorrelation, AgentExecutionLifecycleState.Created, now, now),
                request.Scope,
                AgentExecutionReferences.Empty);
            int affected = await ExecuteAsync(
                connection,
                """
                INSERT OR IGNORE INTO agent_executions (
                    execution_id, session_id, agent_id, primary_thread_id, version,
                    lifecycle, is_terminal, correlation_authority, correlation_scope_key,
                    correlation_external_key, created_at_utc, updated_at_utc, json)
                VALUES (
                    $execution_id, $session_id, $agent_id, $primary_thread_id, $version,
                    $lifecycle, $is_terminal, $correlation_authority, $correlation_scope_key,
                    $correlation_external_key, $created_at_utc, $updated_at_utc, $json)
                """,
                command =>
                {
                    command.Transaction = transaction;
                    AddExecutionParameters(command, created);
                },
                cancellationToken);
            if (affected != 1)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
            }

            await transaction.CommitAsync(cancellationToken);
            return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Created, created);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentExecutionSnapshot?> GetAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentExecutionId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadExecutionAsync(
                connection, null, agentExecutionId, scope, cancellationToken);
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
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.NotFound);
            }

            if (current.Record.Version != request.ExpectedVersion)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict, current);
            }

            AgentExecutionStoreRules.ValidateUpdateAgainst(current, request);
            if (await HasAuthorityReferenceConflictAsync(
                    connection, transaction, request.AgentExecutionId, request.References,
                    cancellationToken))
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
            }

            AgentExecutionSnapshot updated = current with
            {
                Record = current.Record with
                {
                    Version = current.Record.Version + 1,
                    LifecycleState = request.LifecycleState,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                References = CopyReferences(request.References)
            };
            int affected;
            try
            {
                affected = await ExecuteAsync(
                    connection,
                    """
                    UPDATE agent_executions
                    SET version = $version, lifecycle = $lifecycle, is_terminal = $is_terminal,
                        updated_at_utc = $updated_at_utc, json = $json
                    WHERE execution_id = $execution_id AND session_id = $session_id
                      AND agent_id = $agent_id AND version = $expected_version
                    """,
                    command =>
                    {
                        command.Transaction = transaction;
                        Add(command, "$version", updated.Record.Version);
                        Add(command, "$lifecycle", (int)updated.Record.LifecycleState);
                        Add(command, "$is_terminal",
                            AgentExecutionStoreRules.IsTerminal(updated.Record.LifecycleState) ? 1 : 0);
                        Add(command, "$updated_at_utc", ToText(updated.Record.UpdatedAt));
                        Add(command, "$json", ToJson(updated));
                        Add(command, "$execution_id", request.AgentExecutionId);
                        Add(command, "$session_id", request.Scope.SessionId);
                        Add(command, "$agent_id", request.Scope.AgentId);
                        Add(command, "$expected_version", request.ExpectedVersion);
                    },
                    cancellationToken);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
            }

            if (affected != 1)
            {
                return new AgentExecutionWriteResult(AgentExecutionWriteOutcome.Conflict);
            }

            await transaction.CommitAsync(cancellationToken);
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
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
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
                    connection, transaction, request.AgentExecutionId, request.RunId,
                    cancellationToken))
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
            if (await PersistAdmissionCasAsync(
                    connection, transaction, updated, request.ExpectedExecutionVersion,
                    cancellationToken) != 1)
            {
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict);
            }

            await transaction.CommitAsync(cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Reserved, claim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ExecutionAdmissionClaim?> GetAdmissionAsync(
        AgentExecutionScope scope,
        string agentExecutionId,
        CancellationToken cancellationToken = default) =>
        (await GetAsync(scope, agentExecutionId, cancellationToken))?.Admission;

    public async Task<ExecutionAdmissionWriteResult> UpdateAdmissionPhaseAsync(
        ExecutionAdmissionPhaseUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateAdmissionPhaseUpdate(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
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
            if (await PersistAdmissionCasAsync(
                    connection, transaction, updated, request.ExpectedExecutionVersion,
                    cancellationToken) != 1)
            {
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict);
            }

            await transaction.CommitAsync(cancellationToken);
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
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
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
            if (await PersistAdmissionCasAsync(
                    connection, transaction, updated, request.ExpectedExecutionVersion,
                    cancellationToken) != 1)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict);

            await transaction.CommitAsync(cancellationToken);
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
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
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
            if (await PersistAdmissionCasAsync(
                    connection, transaction, updated, request.ExpectedExecutionVersion,
                    cancellationToken) != 1)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict);

            await transaction.CommitAsync(cancellationToken);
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
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(
                connection, transaction, request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null)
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
            if (await PersistAdmissionCasAsync(
                    connection, transaction, updated, request.ExpectedExecutionVersion,
                    cancellationToken) != 1)
                return new ExecutionAdmissionWriteResult(ExecutionAdmissionWriteOutcome.Conflict);

            await transaction.CommitAsync(cancellationToken);
            return new ExecutionAdmissionWriteResult(
                ExecutionAdmissionWriteOutcome.Updated, updatedClaim, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(
        AgentExecutionScope scope,
        AgentExecutionCorrelation correlation,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentNullException.ThrowIfNull(correlation);
        AgentExecutionStoreRules.ValidateCorrelation(correlation);
        if (take < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(take));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadManyJsonAsync<AgentExecutionSnapshot>(
                connection,
                """
                SELECT json FROM agent_executions
                WHERE session_id = $session_id AND agent_id = $agent_id
                  AND correlation_authority = $authority
                  AND correlation_scope_key = $scope_key
                  AND correlation_external_key = $external_key
                ORDER BY created_at_utc, execution_id
                LIMIT $take
                """,
                command =>
                {
                    Add(command, "$session_id", scope.SessionId);
                    Add(command, "$agent_id", scope.AgentId);
                    Add(command, "$authority", correlation.Authority);
                    Add(command, "$scope_key", correlation.ScopeKey);
                    Add(command, "$external_key", correlation.ExternalKey);
                    Add(command, "$take", take);
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Task<AgentExecutionSnapshot?> ReadExecutionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string agentExecutionId,
        AgentExecutionScope? scope,
        CancellationToken cancellationToken) =>
        ReadSingleJsonAsync<AgentExecutionSnapshot>(
            connection,
            scope is null
                ? "SELECT json FROM agent_executions WHERE execution_id = $execution_id"
                : """
                  SELECT json FROM agent_executions
                  WHERE execution_id = $execution_id AND session_id = $session_id AND agent_id = $agent_id
                  """,
            command =>
            {
                command.Transaction = transaction;
                Add(command, "$execution_id", agentExecutionId);
                if (scope is not null)
                {
                    Add(command, "$session_id", scope.SessionId);
                    Add(command, "$agent_id", scope.AgentId);
                }
            },
            cancellationToken);

    private static AgentExecutionReferences CopyReferences(AgentExecutionReferences references) =>
        references with
        {
            RunIds = references.RunIds.ToArray(),
            JobIds = references.JobIds.ToArray(),
            ApprovalIds = references.ApprovalIds.ToArray(),
            ToolExecutionIds = references.ToolExecutionIds.ToArray(),
            EvidenceIds = references.EvidenceIds.ToArray()
        };

    private static Task<int> PersistAdmissionCasAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentExecutionSnapshot snapshot,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            UPDATE agent_executions
            SET version = $version, lifecycle = $lifecycle, updated_at_utc = $updated_at_utc, json = $json
            WHERE execution_id = $execution_id AND session_id = $session_id
              AND agent_id = $agent_id AND version = $expected_version
            """,
            command =>
            {
                command.Transaction = transaction;
                Add(command, "$version", snapshot.Record.Version);
                Add(command, "$lifecycle", (int)snapshot.Record.LifecycleState);
                Add(command, "$updated_at_utc", ToText(snapshot.Record.UpdatedAt));
                Add(command, "$json", ToJson(snapshot));
                Add(command, "$execution_id", snapshot.Record.AgentExecutionId);
                Add(command, "$session_id", snapshot.Scope.SessionId);
                Add(command, "$agent_id", snapshot.Scope.AgentId);
                Add(command, "$expected_version", expectedVersion);
            },
            cancellationToken);

    private static async Task<bool> HasRunIdentityConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string agentExecutionId,
        string runId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT json FROM agent_executions WHERE execution_id <> $execution_id";
        Add(command, "$execution_id", agentExecutionId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            AgentExecutionSnapshot? other =
                System.Text.Json.JsonSerializer.Deserialize<AgentExecutionSnapshot>(
                    reader.GetString(0), JsonOptions);
            if (other is null)
            {
                throw new InvalidDataException("An execution snapshot could not be read.");
            }
            if (other.Admission?.RunId == runId ||
                other.References.RunIds.Contains(runId, StringComparer.Ordinal))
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

    private static async Task<bool> HasAuthorityReferenceConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string agentExecutionId,
        AgentExecutionReferences proposed,
        CancellationToken cancellationToken)
    {
        HashSet<string> runIds = proposed.RunIds.ToHashSet(StringComparer.Ordinal);
        HashSet<string> jobIds = proposed.JobIds.ToHashSet(StringComparer.Ordinal);
        HashSet<string> approvalIds = proposed.ApprovalIds.ToHashSet(StringComparer.Ordinal);
        HashSet<string> toolExecutionIds = proposed.ToolExecutionIds.ToHashSet(StringComparer.Ordinal);
        string? checkpointId = proposed.WorkflowCheckpointId;
        if (runIds.Count == 0 && jobIds.Count == 0 && approvalIds.Count == 0 &&
            toolExecutionIds.Count == 0 && checkpointId is null)
        {
            return false;
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT json FROM agent_executions WHERE execution_id <> $execution_id";
        Add(command, "$execution_id", agentExecutionId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            AgentExecutionSnapshot? other =
                System.Text.Json.JsonSerializer.Deserialize<AgentExecutionSnapshot>(
                    reader.GetString(0), JsonOptions);
            if (other is null)
            {
                throw new InvalidDataException("An execution snapshot could not be read.");
            }

            AgentExecutionReferences bound = ExecutionBoundaryRules.Union(other.References, other.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
            if (bound.RunIds.Any(runIds.Contains) ||
                bound.JobIds.Any(jobIds.Contains) ||
                bound.ApprovalIds.Any(approvalIds.Contains) ||
                bound.ToolExecutionIds.Any(toolExecutionIds.Contains) ||
                (checkpointId is not null && checkpointId == bound.WorkflowCheckpointId))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddExecutionParameters(
        SqliteCommand command,
        AgentExecutionSnapshot snapshot)
    {
        AgentExecutionRecord record = snapshot.Record;
        Add(command, "$execution_id", record.AgentExecutionId);
        Add(command, "$session_id", snapshot.Scope.SessionId);
        Add(command, "$agent_id", snapshot.Scope.AgentId);
        Add(command, "$primary_thread_id", record.PrimaryThreadId);
        Add(command, "$version", record.Version);
        Add(command, "$lifecycle", (int)record.LifecycleState);
        Add(command, "$is_terminal", AgentExecutionStoreRules.IsTerminal(record.LifecycleState) ? 1 : 0);
        Add(command, "$correlation_authority", record.ExternalCorrelation?.Authority);
        Add(command, "$correlation_scope_key", record.ExternalCorrelation?.ScopeKey);
        Add(command, "$correlation_external_key", record.ExternalCorrelation?.ExternalKey);
        Add(command, "$created_at_utc", ToText(record.CreatedAt));
        Add(command, "$updated_at_utc", ToText(record.UpdatedAt));
        Add(command, "$json", ToJson(snapshot));
    }
}
