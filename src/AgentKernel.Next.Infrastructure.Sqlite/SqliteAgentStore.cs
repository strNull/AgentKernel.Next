using System.Globalization;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Infrastructure.Sqlite;

/// <summary>
/// SQLite-backed store for desktop and embedded hosts.
/// </summary>
/// <remarks>
/// The store keeps domain objects as JSON while projecting common query keys into columns.
/// This preserves the kernel contracts without forcing every workflow object into a rigid schema.
/// </remarks>
public sealed partial class SqliteAgentStore : IAgentRuntimeStore, IToolExecutionStateStore, IAgentExecutionAdmissionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<SqliteAgentStore> _logger;

    public SqliteAgentStore(
        string databasePath,
        ILogger<SqliteAgentStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("SQLite database path cannot be empty.", nameof(databasePath));
        }

        _logger = logger ?? NullLogger<SqliteAgentStore>.Instance;

        string resolvedPath = databasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            ? databasePath
            : Path.GetFullPath(databasePath);

        if (!resolvedPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(resolvedPath)!);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        EnsureSchema();
        _logger.LogInformation("SQLite agent store initialized. DatabasePath={DatabasePath}", resolvedPath);
    }

    public async Task<SessionDescriptor> GetOrCreateSessionAsync(
        string sessionId,
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            SessionDescriptor? existing = await ReadSingleJsonAsync<SessionDescriptor>(
                connection,
                "SELECT json FROM sessions WHERE session_id = $session_id",
                command => Add(command, "$session_id", sessionId),
                cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            SessionDescriptor session = new(sessionId, agent.AgentId, DateTimeOffset.UtcNow);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO sessions (session_id, agent_id, created_at_utc, json)
                VALUES ($session_id, $agent_id, $created_at_utc, $json)
                """,
                command =>
                {
                    Add(command, "$session_id", session.SessionId);
                    Add(command, "$agent_id", session.AgentId);
                    Add(command, "$created_at_utc", ToText(session.CreatedAtUtc));
                    Add(command, "$json", ToJson(session));
                },
                cancellationToken);

            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<SessionDescriptor>(
                connection,
                "SELECT json FROM sessions WHERE session_id = $session_id",
                command => Add(command, "$session_id", sessionId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<SessionDescriptor>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);

            return await ReadManyJsonAsync<SessionDescriptor>(
                connection,
                $"""
                SELECT json FROM sessions
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, session_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendMessageAsync(
        string threadId,
        MultimodalMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            MessageDto dto = MessageDto.FromDomain(message);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO messages (thread_id, message_id, created_at_utc, json)
                VALUES ($thread_id, $message_id, $created_at_utc, $json)
                """,
                command =>
                {
                    Add(command, "$thread_id", threadId);
                    Add(command, "$message_id", message.MessageId);
                    Add(command, "$created_at_utc", ToText(message.CreatedAtUtc));
                    Add(command, "$json", ToJson(dto));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
        string threadId,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (take <= 0)
        {
            return Array.Empty<MultimodalMessage>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            IReadOnlyList<MessageDto> messages = await ReadManyJsonAsync<MessageDto>(
                connection,
                """
                SELECT json FROM messages
                WHERE thread_id = $thread_id
                ORDER BY sequence DESC
                LIMIT $take
                """,
                command =>
                {
                    Add(command, "$thread_id", threadId);
                    Add(command, "$take", take);
                },
                cancellationToken);

            return messages
                .Reverse()
                .Select(message => message.ToDomain())
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ConversationThread> GetOrCreateAsync(
        SessionDescriptor session,
        string? threadId = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        string resolvedThreadId = string.IsNullOrWhiteSpace(threadId)
            ? Guid.NewGuid().ToString("N")
            : threadId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            ConversationThread? existing = await ReadSingleJsonAsync<ConversationThread>(
                connection,
                "SELECT json FROM threads WHERE thread_id = $thread_id",
                command => Add(command, "$thread_id", resolvedThreadId),
                cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            ConversationThread thread = new(
                resolvedThreadId,
                session.SessionId,
                session.AgentId,
                ConversationThreadStatus.Active,
                now,
                now,
                Metadata: metadata);
            await UpsertThreadAsync(connection, thread, cancellationToken);
            return thread;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ConversationThread?> GetAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ConversationThread>(
                connection,
                "SELECT json FROM threads WHERE thread_id = $thread_id",
                command => Add(command, "$thread_id", threadId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ConversationThread>> QueryAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<ConversationThread>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            if (query.Status is not null)
            {
                filters.Add("status = $status");
            }

            AddDateRange(filters, "updated_at_utc", query.FromUtc, query.ToUtc);

            return await ReadManyJsonAsync<ConversationThread>(
                connection,
                $"""
                SELECT json FROM threads
                {BuildWhere(filters)}
                ORDER BY updated_at_utc DESC, thread_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    if (query.Status is not null)
                    {
                        Add(command, "$status", (int)query.Status.Value);
                    }

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ConversationThread> UpdateStatusAsync(
        string threadId,
        ConversationThreadStatus status,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            ConversationThread? thread = await ReadSingleJsonAsync<ConversationThread>(
                connection,
                "SELECT json FROM threads WHERE thread_id = $thread_id",
                command => Add(command, "$thread_id", threadId),
                cancellationToken);
            if (thread is null)
            {
                throw new InvalidOperationException($"Thread '{threadId}' was not found.");
            }

            ConversationThread updated = thread with
            {
                Status = status,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await UpsertThreadAsync(connection, updated, cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveCheckpointAsync(
        WorkflowCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            await ExecuteAsync(
                connection,
                """
                INSERT INTO checkpoints (checkpoint_id, thread_id, session_id, agent_id, created_at_utc, json)
                VALUES ($checkpoint_id, $thread_id, $session_id, $agent_id, $created_at_utc, $json)
                ON CONFLICT(checkpoint_id) DO UPDATE SET
                    thread_id = excluded.thread_id,
                    session_id = excluded.session_id,
                    agent_id = excluded.agent_id,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$checkpoint_id", checkpoint.CheckpointId);
                    Add(command, "$thread_id", checkpoint.ThreadId);
                    Add(command, "$session_id", checkpoint.SessionId);
                    Add(command, "$agent_id", checkpoint.AgentId);
                    Add(command, "$created_at_utc", ToText(checkpoint.CreatedAtUtc));
                    Add(command, "$json", ToJson(checkpoint));
                },
                cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO latest_checkpoints (thread_id, checkpoint_id)
                VALUES ($thread_id, $checkpoint_id)
                ON CONFLICT(thread_id) DO UPDATE SET checkpoint_id = excluded.checkpoint_id
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$thread_id", checkpoint.ThreadId);
                    Add(command, "$checkpoint_id", checkpoint.CheckpointId);
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<WorkflowCheckpoint>(
                connection,
                "SELECT json FROM checkpoints WHERE checkpoint_id = $checkpoint_id",
                command => Add(command, "$checkpoint_id", checkpointId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<WorkflowCheckpoint>(
                connection,
                """
                SELECT checkpoints.json
                FROM latest_checkpoints
                JOIN checkpoints ON checkpoints.checkpoint_id = latest_checkpoints.checkpoint_id
                WHERE latest_checkpoints.thread_id = $thread_id
                """,
                command => Add(command, "$thread_id", threadId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ApprovalRequest? existing = await ReadSingleJsonAsync<ApprovalRequest>(
                connection,
                "SELECT json FROM approvals WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", request.ApprovalId);
                },
                cancellationToken);
            ApprovalResolutionDto? existingResolution = await ReadSingleJsonAsync<ApprovalResolutionDto>(
                connection,
                "SELECT json FROM approval_resolutions WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", request.ApprovalId);
                },
                cancellationToken);
            if (existing is not null)
            {
                if (HasSameApprovalSnapshot(existing, request))
                {
                    await transaction.CommitAsync(cancellationToken);
                    return;
                }

                if (existingResolution is not null ||
                    HasExecutablePayload(existing) ||
                    HasExecutablePayload(request))
                {
                    throw new InvalidOperationException(
                        $"Approval '{request.ApprovalId}' is immutable after an executable payload or decision is persisted.");
                }
            }

            await ExecuteAsync(
                connection,
                """
                INSERT INTO approvals (approval_id, session_id, thread_id, created_at_utc, json)
                VALUES ($approval_id, $session_id, $thread_id, $created_at_utc, $json)
                ON CONFLICT(approval_id) DO UPDATE SET
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", request.ApprovalId);
                    Add(command, "$session_id", request.Session.SessionId);
                    Add(command, "$thread_id", request.Thread.ThreadId);
                    Add(command, "$created_at_utc", ToText(request.CreatedAtUtc));
                    Add(command, "$json", ToJson(request));
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<ApprovalRequest?> IApprovalStore.GetAsync(
        string approvalId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ApprovalRequest>(
                connection,
                "SELECT json FROM approvals WHERE approval_id = $approval_id",
                command => Add(command, "$approval_id", approvalId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<ApprovalRequest>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);

            IReadOnlyList<ApprovalRequest> candidates = await ReadManyJsonAsync<ApprovalRequest>(
                connection,
                $"""
                SELECT json FROM approvals
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, approval_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take * 10, 1000));
                },
                cancellationToken);

            List<ApprovalRequest> approvals = new();
            foreach (ApprovalRequest approval in candidates)
            {
                if (await MatchesApprovalQueryAsync(connection, approval, query, cancellationToken))
                {
                    approvals.Add(approval);
                }

                if (approvals.Count >= query.Take)
                {
                    break;
                }
            }

            return approvals;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
        ApprovalRequest expectedApproval,
        ApprovalResolution resolution,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedApproval);
        ArgumentNullException.ThrowIfNull(resolution);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ApprovalRequest? approval = await ReadSingleJsonAsync<ApprovalRequest>(
                connection,
                "SELECT json FROM approvals WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", resolution.ApprovalId);
                },
                cancellationToken);
            if (approval is null ||
                !string.Equals(approval.ApprovalId, resolution.ApprovalId, StringComparison.Ordinal))
            {
                return new ApprovalDecisionCommitResult(
                    ApprovalDecisionCommitOutcome.ApprovalNotFound);
            }

            if (!string.Equals(expectedApproval.ApprovalId, resolution.ApprovalId, StringComparison.Ordinal) ||
                !HasSameApprovalSnapshot(approval, expectedApproval))
            {
                return new ApprovalDecisionCommitResult(
                    ApprovalDecisionCommitOutcome.ApprovalChanged);
            }

            ApprovalResolutionDto? existingDto = await ReadSingleJsonAsync<ApprovalResolutionDto>(
                connection,
                "SELECT json FROM approval_resolutions WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", resolution.ApprovalId);
                },
                cancellationToken);
            ApprovalResolution? existingResolution = existingDto?.ToDomain();
            if (existingResolution is not null)
            {
                return new ApprovalDecisionCommitResult(
                    existingResolution.Decision == resolution.Decision
                        ? ApprovalDecisionCommitOutcome.Idempotent
                        : ApprovalDecisionCommitOutcome.Conflict,
                    existingResolution);
            }

            await ExecuteAsync(
                connection,
                """
                INSERT INTO approval_resolutions (approval_id, resolved_at_utc, json)
                VALUES ($approval_id, $resolved_at_utc, $json)
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", resolution.ApprovalId);
                    Add(command, "$resolved_at_utc", ToText(resolution.ResolvedAtUtc));
                    Add(command, "$json", ToJson(ApprovalResolutionDto.FromDomain(resolution)));
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ApprovalDecisionCommitResult(
                ApprovalDecisionCommitOutcome.Recorded,
                resolution);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
        ApprovalContinuationClaimRequest claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ApprovalRequest? approval = await ReadSingleJsonAsync<ApprovalRequest>(
                connection,
                "SELECT json FROM approvals WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", claim.ApprovalId);
                },
                cancellationToken);
            if (approval is null ||
                !string.Equals(approval.ApprovalId, claim.ApprovalId, StringComparison.Ordinal))
            {
                return new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.ApprovalNotFound);
            }

            if (!ApprovalClaimMatches(approval, claim))
            {
                return new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.IdentityMismatch);
            }

            ApprovalResolutionDto? resolutionDto = await ReadSingleJsonAsync<ApprovalResolutionDto>(
                connection,
                "SELECT json FROM approval_resolutions WHERE approval_id = $approval_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", claim.ApprovalId);
                },
                cancellationToken);
            ApprovalResolution? resolution = resolutionDto?.ToDomain();
            if (resolution is null)
            {
                return new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionMissing);
            }

            if (resolution.Decision != ApprovalDecisionKind.Approved)
            {
                return new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionNotApproved);
            }

            if (!HasContinuationProtocol(resolution))
            {
                return new ApprovalContinuationClaimResult(
                    ApprovalContinuationClaimOutcome.DecisionProtocolUnknown);
            }

            ApprovalContinuation? existingContinuation = await ReadApprovalContinuationAsync(
                connection,
                transaction,
                claim.ApprovalId,
                cancellationToken);
            if (existingContinuation is not null)
            {
                return new ApprovalContinuationClaimResult(
                    existingContinuation.State == ApprovalContinuationState.Applied
                        ? ApprovalContinuationClaimOutcome.AlreadyApplied
                        : ApprovalContinuationClaimOutcome.AlreadyClaimed,
                    existingContinuation);
            }

            ApprovalContinuation continuation = ToApprovalContinuation(claim);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO approval_continuations (approval_id, claim_id, state, json)
                VALUES ($approval_id, $claim_id, $state, $json)
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$approval_id", continuation.ApprovalId);
                    Add(command, "$claim_id", continuation.ClaimId);
                    Add(command, "$state", (int)continuation.State);
                    Add(command, "$json", ToJson(continuation));
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ApprovalContinuationClaimResult(
                ApprovalContinuationClaimOutcome.Claimed,
                continuation);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApprovalResolution?> GetResolutionAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            ApprovalResolutionDto? dto = await ReadSingleJsonAsync<ApprovalResolutionDto>(
                connection,
                "SELECT json FROM approval_resolutions WHERE approval_id = $approval_id",
                command => Add(command, "$approval_id", approvalId),
                cancellationToken);
            return dto?.ToDomain();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApprovalContinuation?> GetContinuationAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ApprovalContinuation>(
                connection,
                "SELECT json FROM approval_continuations WHERE approval_id = $approval_id",
                command => Add(command, "$approval_id", approvalId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
        ApprovalContinuationClaimIdentity claim,
        DateTimeOffset appliedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ApprovalContinuation? continuation = await ReadApprovalContinuationAsync(
                connection,
                transaction,
                claim.ApprovalId,
                cancellationToken);
            if (continuation is null ||
                !string.Equals(continuation.ApprovalId, claim.ApprovalId, StringComparison.Ordinal))
            {
                return ApprovalContinuationCompletionOutcome.NotFound;
            }

            if (!string.Equals(continuation.ClaimId, claim.ClaimId, StringComparison.Ordinal))
            {
                return ApprovalContinuationCompletionOutcome.StaleClaim;
            }

            bool wasApplied = continuation.State == ApprovalContinuationState.Applied;
            if (continuation.State == ApprovalContinuationState.Claimed)
            {
                ApprovalContinuation applied = continuation with
                {
                    State = ApprovalContinuationState.Applied,
                    AppliedAtUtc = appliedAtUtc
                };
                await ExecuteAsync(
                    connection,
                    """
                    UPDATE approval_continuations
                    SET state = $state, json = $json
                    WHERE approval_id = $approval_id AND claim_id = $claim_id
                    """,
                    command =>
                    {
                        command.Transaction = transaction;
                        Add(command, "$state", (int)applied.State);
                        Add(command, "$json", ToJson(applied));
                        Add(command, "$approval_id", applied.ApprovalId);
                        Add(command, "$claim_id", applied.ClaimId);
                    },
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return wasApplied
                ? ApprovalContinuationCompletionOutcome.Idempotent
                : ApprovalContinuationCompletionOutcome.Applied;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAsync(
        ToolExecutionRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO tool_executions (
                    record_id, session_id, thread_id, agent_id, capability_id, tool_id,
                    success, failure_kind, code, started_at_utc, completed_at_utc, json)
                VALUES (
                    $record_id, $session_id, $thread_id, $agent_id, $capability_id, $tool_id,
                    $success, $failure_kind, $code, $started_at_utc, $completed_at_utc, $json)
                ON CONFLICT(record_id) DO UPDATE SET
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    agent_id = excluded.agent_id,
                    capability_id = excluded.capability_id,
                    tool_id = excluded.tool_id,
                    success = excluded.success,
                    failure_kind = excluded.failure_kind,
                    code = excluded.code,
                    started_at_utc = excluded.started_at_utc,
                    completed_at_utc = excluded.completed_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$record_id", record.RecordId);
                    Add(command, "$session_id", record.SessionId);
                    Add(command, "$thread_id", record.ThreadId);
                    Add(command, "$agent_id", record.AgentId);
                    Add(command, "$capability_id", record.CapabilityId);
                    Add(command, "$tool_id", record.ToolId);
                    Add(command, "$success", record.Success ? 1 : 0);
                    Add(command, "$failure_kind", (int)record.FailureKind);
                    Add(command, "$code", record.Code);
                    Add(command, "$started_at_utc", ToText(record.StartedAtUtc));
                    Add(command, "$completed_at_utc", ToText(record.CompletedAtUtc));
                    Add(command, "$json", ToJson(record));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<ToolExecutionRecord?> IToolExecutionAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ToolExecutionRecord>(
                connection,
                "SELECT json FROM tool_executions WHERE record_id = $record_id",
                command => Add(command, "$record_id", recordId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ToolExecutionRecord>> QueryAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<ToolExecutionRecord>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddFilter(filters, "capability_id", "$capability_id", query.CapabilityId);
            AddFilter(filters, "tool_id", "$tool_id", query.ToolId);
            if (query.Success is not null)
            {
                filters.Add("success = $success");
            }
            if (query.FailureKind is not null)
            {
                filters.Add("failure_kind = $failure_kind");
            }
            AddFilter(filters, "code", "$code", query.Code);

            AddDateRange(filters, "started_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<ToolExecutionRecord>(
                connection,
                $"""
                SELECT json FROM tool_executions
                {BuildWhere(filters)}
                ORDER BY started_at_utc DESC, completed_at_utc DESC, record_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptional(command, "$capability_id", query.CapabilityId);
                    AddOptional(command, "$tool_id", query.ToolId);
                    if (query.Success is not null)
                    {
                        Add(command, "$success", query.Success.Value ? 1 : 0);
                    }
                    if (query.FailureKind is not null)
                    {
                        Add(command, "$failure_kind", (int)query.FailureKind.Value);
                    }
                    AddOptional(command, "$code", query.Code);

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ToolExecutionPrepareResult> TryPrepareAsync(
        ToolExecutionPreparation preparation,
        CancellationToken cancellationToken = default)
    {
        ToolExecutionStateRules.ValidatePreparation(preparation);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ToolExecutionState created = new(
                preparation,
                ToolExecutionLifecycleState.Prepared,
                ToolEffectKnowledge.KnownNotExecuted);
            int affected = await ExecuteAsync(
                connection,
                """
                INSERT INTO tool_execution_states (
                    execution_id, approval_id, approval_claim_id, lifecycle, prepared_at_utc, json)
                VALUES (
                    $execution_id, $approval_id, $approval_claim_id, $lifecycle, $prepared_at_utc, $json)
                ON CONFLICT DO NOTHING
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$execution_id", preparation.ExecutionId);
                    Add(command, "$approval_id", preparation.ApprovalClaim?.ApprovalId);
                    Add(command, "$approval_claim_id", preparation.ApprovalClaim?.ClaimId);
                    Add(command, "$lifecycle", (int)created.Lifecycle);
                    Add(command, "$prepared_at_utc", ToText(preparation.PreparedAtUtc));
                    Add(command, "$json", ToJson(created));
                },
                cancellationToken);
            if (affected == 1)
            {
                await transaction.CommitAsync(cancellationToken);
                return new ToolExecutionPrepareResult(ToolExecutionPrepareOutcome.Created, created);
            }

            ToolExecutionState? existing = await ReadSingleJsonAsync<ToolExecutionState>(
                connection,
                "SELECT json FROM tool_execution_states WHERE execution_id = $execution_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$execution_id", preparation.ExecutionId);
                },
                cancellationToken);
            if (existing is null && preparation.ApprovalClaim is not null)
            {
                existing = await ReadSingleJsonAsync<ToolExecutionState>(
                    connection,
                    """
                    SELECT json FROM tool_execution_states
                    WHERE approval_id = $approval_id AND approval_claim_id = $approval_claim_id
                    """,
                    command =>
                    {
                        command.Transaction = transaction;
                        Add(command, "$approval_id", preparation.ApprovalClaim.ApprovalId);
                        Add(command, "$approval_claim_id", preparation.ApprovalClaim.ClaimId);
                    },
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new ToolExecutionPrepareResult(
                existing is not null &&
                string.Equals(existing.ExecutionId, preparation.ExecutionId, StringComparison.Ordinal) &&
                ToolExecutionStateRules.SamePreparation(existing.Preparation, preparation)
                    ? ToolExecutionPrepareOutcome.Idempotent
                    : ToolExecutionPrepareOutcome.Conflict,
                existing);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ToolExecutionStartResult> TryStartAsync(
        ToolExecutionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ExecutionId) || string.IsNullOrWhiteSpace(request.StartClaimId))
        {
            throw new ArgumentException("Tool execution start identity cannot be empty.", nameof(request));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ToolExecutionState? current = await ReadToolExecutionStateAsync(
                connection,
                transaction,
                request.ExecutionId,
                cancellationToken);
            if (current is null)
            {
                return new ToolExecutionStartResult(ToolExecutionStartOutcome.NotFound);
            }

            if (current.Lifecycle == ToolExecutionLifecycleState.Terminal)
            {
                return new ToolExecutionStartResult(ToolExecutionStartOutcome.AlreadyTerminal, current);
            }

            if (current.Lifecycle == ToolExecutionLifecycleState.Started)
            {
                return new ToolExecutionStartResult(
                    string.Equals(current.StartClaimId, request.StartClaimId, StringComparison.Ordinal)
                        ? ToolExecutionStartOutcome.Idempotent
                        : ToolExecutionStartOutcome.AlreadyStarted,
                    current);
            }

            ToolExecutionState started = current with
            {
                Lifecycle = ToolExecutionLifecycleState.Started,
                EffectKnowledge = ToolEffectKnowledge.Unknown,
                StartClaimId = request.StartClaimId,
                StartedAtUtc = request.StartedAtUtc
            };
            int affected = await ExecuteAsync(
                connection,
                """
                UPDATE tool_execution_states
                SET lifecycle = $started, json = $json
                WHERE execution_id = $execution_id AND lifecycle = $prepared
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$started", (int)ToolExecutionLifecycleState.Started);
                    Add(command, "$prepared", (int)ToolExecutionLifecycleState.Prepared);
                    Add(command, "$execution_id", request.ExecutionId);
                    Add(command, "$json", ToJson(started));
                },
                cancellationToken);
            if (affected != 1)
            {
                throw new InvalidOperationException("Tool execution start CAS did not update exactly one row.");
            }

            await transaction.CommitAsync(cancellationToken);
            return new ToolExecutionStartResult(ToolExecutionStartOutcome.Started, started);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ToolExecutionCompleteResult> TryCompleteAsync(
        ToolExecutionCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            ToolExecutionState? current = await ReadToolExecutionStateAsync(
                connection,
                transaction,
                completion.ExecutionId,
                cancellationToken);
            if (current is null)
            {
                return new ToolExecutionCompleteResult(ToolExecutionCompleteOutcome.NotFound);
            }

            ToolExecutionCompleteOutcome outcome = ToolExecutionStateRules.ValidateCompletion(current, completion);
            if (outcome != ToolExecutionCompleteOutcome.Completed)
            {
                return new ToolExecutionCompleteResult(outcome, current);
            }

            ToolExecutionState completed = current with
            {
                Lifecycle = ToolExecutionLifecycleState.Terminal,
                EffectKnowledge = completion.EffectKnowledge,
                CompletedAtUtc = completion.CompletedAtUtc,
                Result = completion.Result,
                EffectEvidence = completion.EffectEvidence
            };
            int affected = await ExecuteAsync(
                connection,
                """
                UPDATE tool_execution_states
                SET lifecycle = $terminal, json = $json
                WHERE execution_id = $execution_id AND lifecycle = $expected_lifecycle
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$terminal", (int)ToolExecutionLifecycleState.Terminal);
                    Add(command, "$expected_lifecycle", (int)current.Lifecycle);
                    Add(command, "$execution_id", completion.ExecutionId);
                    Add(command, "$json", ToJson(completed));
                },
                cancellationToken);
            if (affected != 1)
            {
                throw new InvalidOperationException("Tool execution completion CAS did not update exactly one row.");
            }

            await transaction.CommitAsync(cancellationToken);
            return new ToolExecutionCompleteResult(ToolExecutionCompleteOutcome.Completed, completed);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ToolExecutionState?> GetToolExecutionStateAsync(
        string executionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ToolExecutionState>(
                connection,
                "SELECT json FROM tool_execution_states WHERE execution_id = $execution_id",
                command => Add(command, "$execution_id", executionId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
        ToolExecutionStateQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<ToolExecutionState>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            IReadOnlyList<ToolExecutionState> states = await ReadManyJsonAsync<ToolExecutionState>(
                connection,
                "SELECT json FROM tool_execution_states ORDER BY prepared_at_utc DESC, execution_id ASC",
                _ => { },
                cancellationToken);
            return states
                .Where(state => ToolExecutionStateRules.Matches(state, query))
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAsync(
        MemoryAccessRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO memory_access_records (
                    record_id, collection, agent_id, session_id, thread_id, access_kind,
                    is_allowed, created_at_utc, json)
                VALUES (
                    $record_id, $collection, $agent_id, $session_id, $thread_id, $access_kind,
                    $is_allowed, $created_at_utc, $json)
                ON CONFLICT(record_id) DO UPDATE SET
                    collection = excluded.collection,
                    agent_id = excluded.agent_id,
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    access_kind = excluded.access_kind,
                    is_allowed = excluded.is_allowed,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$record_id", record.RecordId);
                    Add(command, "$collection", record.Collection);
                    Add(command, "$agent_id", record.AgentId);
                    Add(command, "$session_id", record.SessionId);
                    Add(command, "$thread_id", record.ThreadId);
                    Add(command, "$access_kind", (int)record.AccessKind);
                    Add(command, "$is_allowed", record.IsAllowed ? 1 : 0);
                    Add(command, "$created_at_utc", ToText(record.CreatedAtUtc));
                    Add(command, "$json", ToJson(record));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<MemoryAccessRecord?> IMemoryAccessAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<MemoryAccessRecord>(
                connection,
                "SELECT json FROM memory_access_records WHERE record_id = $record_id",
                command => Add(command, "$record_id", recordId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryAccessRecord>> QueryAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<MemoryAccessRecord>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "collection", "$collection", query.Collection);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            if (query.AccessKind is not null)
            {
                filters.Add("access_kind = $access_kind");
            }

            if (query.IsAllowed is not null)
            {
                filters.Add("is_allowed = $is_allowed");
            }

            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<MemoryAccessRecord>(
                connection,
                $"""
                SELECT json FROM memory_access_records
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, record_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$collection", query.Collection);
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    if (query.AccessKind is not null)
                    {
                        Add(command, "$access_kind", (int)query.AccessKind.Value);
                    }

                    if (query.IsAllowed is not null)
                    {
                        Add(command, "$is_allowed", query.IsAllowed.Value ? 1 : 0);
                    }

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAsync(
        ModelInvocationRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO model_invocations (
                    record_id, session_id, thread_id, agent_id, provider_name, model_name,
                    kind, success, started_at_utc, completed_at_utc, json)
                VALUES (
                    $record_id, $session_id, $thread_id, $agent_id, $provider_name, $model_name,
                    $kind, $success, $started_at_utc, $completed_at_utc, $json)
                ON CONFLICT(record_id) DO UPDATE SET
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    agent_id = excluded.agent_id,
                    provider_name = excluded.provider_name,
                    model_name = excluded.model_name,
                    kind = excluded.kind,
                    success = excluded.success,
                    started_at_utc = excluded.started_at_utc,
                    completed_at_utc = excluded.completed_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$record_id", record.RecordId);
                    Add(command, "$session_id", record.SessionId);
                    Add(command, "$thread_id", record.ThreadId);
                    Add(command, "$agent_id", record.AgentId);
                    Add(command, "$provider_name", record.ProviderName);
                    Add(command, "$model_name", record.ModelName);
                    Add(command, "$kind", (int)record.Kind);
                    Add(command, "$success", record.Success ? 1 : 0);
                    Add(command, "$started_at_utc", ToText(record.StartedAtUtc));
                    Add(command, "$completed_at_utc", ToText(record.CompletedAtUtc));
                    Add(command, "$json", ToJson(record));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<ModelInvocationRecord?> IModelInvocationAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<ModelInvocationRecord>(
                connection,
                "SELECT json FROM model_invocations WHERE record_id = $record_id",
                command => Add(command, "$record_id", recordId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ModelInvocationRecord>> QueryAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<ModelInvocationRecord>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddFilter(filters, "provider_name", "$provider_name", query.ProviderName);
            AddFilter(filters, "model_name", "$model_name", query.ModelName);
            if (query.Kind is not null)
            {
                filters.Add("kind = $kind");
            }

            if (query.Success is not null)
            {
                filters.Add("success = $success");
            }

            AddDateRange(filters, "started_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<ModelInvocationRecord>(
                connection,
                $"""
                SELECT json FROM model_invocations
                {BuildWhere(filters)}
                ORDER BY started_at_utc DESC, record_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptional(command, "$provider_name", query.ProviderName);
                    AddOptional(command, "$model_name", query.ModelName);
                    if (query.Kind is not null)
                    {
                        Add(command, "$kind", (int)query.Kind.Value);
                    }

                    if (query.Success is not null)
                    {
                        Add(command, "$success", query.Success.Value ? 1 : 0);
                    }

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAsync(
        OrchestrationEvent @event,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO orchestration_events (event_id, session_id, thread_id, event_type, created_at_utc, json)
                VALUES ($event_id, $session_id, $thread_id, $event_type, $created_at_utc, $json)
                """,
                command =>
                {
                    Add(command, "$event_id", @event.EventId);
                    Add(command, "$session_id", @event.SessionId);
                    Add(command, "$thread_id", GetThreadId(@event));
                    Add(command, "$event_type", (int)@event.EventType);
                    Add(command, "$created_at_utc", ToText(@event.CreatedAtUtc));
                    Add(command, "$json", ToJson(@event));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<OrchestrationEvent?> IOrchestrationEventStore.GetAsync(
        string eventId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<OrchestrationEvent>(
                connection,
                "SELECT json FROM orchestration_events WHERE event_id = $event_id",
                command => Add(command, "$event_id", eventId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrchestrationEvent>> QueryAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<OrchestrationEvent>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            if (query.EventType is not null)
            {
                filters.Add("event_type = $event_type");
            }

            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<OrchestrationEvent>(
                connection,
                $"""
                SELECT json FROM orchestration_events
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, event_type ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    if (query.EventType is not null)
                    {
                        Add(command, "$event_type", (int)query.EventType.Value);
                    }

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentArtifact> SaveAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);

        string artifactId = string.IsNullOrWhiteSpace(request.ArtifactId)
            ? Guid.NewGuid().ToString("N")
            : request.ArtifactId;

        byte[] bytes;
        await using (MemoryStream buffer = new())
        {
            await content.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        AgentArtifact artifact = new(
            artifactId,
            request.Kind,
            $"artifact://{artifactId}",
            request.DisplayName,
            request.MimeType,
            bytes.LongLength,
            DateTimeOffset.UtcNow,
            request.SessionId,
            request.ThreadId,
            request.AgentId,
            request.SourceToolId,
            request.SourceCallId,
            request.Metadata);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO artifacts (
                    artifact_id, kind, session_id, thread_id, agent_id, source_tool_id,
                    created_at_utc, content, json)
                VALUES (
                    $artifact_id, $kind, $session_id, $thread_id, $agent_id, $source_tool_id,
                    $created_at_utc, $content, $json)
                ON CONFLICT(artifact_id) DO UPDATE SET
                    kind = excluded.kind,
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    agent_id = excluded.agent_id,
                    source_tool_id = excluded.source_tool_id,
                    created_at_utc = excluded.created_at_utc,
                    content = excluded.content,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$artifact_id", artifact.ArtifactId);
                    Add(command, "$kind", artifact.Kind);
                    Add(command, "$session_id", artifact.SessionId);
                    Add(command, "$thread_id", artifact.ThreadId);
                    Add(command, "$agent_id", artifact.AgentId);
                    Add(command, "$source_tool_id", artifact.SourceToolId);
                    Add(command, "$created_at_utc", ToText(artifact.CreatedAtUtc));
                    Add(command, "$content", bytes);
                    Add(command, "$json", ToJson(artifact));
                },
                cancellationToken);
            return artifact;
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<AgentArtifact?> IAgentArtifactStore.GetAsync(
        string artifactId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<AgentArtifact>(
                connection,
                "SELECT json FROM artifacts WHERE artifact_id = $artifact_id",
                command => Add(command, "$artifact_id", artifactId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Stream> OpenReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            byte[]? bytes = await ReadSingleBlobAsync(
                connection,
                "SELECT content FROM artifacts WHERE artifact_id = $artifact_id",
                command => Add(command, "$artifact_id", artifactId),
                cancellationToken);
            if (bytes is null)
            {
                throw new FileNotFoundException($"Artifact '{artifactId}' was not found.");
            }

            return new MemoryStream(bytes, writable: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentArtifact>> QueryAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<AgentArtifact>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddFilter(filters, "kind", "$kind", query.Kind);
            AddFilter(filters, "source_tool_id", "$source_tool_id", query.SourceToolId);
            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<AgentArtifact>(
                connection,
                $"""
                SELECT json FROM artifacts
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, artifact_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptional(command, "$kind", query.Kind);
                    AddOptional(command, "$source_tool_id", query.SourceToolId);
                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SignalAsync(
        AgentRunControlSignal signal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            await ExecuteAsync(connection,
                "INSERT OR IGNORE INTO run_control_signal_observations (signal_id, thread_id, json) SELECT signal_id, thread_id, json FROM run_control_signals WHERE signal_id = $signal_id",
                command => { command.Transaction = transaction; Add(command, "$signal_id", signal.SignalId); }, cancellationToken);
            await ExecuteAsync(connection,
                "INSERT OR IGNORE INTO run_control_signal_observations (signal_id, thread_id, json) VALUES ($signal_id, $thread_id, $json)",
                command => { command.Transaction = transaction; Add(command, "$signal_id", signal.SignalId); Add(command, "$thread_id", signal.ThreadId); Add(command, "$json", ToJson(signal)); }, cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO run_control_signals (
                    signal_id, thread_id, kind, created_at_utc, json)
                VALUES ($signal_id, $thread_id, $kind, $created_at_utc, $json)
                ON CONFLICT(signal_id) DO UPDATE SET
                    thread_id = excluded.thread_id,
                    kind = excluded.kind,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$signal_id", signal.SignalId);
                    Add(command, "$thread_id", signal.ThreadId);
                    Add(command, "$kind", (int)signal.Kind);
                    Add(command, "$created_at_utc", ToText(signal.CreatedAtUtc));
                    Add(command, "$json", ToJson(signal));
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunControlSignal?> GetSignalAsync(
        string threadId, string signalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            IReadOnlyList<AgentRunControlSignal> matches = await ReadManyJsonAsync<AgentRunControlSignal>(connection,
                "SELECT json FROM run_control_signal_observations WHERE thread_id = $thread_id AND signal_id = $signal_id UNION SELECT json FROM run_control_signals WHERE thread_id = $thread_id AND signal_id = $signal_id LIMIT 2",
                command => { Add(command, "$thread_id", threadId); Add(command, "$signal_id", signalId); }, cancellationToken);
            AgentRunControlSignal? signal = matches.Count == 1 ? matches[0] : null;
            return signal?.ThreadId == threadId && signal.SignalId == signalId ? signal : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<AgentRunControlSignal?> GetLatestAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<AgentRunControlSignal>(
                connection,
                """
                SELECT json FROM run_control_signals
                WHERE thread_id = $thread_id AND kind IN ($cancel, $suspend)
                ORDER BY created_at_utc DESC, signal_id ASC
                LIMIT 1
                """,
                command =>
                {
                    Add(command, "$thread_id", threadId);
                    Add(command, "$cancel", (int)AgentRunControlSignalKind.Cancel);
                    Add(command, "$suspend", (int)AgentRunControlSignalKind.Suspend);
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(
        string threadId,
        string? signalId = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            await ExecuteAsync(connection,
                "INSERT OR IGNORE INTO run_control_signal_observations (signal_id, thread_id, json) SELECT signal_id, thread_id, json FROM run_control_signals WHERE thread_id = $thread_id",
                command => { command.Transaction = transaction; Add(command, "$thread_id", threadId); }, cancellationToken);
            string sql = string.IsNullOrWhiteSpace(signalId)
                ? "DELETE FROM run_control_signals WHERE thread_id = $thread_id"
                : "DELETE FROM run_control_signals WHERE thread_id = $thread_id AND signal_id = $signal_id";
            await ExecuteAsync(
                connection,
                sql,
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$thread_id", threadId);
                    Add(command, "$signal_id", signalId);
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> CreateAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(payload);
        ValidateCreation(job, payload);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            int affected = await ExecuteAsync(
                connection,
                """
                INSERT OR IGNORE INTO run_jobs (
                    job_id, kind, status, agent_id, session_id, thread_id,
                    created_at_utc, owner_id, lease_until_utc, heartbeat_at_utc,
                    next_attempt_at_utc, attempt, json)
                VALUES (
                    $job_id, $kind, $status, $agent_id, $session_id, $thread_id,
                    $created_at_utc, $owner_id, $lease_until_utc, $heartbeat_at_utc,
                    $next_attempt_at_utc, $attempt, $json)
                """,
                command =>
                {
                    command.Transaction = transaction;
                    AddJobParameters(command, job);
                },
                cancellationToken);
            if (affected != 1)
            {
                return false;
            }

            await ExecuteAsync(
                connection,
                "INSERT INTO run_job_payloads (job_id, json) VALUES ($job_id, $json)",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", job.JobId);
                    Add(command, "$json", ToJson(AgentRunJobPayloadDto.FromDomain(payload)));
                },
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<AgentRunJobDescriptor?> IAgentRunJobStore.GetAsync(
        string jobId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command => Add(command, "$job_id", jobId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<AgentRunJobDescriptor>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            if (query.Status is not null)
            {
                filters.Add("status = $status");
            }

            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);
            return await ReadManyJsonAsync<AgentRunJobDescriptor>(
                connection,
                $"""
                SELECT json FROM run_jobs
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, job_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    if (query.Status is not null)
                    {
                        Add(command, "$status", (int)query.Status.Value);
                    }

                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobPayload?> GetPayloadAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            AgentRunJobPayloadDto? dto = await ReadSingleJsonAsync<AgentRunJobPayloadDto>(
                connection,
                "SELECT json FROM run_job_payloads WHERE job_id = $job_id",
                command => Add(command, "$job_id", jobId),
                cancellationToken);
            return dto?.ToDomain();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobDescriptor?> TryAcquireAsync(
        string jobId,
        string ownerId,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ValidateAcquire(ownerId, leaseDuration);
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentRunJobDescriptor? job = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", jobId);
                },
                cancellationToken);
            if (job is null || !CanAcquire(job, nowUtc))
            {
                return null;
            }

            int attempt = checked(job.Attempt + 1);
            AgentRunJobDescriptor acquired = job with
            {
                Status = AgentRunJobStatus.Running,
                StartedAtUtc = job.StartedAtUtc ?? nowUtc,
                CompletedAtUtc = null,
                OwnerId = ownerId,
                LeaseUntilUtc = nowUtc.Add(leaseDuration),
                HeartbeatAtUtc = nowUtc,
                NextAttemptAtUtc = null,
                Attempt = attempt
            };
            await UpsertJobAsync(connection, acquired, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            return acquired;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobDescriptor> RenewLeaseAsync(
        AgentRunJobLeaseIdentity lease,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ValidateLease(lease, leaseDuration);
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentRunJobDescriptor? job = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", lease.JobId);
                },
                cancellationToken);
            if (job is null)
            {
                throw new AgentRunJobLeaseOwnershipLostException(
                    lease,
                    $"Agent run job '{lease.JobId}' was not found.");
            }

            if (!HasCurrentUnexpiredLease(job, lease, nowUtc))
            {
                throw new AgentRunJobLeaseOwnershipLostException(
                    lease,
                    $"Agent run job lease '{lease.JobId}/{lease.Attempt}/{lease.OwnerId}' is stale or expired.");
            }

            AgentRunJobDescriptor renewed = job with
            {
                LeaseUntilUtc = nowUtc.Add(leaseDuration),
                HeartbeatAtUtc = nowUtc
            };
            await UpsertJobAsync(connection, renewed, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            return renewed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(finalJob);
        ValidateFinalization(lease, finalJob, result);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentRunJobDescriptor? current = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", lease.JobId);
                },
                cancellationToken);
            if (current is null ||
                !HasSameJobIdentity(current, finalJob) ||
                !HasCurrentUnexpiredLease(current, lease, nowUtc))
            {
                return null;
            }

            AgentRunJobDescriptor published = NormalizeFinalJob(lease, finalJob);
            if (result is null)
            {
                await ExecuteAsync(
                    connection,
                    "DELETE FROM run_job_results WHERE job_id = $job_id",
                    command =>
                    {
                        command.Transaction = transaction;
                        Add(command, "$job_id", lease.JobId);
                    },
                    cancellationToken);
            }
            else
            {
                await ExecuteAsync(
                    connection,
                    """
                    INSERT INTO run_job_results (job_id, owner_id, attempt, json)
                    VALUES ($job_id, $owner_id, $attempt, $json)
                    ON CONFLICT(job_id) DO UPDATE SET
                        owner_id = excluded.owner_id,
                        attempt = excluded.attempt,
                        json = excluded.json
                    """,
                    command =>
                    {
                        command.Transaction = transaction;
                        Add(command, "$job_id", lease.JobId);
                        Add(command, "$owner_id", lease.OwnerId);
                        Add(command, "$attempt", lease.Attempt);
                        Add(command, "$json", ToJson(PersistedJobResultDto.FromDomain(lease, result)));
                    },
                    cancellationToken);
            }

            await UpsertJobAsync(connection, published, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            return published;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobDescriptor?> TryRecoverAsync(
        AgentRunJobDescriptor observedExpiredJob,
        AgentRunJobDescriptor recoveredJob,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observedExpiredJob);
        ArgumentNullException.ThrowIfNull(recoveredJob);
        ValidateRecovery(observedExpiredJob, recoveredJob);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentRunJobDescriptor? current = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", observedExpiredJob.JobId);
                },
                cancellationToken);
            if (current is null ||
                !MatchesSnapshot(current, observedExpiredJob) ||
                !IsExecutable(current.Status) ||
                current.LeaseUntilUtc is null ||
                current.LeaseUntilUtc > nowUtc)
            {
                return null;
            }

            await ExecuteAsync(
                connection,
                "DELETE FROM run_job_results WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", current.JobId);
                },
                cancellationToken);
            await UpsertJobAsync(connection, recoveredJob, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            return recoveredJob;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunJobDescriptor?> TryRequestControlAsync(
        AgentRunJobDescriptor observedJob,
        AgentRunJobDescriptor requestedJob,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observedJob);
        ArgumentNullException.ThrowIfNull(requestedJob);
        ValidateControlRequest(observedJob, requestedJob);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentRunJobDescriptor? current = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", observedJob.JobId);
                },
                cancellationToken);
            if (current is null ||
                !MatchesSnapshot(current, observedJob) ||
                !HasActiveControlLease(current, DateTimeOffset.UtcNow))
            {
                return null;
            }

            await UpsertJobAsync(connection, requestedJob, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken);
            return requestedJob;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            AgentRunJobDescriptor? job = await ReadSingleJsonAsync<AgentRunJobDescriptor>(
                connection,
                "SELECT json FROM run_jobs WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", jobId);
                },
                cancellationToken);
            PersistedJobResultDto? dto = await ReadSingleJsonAsync<PersistedJobResultDto>(
                connection,
                "SELECT json FROM run_job_results WHERE job_id = $job_id",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$job_id", jobId);
                },
                cancellationToken);
            return job is not null &&
                   dto?.Lease is not null &&
                   dto.Result is not null &&
                   IsPublished(job.Status) &&
                   ResultMatches(job, dto.Lease)
                ? dto.Result.ToDomain()
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SavePlanAsync(
        AgentPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO plans (plan_id, session_id, thread_id, agent_id, created_at_utc, json)
                VALUES ($plan_id, $session_id, $thread_id, $agent_id, $created_at_utc, $json)
                ON CONFLICT(plan_id) DO UPDATE SET
                    session_id = excluded.session_id,
                    thread_id = excluded.thread_id,
                    agent_id = excluded.agent_id,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$plan_id", plan.PlanId);
                    Add(command, "$session_id", GetPlanSessionId(plan));
                    Add(command, "$thread_id", plan.ThreadId);
                    Add(command, "$agent_id", plan.AgentId);
                    Add(command, "$created_at_utc", ToText(plan.CreatedAtUtc));
                    Add(command, "$json", ToJson(plan));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<AgentPlan>(
                connection,
                "SELECT json FROM plans WHERE plan_id = $plan_id",
                command => Add(command, "$plan_id", planId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<AgentPlan>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            AddFilter(filters, "session_id", "$session_id", query.SessionId);
            AddFilter(filters, "thread_id", "$thread_id", query.ThreadId);
            AddFilter(filters, "agent_id", "$agent_id", query.AgentId);
            AddDateRange(filters, "created_at_utc", query.FromUtc, query.ToUtc);

            return await ReadManyJsonAsync<AgentPlan>(
                connection,
                $"""
                SELECT json FROM plans
                {BuildWhere(filters)}
                ORDER BY created_at_utc DESC, plan_id ASC
                LIMIT $take
                """,
                command =>
                {
                    AddOptional(command, "$session_id", query.SessionId);
                    AddOptional(command, "$thread_id", query.ThreadId);
                    AddOptional(command, "$agent_id", query.AgentId);
                    AddOptionalDateRange(command, query.FromUtc, query.ToUtc);
                    Add(command, "$take", Math.Min(query.Take, 1000));
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SavePlanCheckpointAsync(
        PlanCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO plan_checkpoints (checkpoint_id, plan_id, thread_id, agent_id, status, created_at_utc, json)
                VALUES ($checkpoint_id, $plan_id, $thread_id, $agent_id, $status, $created_at_utc, $json)
                ON CONFLICT(checkpoint_id) DO UPDATE SET
                    plan_id = excluded.plan_id,
                    thread_id = excluded.thread_id,
                    agent_id = excluded.agent_id,
                    status = excluded.status,
                    created_at_utc = excluded.created_at_utc,
                    json = excluded.json
                """,
                command =>
                {
                    Add(command, "$checkpoint_id", checkpoint.CheckpointId);
                    Add(command, "$plan_id", checkpoint.PlanId);
                    Add(command, "$thread_id", checkpoint.ThreadId);
                    Add(command, "$agent_id", checkpoint.AgentId);
                    Add(command, "$status", (int)checkpoint.Status);
                    Add(command, "$created_at_utc", ToText(checkpoint.CreatedAtUtc));
                    Add(command, "$json", ToJson(checkpoint));
                },
                cancellationToken);

            await ExecuteAsync(
                connection,
                """
                INSERT INTO latest_plan_checkpoints (plan_id, checkpoint_id)
                VALUES ($plan_id, $checkpoint_id)
                ON CONFLICT(plan_id) DO UPDATE SET checkpoint_id = excluded.checkpoint_id
                """,
                command =>
                {
                    Add(command, "$plan_id", checkpoint.PlanId);
                    Add(command, "$checkpoint_id", checkpoint.CheckpointId);
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<PlanCheckpoint>(
                connection,
                """
                SELECT pc.json
                FROM latest_plan_checkpoints latest
                INNER JOIN plan_checkpoints pc ON pc.checkpoint_id = latest.checkpoint_id
                WHERE latest.plan_id = $plan_id
                """,
                command => Add(command, "$plan_id", planId),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureSchema()
    {
        using SqliteConnection connection = new(_connectionString);
        connection.Open();
        using (SqliteCommand configuration = connection.CreateCommand())
        {
            configuration.CommandText = "PRAGMA busy_timeout = 30000; PRAGMA journal_mode = WAL;";
            configuration.ExecuteNonQuery();
        }

        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS sessions (
                session_id TEXT PRIMARY KEY,
                agent_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS threads (
                thread_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                status INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                thread_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS checkpoints (
                checkpoint_id TEXT PRIMARY KEY,
                thread_id TEXT NOT NULL,
                session_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS latest_checkpoints (
                thread_id TEXT PRIMARY KEY,
                checkpoint_id TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS approvals (
                approval_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS approval_resolutions (
                approval_id TEXT PRIMARY KEY,
                resolved_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS approval_continuations (
                approval_id TEXT PRIMARY KEY,
                claim_id TEXT NOT NULL,
                state INTEGER NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tool_executions (
                record_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                capability_id TEXT NULL,
                tool_id TEXT NOT NULL,
                success INTEGER NOT NULL,
                failure_kind INTEGER NULL,
                code TEXT NULL,
                started_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tool_execution_states (
                execution_id TEXT PRIMARY KEY,
                approval_id TEXT NULL,
                approval_claim_id TEXT NULL,
                lifecycle INTEGER NOT NULL,
                prepared_at_utc TEXT NOT NULL,
                json TEXT NOT NULL,
                UNIQUE (approval_id, approval_claim_id)
            );

            CREATE TABLE IF NOT EXISTS memory_access_records (
                record_id TEXT PRIMARY KEY,
                collection TEXT NOT NULL,
                agent_id TEXT NULL,
                session_id TEXT NULL,
                thread_id TEXT NULL,
                access_kind INTEGER NOT NULL,
                is_allowed INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS model_invocations (
                record_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                provider_name TEXT NOT NULL,
                model_name TEXT NOT NULL,
                kind INTEGER NOT NULL,
                success INTEGER NOT NULL,
                started_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS orchestration_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                event_id TEXT NULL,
                session_id TEXT NOT NULL,
                thread_id TEXT NULL,
                event_type INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS artifacts (
                artifact_id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                session_id TEXT NULL,
                thread_id TEXT NULL,
                agent_id TEXT NULL,
                source_tool_id TEXT NULL,
                created_at_utc TEXT NOT NULL,
                content BLOB NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS run_control_signals (
                signal_id TEXT PRIMARY KEY,
                thread_id TEXT NOT NULL,
                kind INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS run_jobs (
                job_id TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                status INTEGER NOT NULL,
                agent_id TEXT NOT NULL,
                session_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                owner_id TEXT NULL,
                lease_until_utc TEXT NULL,
                heartbeat_at_utc TEXT NULL,
                next_attempt_at_utc TEXT NULL,
                attempt INTEGER NOT NULL DEFAULT 0,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS run_job_payloads (
                job_id TEXT PRIMARY KEY,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS run_job_results (
                job_id TEXT PRIMARY KEY,
                owner_id TEXT NULL,
                attempt INTEGER NOT NULL DEFAULT 0,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS plans (
                plan_id TEXT PRIMARY KEY,
                session_id TEXT NULL,
                thread_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS plan_checkpoints (
                checkpoint_id TEXT PRIMARY KEY,
                plan_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                status INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS latest_plan_checkpoints (
                plan_id TEXT PRIMARY KEY,
                checkpoint_id TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS agent_executions (
                execution_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                agent_id TEXT NOT NULL,
                primary_thread_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                lifecycle INTEGER NOT NULL,
                is_terminal INTEGER NOT NULL,
                correlation_authority TEXT NULL,
                correlation_scope_key TEXT NULL,
                correlation_external_key TEXT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS run_control_signal_observations (
                signal_id TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                json TEXT NOT NULL,
                PRIMARY KEY (signal_id, thread_id, json)
            );

            CREATE INDEX IF NOT EXISTS idx_messages_thread_sequence ON messages(thread_id, sequence);
            CREATE INDEX IF NOT EXISTS idx_tool_executions_query ON tool_executions(session_id, thread_id, tool_id, success, failure_kind, code, started_at_utc);
            CREATE INDEX IF NOT EXISTS idx_memory_access_records_query ON memory_access_records(collection, agent_id, session_id, thread_id, access_kind, is_allowed, created_at_utc);
            CREATE INDEX IF NOT EXISTS idx_model_invocations_query ON model_invocations(session_id, thread_id, agent_id, provider_name, model_name, kind, success, started_at_utc);
            CREATE INDEX IF NOT EXISTS idx_orchestration_events_query ON orchestration_events(session_id, thread_id, event_type, created_at_utc);
            CREATE INDEX IF NOT EXISTS idx_orchestration_events_event_id ON orchestration_events(event_id);
            CREATE INDEX IF NOT EXISTS idx_artifacts_query ON artifacts(session_id, thread_id, agent_id, kind, created_at_utc);
            CREATE INDEX IF NOT EXISTS idx_run_jobs_query ON run_jobs(session_id, thread_id, agent_id, status, created_at_utc);
            CREATE INDEX IF NOT EXISTS idx_plans_query ON plans(session_id, thread_id, agent_id, created_at_utc);
            CREATE INDEX IF NOT EXISTS idx_plan_checkpoints_query ON plan_checkpoints(plan_id, status, created_at_utc);
            CREATE UNIQUE INDEX IF NOT EXISTS idx_agent_executions_active_thread
                ON agent_executions(session_id, agent_id, primary_thread_id) WHERE is_terminal = 0;
            CREATE INDEX IF NOT EXISTS idx_agent_executions_correlation
                ON agent_executions(session_id, agent_id, correlation_authority,
                                    correlation_scope_key, correlation_external_key, created_at_utc, execution_id);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, transaction, "tool_executions", "failure_kind", "INTEGER NULL");
        EnsureColumn(connection, transaction, "tool_executions", "code", "TEXT NULL");
        EnsureColumn(connection, transaction, "orchestration_events", "event_id", "TEXT NULL");
        EnsureColumn(connection, transaction, "run_jobs", "owner_id", "TEXT NULL");
        EnsureColumn(connection, transaction, "run_jobs", "heartbeat_at_utc", "TEXT NULL");
        EnsureColumn(connection, transaction, "run_jobs", "attempt", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, transaction, "run_job_results", "owner_id", "TEXT NULL");
        EnsureColumn(connection, transaction, "run_job_results", "attempt", "INTEGER NOT NULL DEFAULT 0");

        using SqliteCommand migrateJobs = connection.CreateCommand();
        migrateJobs.Transaction = transaction;
        migrateJobs.CommandText =
            """
            UPDATE run_jobs
            SET owner_id = json_extract(json, '$.OwnerId'),
                heartbeat_at_utc = json_extract(json, '$.HeartbeatAtUtc'),
                attempt = COALESCE(json_extract(json, '$.Attempt'), 0)
            WHERE owner_id IS NULL AND attempt = 0 AND json_valid(json)
            """;
        migrateJobs.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void EnsureColumn(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        string columnName,
        string columnDefinition)
    {
        using SqliteCommand readCommand = connection.CreateCommand();
        readCommand.Transaction = transaction;
        readCommand.CommandText = $"PRAGMA table_info({tableName})";
        using SqliteDataReader reader = readCommand.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        using SqliteCommand alterCommand = connection.CreateCommand();
        alterCommand.Transaction = transaction;
        alterCommand.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition}";
        alterCommand.ExecuteNonQuery();
    }

    private async Task UpsertThreadAsync(
        SqliteConnection connection,
        ConversationThread thread,
        CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            connection,
            """
            INSERT INTO threads (thread_id, session_id, agent_id, status, created_at_utc, updated_at_utc, json)
            VALUES ($thread_id, $session_id, $agent_id, $status, $created_at_utc, $updated_at_utc, $json)
            ON CONFLICT(thread_id) DO UPDATE SET
                session_id = excluded.session_id,
                agent_id = excluded.agent_id,
                status = excluded.status,
                updated_at_utc = excluded.updated_at_utc,
                json = excluded.json
            """,
            command =>
            {
                Add(command, "$thread_id", thread.ThreadId);
                Add(command, "$session_id", thread.SessionId);
                Add(command, "$agent_id", thread.AgentId);
                Add(command, "$status", (int)thread.Status);
                Add(command, "$created_at_utc", ToText(thread.CreatedAtUtc));
                Add(command, "$updated_at_utc", ToText(thread.UpdatedAtUtc));
                Add(command, "$json", ToJson(thread));
            },
            cancellationToken);
    }

    private async Task UpsertJobAsync(
        SqliteConnection connection,
        AgentRunJobDescriptor job,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await ExecuteAsync(
            connection,
            """
            INSERT INTO run_jobs (
                job_id, kind, status, agent_id, session_id, thread_id,
                created_at_utc, owner_id, lease_until_utc, heartbeat_at_utc,
                next_attempt_at_utc, attempt, json)
            VALUES (
                $job_id, $kind, $status, $agent_id, $session_id, $thread_id,
                $created_at_utc, $owner_id, $lease_until_utc, $heartbeat_at_utc,
                $next_attempt_at_utc, $attempt, $json)
            ON CONFLICT(job_id) DO UPDATE SET
                kind = excluded.kind,
                status = excluded.status,
                agent_id = excluded.agent_id,
                session_id = excluded.session_id,
                thread_id = excluded.thread_id,
                created_at_utc = excluded.created_at_utc,
                owner_id = excluded.owner_id,
                lease_until_utc = excluded.lease_until_utc,
                heartbeat_at_utc = excluded.heartbeat_at_utc,
                next_attempt_at_utc = excluded.next_attempt_at_utc,
                attempt = excluded.attempt,
                json = excluded.json
            """,
            command =>
            {
                command.Transaction = transaction;
                AddJobParameters(command, job);
            },
            cancellationToken);
    }

    private static void AddJobParameters(SqliteCommand command, AgentRunJobDescriptor job)
    {
        Add(command, "$job_id", job.JobId);
        Add(command, "$kind", (int)job.Kind);
        Add(command, "$status", (int)job.Status);
        Add(command, "$agent_id", job.AgentId);
        Add(command, "$session_id", job.SessionId);
        Add(command, "$thread_id", job.ThreadId);
        Add(command, "$created_at_utc", ToText(job.CreatedAtUtc));
        Add(command, "$owner_id", job.OwnerId);
        Add(command, "$lease_until_utc", ToNullableText(job.LeaseUntilUtc));
        Add(command, "$heartbeat_at_utc", ToNullableText(job.HeartbeatAtUtc));
        Add(command, "$next_attempt_at_utc", ToNullableText(job.NextAttemptAtUtc));
        Add(command, "$attempt", job.Attempt);
        Add(command, "$json", ToJson(job));
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteAsync(connection, "PRAGMA busy_timeout = 5000", _ => { }, cancellationToken);
            return connection;
        }
        catch
        {
            // The caller cannot dispose a connection that setup never returned.
            await connection.DisposeAsync();
            throw;
        }
    }

    private static Task<ToolExecutionState?> ReadToolExecutionStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string executionId,
        CancellationToken cancellationToken)
    {
        return ReadSingleJsonAsync<ToolExecutionState>(
            connection,
            "SELECT json FROM tool_execution_states WHERE execution_id = $execution_id",
            command =>
            {
                command.Transaction = transaction;
                Add(command, "$execution_id", executionId);
            },
            cancellationToken);
    }

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T?> ReadSingleJsonAsync<T>(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is null || scalar is DBNull
            ? default
            : JsonSerializer.Deserialize<T>((string)scalar, JsonOptions);
    }

    private static async Task<byte[]?> ReadSingleBlobAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is null || scalar is DBNull ? null : (byte[])scalar;
    }

    private static async Task<IReadOnlyList<T>> ReadManyJsonAsync<T>(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        List<T> values = new();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string json = reader.GetString(0);
            T? value = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (value is not null)
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static string BuildWhere(List<string> filters)
    {
        return filters.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", filters)}";
    }

    private static void AddFilter(
        List<string> filters,
        string column,
        string parameter,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        filters.Add($"{column} = {parameter}");
    }

    private static void AddDateRange(
        List<string> filters,
        string column,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        if (fromUtc is not null)
        {
            filters.Add($"{column} >= $from_utc");
        }

        if (toUtc is not null)
        {
            filters.Add($"{column} <= $to_utc");
        }
    }

    private static void AddOptional(SqliteCommand command, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Add(command, name, value);
        }
    }

    private static void AddOptionalDateRange(
        SqliteCommand command,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc)
    {
        if (fromUtc is not null)
        {
            Add(command, "$from_utc", ToText(fromUtc.Value));
        }

        if (toUtc is not null)
        {
            Add(command, "$to_utc", ToText(toUtc.Value));
        }
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        if (value is null)
        {
            command.Parameters.AddWithValue(name, DBNull.Value);
            return;
        }

        command.Parameters.AddWithValue(name, value);
    }

    private static string ToJson<T>(T value)
    {
        return JsonSerializer.Serialize(value, JsonOptions);
    }

    private static string ToText(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    private static string? ToNullableText(DateTimeOffset? value)
    {
        return value is null ? null : ToText(value.Value);
    }

    private static string? GetPlanSessionId(AgentPlan plan)
    {
        return plan.Metadata is not null &&
               plan.Metadata.TryGetValue(OrchestrationEventMetadataKeys.SessionId, out string? sessionId) &&
               !string.IsNullOrWhiteSpace(sessionId)
            ? sessionId
            : null;
    }

    private static bool CanAcquire(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        if (job.Status == AgentRunJobStatus.Queued)
        {
            return job.OwnerId is null || job.LeaseUntilUtc is null || job.LeaseUntilUtc <= nowUtc;
        }

        return IsExecutable(job.Status) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc <= nowUtc;
    }

    private static bool IsExecutable(AgentRunJobStatus status)
    {
        return status is AgentRunJobStatus.Running
            or AgentRunJobStatus.CancelRequested
            or AgentRunJobStatus.SuspendRequested;
    }

    private static bool IsPublished(AgentRunJobStatus status)
    {
        return status is AgentRunJobStatus.WaitingForApproval
            or AgentRunJobStatus.Completed
            or AgentRunJobStatus.Failed
            or AgentRunJobStatus.Cancelled
            or AgentRunJobStatus.Suspended;
    }

    private static bool HasCurrentUnexpiredLease(
        AgentRunJobDescriptor job,
        AgentRunJobLeaseIdentity lease,
        DateTimeOffset nowUtc)
    {
        return IsExecutable(job.Status) &&
               string.Equals(job.JobId, lease.JobId, StringComparison.Ordinal) &&
               job.Attempt == lease.Attempt &&
               string.Equals(job.OwnerId, lease.OwnerId, StringComparison.Ordinal) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static bool HasActiveControlLease(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        return job.Status == AgentRunJobStatus.Running &&
               job.Attempt > 0 &&
               !string.IsNullOrWhiteSpace(job.OwnerId) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static bool MatchesSnapshot(AgentRunJobDescriptor current, AgentRunJobDescriptor observed)
    {
        return HasSameJobIdentity(current, observed) &&
               current.Status == observed.Status &&
               current.StartedAtUtc == observed.StartedAtUtc &&
               current.CompletedAtUtc == observed.CompletedAtUtc &&
               string.Equals(current.Error, observed.Error, StringComparison.Ordinal) &&
               SameMetadata(current.Metadata, observed.Metadata) &&
               string.Equals(current.OwnerId, observed.OwnerId, StringComparison.Ordinal) &&
               current.LeaseUntilUtc == observed.LeaseUntilUtc &&
               current.HeartbeatAtUtc == observed.HeartbeatAtUtc &&
               current.NextAttemptAtUtc == observed.NextAttemptAtUtc;
    }

    private static bool SameMetadata(
        IReadOnlyDictionary<string, string>? current,
        IReadOnlyDictionary<string, string>? observed)
    {
        if (ReferenceEquals(current, observed))
        {
            return true;
        }

        if (current is null || observed is null || current.Count != observed.Count)
        {
            return false;
        }

        return current.All(pair => observed.Any(candidate =>
            string.Equals(pair.Key, candidate.Key, StringComparison.Ordinal) &&
            string.Equals(pair.Value, candidate.Value, StringComparison.Ordinal)));
    }

    private static bool ResultMatches(AgentRunJobDescriptor job, AgentRunJobLeaseIdentity lease)
    {
        return string.Equals(job.JobId, lease.JobId, StringComparison.Ordinal) &&
               job.Attempt == lease.Attempt &&
               string.Equals(job.OwnerId, lease.OwnerId, StringComparison.Ordinal);
    }

    private static void ValidateAcquire(string ownerId, TimeSpan leaseDuration)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ArgumentException("Lease owner cannot be empty.", nameof(ownerId));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        }
    }

    private static void ValidateCreation(AgentRunJobDescriptor job, AgentRunJobPayload payload)
    {
        bool requestMatches = payload.Kind switch
        {
            AgentRunJobKind.Run => payload.RunRequest is not null &&
                payload.ApprovalResumeRequest is null &&
                payload.RunRequest.SessionId == job.SessionId &&
                payload.RunRequest.ThreadId == job.ThreadId,
            AgentRunJobKind.ResumeApproval => payload.ApprovalResumeRequest is not null &&
                payload.RunRequest is null &&
                payload.ApprovalResumeRequest.SessionId == job.SessionId &&
                payload.ApprovalResumeRequest.ThreadId == job.ThreadId,
            _ => false
        };
        if (string.IsNullOrWhiteSpace(job.JobId) ||
            string.IsNullOrWhiteSpace(payload.JobId) ||
            !string.Equals(payload.JobId, job.JobId, StringComparison.Ordinal) ||
            payload.Kind != job.Kind ||
            payload.Agent.AgentId != job.AgentId ||
            !requestMatches)
        {
            throw new ArgumentException("Job descriptor and executable payload identities do not match.", nameof(payload));
        }
    }

    private static void ValidateLease(AgentRunJobLeaseIdentity lease, TimeSpan leaseDuration)
    {
        ValidateAcquire(lease.OwnerId, leaseDuration);
        if (string.IsNullOrWhiteSpace(lease.JobId) || lease.Attempt <= 0)
        {
            throw new ArgumentException("Lease identity must contain a job id and positive attempt.", nameof(lease));
        }
    }

    private static void ValidateFinalization(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result)
    {
        ValidateLease(lease, TimeSpan.FromTicks(1));
        if (!string.Equals(finalJob.JobId, lease.JobId, StringComparison.Ordinal) || finalJob.Attempt != lease.Attempt)
        {
            throw new ArgumentException("The final descriptor must identify the fenced attempt.", nameof(finalJob));
        }

        if (finalJob.Status != AgentRunJobStatus.Queued && !IsPublished(finalJob.Status))
        {
            throw new ArgumentException("The final descriptor must publish or requeue the attempt.", nameof(finalJob));
        }

        if (result is not null && !IsPublished(finalJob.Status))
        {
            throw new ArgumentException("A result cannot be published for a queued attempt.", nameof(result));
        }
    }

    private static AgentRunJobDescriptor NormalizeFinalJob(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob)
    {
        return finalJob.Status == AgentRunJobStatus.Queued
            ? finalJob with { OwnerId = null, LeaseUntilUtc = null, HeartbeatAtUtc = null }
            : finalJob with { OwnerId = lease.OwnerId, LeaseUntilUtc = null };
    }

    private static void ValidateRecovery(AgentRunJobDescriptor observed, AgentRunJobDescriptor recovered)
    {
        if (!HasSameJobIdentity(observed, recovered) ||
            recovered.Status is not (AgentRunJobStatus.Queued or AgentRunJobStatus.Failed) ||
            recovered.OwnerId is not null ||
            recovered.LeaseUntilUtc is not null ||
            recovered.HeartbeatAtUtc is not null)
        {
            throw new ArgumentException("Recovery must preserve the observed attempt and transition it to Queued or Failed.", nameof(recovered));
        }
    }

    private static void ValidateControlRequest(AgentRunJobDescriptor observed, AgentRunJobDescriptor requested)
    {
        if (!HasActiveControlLease(observed, DateTimeOffset.UtcNow) ||
            !HasSameJobIdentity(observed, requested) ||
            requested.Status is not (AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested) ||
            !string.Equals(requested.OwnerId, observed.OwnerId, StringComparison.Ordinal) ||
            requested.LeaseUntilUtc != observed.LeaseUntilUtc ||
            requested.HeartbeatAtUtc != observed.HeartbeatAtUtc)
        {
            throw new ArgumentException("Control transition requires an active running lease, must preserve the observed attempt, and must request cancel or suspend.", nameof(requested));
        }
    }

    private static bool HasSameJobIdentity(AgentRunJobDescriptor first, AgentRunJobDescriptor second)
    {
        return string.Equals(first.JobId, second.JobId, StringComparison.Ordinal) &&
               first.Kind == second.Kind &&
               first.AgentId == second.AgentId &&
               first.SessionId == second.SessionId &&
               first.ThreadId == second.ThreadId &&
               first.CreatedAtUtc == second.CreatedAtUtc &&
               first.Attempt == second.Attempt;
    }

    private static string? GetThreadId(OrchestrationEvent @event)
    {
        return @event.Metadata is not null &&
               @event.Metadata.TryGetValue("threadId", out string? threadId)
            ? threadId
            : null;
    }

    private static Task<ApprovalContinuation?> ReadApprovalContinuationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string approvalId,
        CancellationToken cancellationToken)
    {
        return ReadSingleJsonAsync<ApprovalContinuation>(
            connection,
            "SELECT json FROM approval_continuations WHERE approval_id = $approval_id",
            command =>
            {
                command.Transaction = transaction;
                Add(command, "$approval_id", approvalId);
            },
            cancellationToken);
    }

    private static ApprovalContinuation ToApprovalContinuation(ApprovalContinuationClaimRequest claim) =>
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

    private static bool ApprovalClaimMatches(
        ApprovalRequest approval,
        ApprovalContinuationClaimRequest claim)
    {
        if (string.IsNullOrWhiteSpace(claim.ClaimId))
        {
            return false;
        }

        return SameExact(approval.ApprovalId, claim.ApprovalId) &&
               SameExact(approval.Session.SessionId, claim.SessionId) &&
               SameExact(approval.Thread.ThreadId, claim.ThreadId) &&
               SameExact(approval.Thread.AgentId, claim.AgentId) &&
               SameExact(approval.Checkpoint.CheckpointId, claim.CheckpointId) &&
               SameExact(ReadSourceRunId(approval), claim.SourceRunId) &&
               SameExact(approval.ToolCall?.CallId, claim.ToolCallId);
    }

    private static bool HasContinuationProtocol(ApprovalResolution resolution) =>
        resolution.Metadata is not null &&
        resolution.Metadata.TryGetValue(ApprovalMetadataKeys.ContinuationProtocol, out string? protocol) &&
        string.Equals(protocol, ApprovalContinuationProtocols.DecisionClaimV1, StringComparison.Ordinal);

    private static bool HasSameApprovalSnapshot(ApprovalRequest left, ApprovalRequest right) =>
        string.Equals(ToJson(left), ToJson(right), StringComparison.Ordinal);

    private static bool HasExecutablePayload(ApprovalRequest approval) =>
        approval.ToolDefinition is not null || approval.ToolCall is not null;

    private static string? ReadSourceRunId(ApprovalRequest approval) =>
        approval.Checkpoint.Metadata is not null &&
        approval.Checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? runId)
            ? runId
            : null;

    private static bool SameExact(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static async Task<bool> MatchesApprovalQueryAsync(
        SqliteConnection connection,
        ApprovalRequest approval,
        ApprovalQuery query,
        CancellationToken cancellationToken)
    {
        if (!Matches(approval.Thread.AgentId, query.AgentId) ||
            (query.SubjectKind is not null && approval.SubjectKind != query.SubjectKind))
        {
            return false;
        }

        if (query.State is null)
        {
            return true;
        }

        ApprovalResolutionDto? dto = await ReadSingleJsonAsync<ApprovalResolutionDto>(
            connection,
            "SELECT json FROM approval_resolutions WHERE approval_id = $approval_id",
            command => Add(command, "$approval_id", approval.ApprovalId),
            cancellationToken);
        ApprovalState state = dto is null
            ? ApprovalState.Pending
            : ToApprovalState(dto.Decision);

        return state == query.State;
    }

    private static ApprovalState ToApprovalState(ApprovalDecisionKind decision)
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

    private sealed record MessageDto(
        string MessageId,
        MessageRole Role,
        List<MessagePartDto> Parts,
        DateTimeOffset CreatedAtUtc,
        string? Name,
        string? ToolCallId,
        List<ToolCallDto>? ToolCalls = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ProviderContinuationDto? ProviderContinuation = null)
    {
        public static MessageDto FromDomain(MultimodalMessage message)
        {
            return new MessageDto(
                message.MessageId,
                message.Role,
                message.Parts.Select(MessagePartDto.FromDomain).ToList(),
                message.CreatedAtUtc,
                message.Name,
                message.ToolCallId,
                message.ToolCalls?.Select(ToolCallDto.FromDomain).ToList(),
                message.ProviderContinuation is null ? null : ProviderContinuationDto.FromDomain(message.ProviderContinuation));
        }

        public MultimodalMessage ToDomain()
        {
            return new MultimodalMessage(
                MessageId,
                Role,
                Parts.Select(part => part.ToDomain()).ToArray(),
                CreatedAtUtc,
                Name,
                ToolCallId,
                ToolCalls?.Select(call => call.ToDomain()).ToArray())
            {
                ProviderContinuation = ProviderContinuation?.ToDomain()
            };
        }
    }

    private sealed record ProviderContinuationDto(
        string Format,
        string ProviderConfigurationFingerprint,
        string SessionId,
        string ThreadId,
        string MessageId,
        string CanonicalMessageFingerprint,
        string PayloadJson,
        string? ProviderResponseId = null)
    {
        public static ProviderContinuationDto FromDomain(ModelProviderContinuation continuation) => new(
            continuation.Format,
            continuation.ProviderConfigurationFingerprint,
            continuation.SessionId,
            continuation.ThreadId,
            continuation.MessageId,
            continuation.CanonicalMessageFingerprint,
            continuation.PayloadJson,
            continuation.ProviderResponseId);

        public ModelProviderContinuation ToDomain() => new(
            Format,
            ProviderConfigurationFingerprint,
            SessionId,
            ThreadId,
            MessageId,
            CanonicalMessageFingerprint,
            PayloadJson,
            ProviderResponseId);
    }

    private sealed record ToolCallDto(
        string CallId,
        string ToolId,
        string ArgumentsJson,
        string? Reasoning)
    {
        public static ToolCallDto FromDomain(ToolCall call)
        {
            return new ToolCallDto(call.CallId, call.ToolId, call.ArgumentsJson, call.Reasoning);
        }

        public ToolCall ToDomain()
        {
            return new ToolCall(CallId, ToolId, ArgumentsJson, Reasoning);
        }
    }

    private sealed record MessagePartDto(
        string Kind,
        string? Text = null,
        string? MimeType = null,
        byte[]? Data = null,
        string? Name = null,
        string? Path = null,
        string? Description = null,
        string? Content = null,
        ArtifactRefDto? Artifact = null)
    {
        public static MessagePartDto FromDomain(MessagePart part)
        {
            return part switch
            {
                TextMessagePart text => new MessagePartDto("text", Text: text.Text),
                ImageMessagePart image => new MessagePartDto("image", MimeType: image.MimeType, Data: image.Data, Name: image.Name),
                BinaryMessagePart binary => new MessagePartDto("binary", MimeType: binary.MimeType, Data: binary.Data, Name: binary.Name, Description: binary.Description),
                FileReferenceMessagePart file => new MessagePartDto("file", Path: file.Path, Description: file.Description),
                ArtifactMessagePart artifact => new MessagePartDto("artifact", Description: artifact.Description, Artifact: ArtifactRefDto.FromDomain(artifact.Artifact)),
                StructuredDataMessagePart structured => new MessagePartDto("structured", MimeType: structured.MimeType, Content: structured.Content),
                _ => throw new NotSupportedException($"Message part kind '{part.Kind}' is not supported.")
            };
        }

        public MessagePart ToDomain()
        {
            return Kind switch
            {
                "text" => new TextMessagePart(Text ?? string.Empty),
                "image" => new ImageMessagePart(MimeType ?? "application/octet-stream", Data ?? Array.Empty<byte>(), Name),
                "binary" => new BinaryMessagePart(MimeType ?? "application/octet-stream", Data ?? Array.Empty<byte>(), Name, Description),
                "file" => new FileReferenceMessagePart(Path ?? string.Empty, Description),
                "artifact" when Artifact is not null => new ArtifactMessagePart(Artifact.ToDomain(), Description),
                "structured" => new StructuredDataMessagePart(MimeType ?? "application/json", Content ?? string.Empty),
                _ => new StructuredDataMessagePart("application/json", JsonSerializer.Serialize(this, JsonOptions))
            };
        }
    }

    private sealed record ArtifactRefDto(
        string ArtifactId,
        string Uri,
        string? Kind,
        string? DisplayName,
        string? MimeType,
        long? SizeBytes)
    {
        public static ArtifactRefDto FromDomain(ArtifactRef artifact)
        {
            return new ArtifactRefDto(
                artifact.ArtifactId,
                artifact.Uri,
                artifact.Kind,
                artifact.DisplayName,
                artifact.MimeType,
                artifact.SizeBytes);
        }

        public ArtifactRef ToDomain()
        {
            return new ArtifactRef(ArtifactId, Uri, Kind, DisplayName, MimeType, SizeBytes);
        }
    }

    private sealed record ApprovalResolutionDto(
        string ApprovalId,
        ApprovalDecisionKind Decision,
        DateTimeOffset ResolvedAtUtc,
        string? Comment,
        MessageDto? UserMessage,
        string? Code = null,
        IReadOnlyDictionary<string, string>? Metadata = null)
    {
        public static ApprovalResolutionDto FromDomain(ApprovalResolution resolution)
        {
            return new ApprovalResolutionDto(
                resolution.ApprovalId,
                resolution.Decision,
                resolution.ResolvedAtUtc,
                resolution.Comment,
                resolution.UserMessage is null ? null : MessageDto.FromDomain(resolution.UserMessage),
                resolution.Code,
                resolution.Metadata);
        }

        public ApprovalResolution ToDomain()
        {
            return new ApprovalResolution(
                ApprovalId,
                Decision,
                ResolvedAtUtc,
                Comment,
                UserMessage?.ToDomain(),
                Code,
                Metadata);
        }
    }

    private sealed record AgentRunResultDto(
        SessionDescriptor Session,
        ConversationThread Thread,
        MessageDto? AssistantMessage,
        List<ToolResult> ToolResults,
        ApprovalRequest? PendingApproval,
        WorkflowCheckpoint? Checkpoint,
        bool IsCompleted)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public GoalContinuityResult? GoalContinuity { get; init; }

        public static AgentRunResultDto FromDomain(AgentRunResult result)
        {
            return new AgentRunResultDto(
                result.Session,
                result.Thread,
                result.AssistantMessage is null ? null : MessageDto.FromDomain(result.AssistantMessage),
                result.ToolResults.ToList(),
                result.PendingApproval,
                result.Checkpoint,
                result.IsCompleted) { GoalContinuity = result.GoalContinuity };
        }

        public AgentRunResult ToDomain()
        {
            return new AgentRunResult(
                Session,
                Thread,
                AssistantMessage?.ToDomain(),
                ToolResults,
                PendingApproval,
                Checkpoint,
                IsCompleted) { GoalContinuity = GoalContinuity };
        }
    }

    private sealed record PersistedJobResultDto(
        AgentRunJobLeaseIdentity Lease,
        AgentRunResultDto Result)
    {
        public static PersistedJobResultDto FromDomain(
            AgentRunJobLeaseIdentity lease,
            AgentRunResult result)
        {
            return new PersistedJobResultDto(lease, AgentRunResultDto.FromDomain(result));
        }
    }

    private sealed record AgentRunJobPayloadDto(
        string JobId,
        AgentRunJobKind Kind,
        AgentProfile Agent,
        AgentRunRequestDto? RunRequest,
        ApprovalResumeRequestDto? ApprovalResumeRequest,
        IReadOnlyDictionary<string, string>? Metadata)
    {
        public static AgentRunJobPayloadDto FromDomain(AgentRunJobPayload payload)
        {
            return new AgentRunJobPayloadDto(
                payload.JobId,
                payload.Kind,
                payload.Agent,
                payload.RunRequest is null ? null : AgentRunRequestDto.FromDomain(payload.RunRequest),
                payload.ApprovalResumeRequest is null ? null : ApprovalResumeRequestDto.FromDomain(payload.ApprovalResumeRequest),
                payload.Metadata);
        }

        public AgentRunJobPayload ToDomain()
        {
            return new AgentRunJobPayload(
                JobId,
                Kind,
                Agent,
                RunRequest?.ToDomain(),
                ApprovalResumeRequest?.ToDomain(),
                Metadata);
        }
    }

    private sealed record AgentRunRequestDto(
        string SessionId,
        MessageDto UserMessage,
        string? ThreadId,
        IReadOnlyDictionary<string, string>? Metadata,
        AgentRunOptions? Options)
    {
        public static AgentRunRequestDto FromDomain(AgentRunRequest request)
        {
            return new AgentRunRequestDto(
                request.SessionId,
                MessageDto.FromDomain(request.UserMessage),
                request.ThreadId,
                request.Metadata,
                request.Options);
        }

        public AgentRunRequest ToDomain()
        {
            return new AgentRunRequest(
                SessionId,
                UserMessage.ToDomain(),
                ThreadId,
                Metadata,
                Options);
        }
    }

    private sealed record ApprovalResumeRequestDto(
        string SessionId,
        string ThreadId,
        string ApprovalId,
        ApprovalDecisionKind Decision,
        string? Comment,
        MessageDto? UserMessage,
        AgentExecutionActivationFence? ExecutionAdmission = null)
    {
        public static ApprovalResumeRequestDto FromDomain(ApprovalResumeRequest request)
        {
            return new ApprovalResumeRequestDto(
                request.SessionId,
                request.ThreadId,
                request.ApprovalId,
                request.Decision,
                request.Comment,
                request.UserMessage is null ? null : MessageDto.FromDomain(request.UserMessage),
                request.ExecutionAdmission);
        }

        public ApprovalResumeRequest ToDomain()
        {
            return new ApprovalResumeRequest(
                SessionId,
                ThreadId,
                ApprovalId,
                Decision,
                Comment,
                UserMessage?.ToDomain())
            {
                ExecutionAdmission = ExecutionAdmission
            };
        }
    }
}
