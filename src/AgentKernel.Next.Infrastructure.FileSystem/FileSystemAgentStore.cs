using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

/// <summary>
/// JSON-file backed store for the current MVP runtime.
/// </summary>
/// <remarks>
/// This is deliberately simple and dependency-free. It gives the kernel durable sessions,
/// threads, checkpoints, approvals, and messages without committing us to a database choice
/// too early. A SQLite or cloud implementation can replace this behind the same interfaces.
/// </remarks>
public sealed partial class FileSystemAgentStore : IAgentRuntimeStore, IToolExecutionStateStore, IAgentExecutionAdmissionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new ExecutionIterationBudgetStateConverter(durableAdvice: true) }
    };

    private readonly string _rootDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<FileSystemAgentStore> _logger;

    public FileSystemAgentStore(
        string rootDirectory,
        ILogger<FileSystemAgentStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Store directory cannot be empty.", nameof(rootDirectory));
        }

        _logger = logger ?? NullLogger<FileSystemAgentStore>.Instance;
        _rootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(_rootDirectory);
        Directory.CreateDirectory(SessionsDirectory);
        Directory.CreateDirectory(ThreadsDirectory);
        Directory.CreateDirectory(CheckpointsDirectory);
        Directory.CreateDirectory(ApprovalsDirectory);
        Directory.CreateDirectory(ApprovalResolutionsDirectory);
        Directory.CreateDirectory(ApprovalLocksDirectory);
        Directory.CreateDirectory(ToolExecutionsDirectory);
        Directory.CreateDirectory(ToolExecutionStatesDirectory);
        Directory.CreateDirectory(OrchestrationEventsDirectory);
        Directory.CreateDirectory(ArtifactsDirectory);
        Directory.CreateDirectory(RunControlDirectory);
        Directory.CreateDirectory(RunJobsDirectory);
        Directory.CreateDirectory(RunJobLocksDirectory);
        Directory.CreateDirectory(RunJobResultsDirectory);
        Directory.CreateDirectory(RunJobPayloadsDirectory);
        Directory.CreateDirectory(PlansDirectory);
        Directory.CreateDirectory(PlanCheckpointsDirectory);
        Directory.CreateDirectory(MemoryAccessDirectory);
        Directory.CreateDirectory(ModelInvocationsDirectory);
        Directory.CreateDirectory(AgentExecutionsDirectory);

        _logger.LogInformation("File system agent store initialized. RootDirectory={RootDirectory}", _rootDirectory);
    }

    private string SessionsDirectory => Path.Combine(_rootDirectory, "sessions");

    private string ThreadsDirectory => Path.Combine(_rootDirectory, "threads");

    private string CheckpointsDirectory => Path.Combine(_rootDirectory, "checkpoints");

    private string ApprovalsDirectory => Path.Combine(_rootDirectory, "approvals");

    private string ApprovalResolutionsDirectory => Path.Combine(_rootDirectory, "approval-resolutions");

    private string ApprovalLocksDirectory => Path.Combine(_rootDirectory, "approval-locks");

    private string ToolExecutionsDirectory => Path.Combine(_rootDirectory, "tool-executions");

    private string ToolExecutionStatesDirectory => Path.Combine(_rootDirectory, "tool-execution-states");

    private string OrchestrationEventsDirectory => Path.Combine(_rootDirectory, "orchestration-events");

    private string ArtifactsDirectory => Path.Combine(_rootDirectory, "artifacts");

    private string RunControlDirectory => Path.Combine(_rootDirectory, "run-control");

    private string RunJobsDirectory => Path.Combine(_rootDirectory, "run-jobs");

    private string RunJobLocksDirectory => Path.Combine(_rootDirectory, "run-job-locks");

    private string RunJobResultsDirectory => Path.Combine(_rootDirectory, "run-job-results");

    private string RunJobPayloadsDirectory => Path.Combine(_rootDirectory, "run-job-payloads");

    private string PlansDirectory => Path.Combine(_rootDirectory, "plans");

    private string PlanCheckpointsDirectory => Path.Combine(_rootDirectory, "plan-checkpoints");

    private string MemoryAccessDirectory => Path.Combine(_rootDirectory, "memory-access");

    private string ModelInvocationsDirectory => Path.Combine(_rootDirectory, "model-invocations");

    private string AgentExecutionsDirectory => Path.Combine(_rootDirectory, "agent-executions");

    public async Task<SessionDescriptor> GetOrCreateSessionAsync(
        string sessionId,
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string path = SessionPath(sessionId);
            SessionDescriptor? existing = await ReadJsonAsync<SessionDescriptor>(path, cancellationToken);
            if (existing is not null)
            {
                _logger.LogDebug("Session loaded from file store. SessionId={SessionId}, AgentId={AgentId}", existing.SessionId, existing.AgentId);
                return existing;
            }

            SessionDescriptor session = new(sessionId, agent.AgentId, DateTimeOffset.UtcNow);
            await WriteJsonAsync(path, session, cancellationToken);
            _logger.LogInformation("Session created in file store. SessionId={SessionId}, AgentId={AgentId}", session.SessionId, session.AgentId);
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
            return await ReadJsonAsync<SessionDescriptor>(SessionPath(sessionId), cancellationToken);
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
            List<SessionDescriptor> sessions = new();
            foreach (string path in Directory.EnumerateFiles(SessionsDirectory, "*.json"))
            {
                SessionDescriptor? session = await ReadJsonAsync<SessionDescriptor>(path, cancellationToken);
                if (session is not null && MatchesQuery(session, query))
                {
                    sessions.Add(session);
                }
            }

            return sessions
                .OrderByDescending(session => session.CreatedAtUtc)
                .ThenBy(session => session.SessionId, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string path = ThreadMessagesPath(threadId);
            // All history writers share the same cross-process publication guard.
            // Managed input application commits its Tool/User pair under this guard.
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            List<MessageDto> messages = await ReadJsonAsync<List<MessageDto>>(path, cancellationToken) ?? new();
            messages.Add(MessageDto.FromDomain(message));
            await WriteJsonAtomicallyAsync(path, messages, cancellationToken);
            _logger.LogDebug(
                "Message appended to file store. ThreadId={ThreadId}, MessageId={MessageId}, Role={Role}, MessageCount={MessageCount}",
                threadId,
                message.MessageId,
                message.Role,
                messages.Count);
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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string path = ThreadMessagesPath(threadId);
            List<MessageDto> messages = await ReadJsonAsync<List<MessageDto>>(path, cancellationToken) ?? new();
            IReadOnlyList<MultimodalMessage> result = messages
                .TakeLast(Math.Max(take, 1))
                .Select(message => message.ToDomain())
                .ToArray();

            _logger.LogTrace(
                "Messages loaded from file store. ThreadId={ThreadId}, RequestedTake={RequestedTake}, ReturnedCount={ReturnedCount}",
                threadId,
                take,
                result.Count);

            return result;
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
            string path = ThreadPath(resolvedThreadId);
            ConversationThread? existing = await ReadJsonAsync<ConversationThread>(path, cancellationToken);
            if (existing is not null)
            {
                _logger.LogDebug("Thread loaded from file store. ThreadId={ThreadId}, SessionId={SessionId}, Status={Status}", existing.ThreadId, existing.SessionId, existing.Status);
                return existing;
            }

            ConversationThread thread = new(
                resolvedThreadId,
                session.SessionId,
                session.AgentId,
                ConversationThreadStatus.Active,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                Metadata: metadata);

            await WriteJsonAsync(path, thread, cancellationToken);
            _logger.LogInformation("Thread created in file store. ThreadId={ThreadId}, SessionId={SessionId}, AgentId={AgentId}", thread.ThreadId, thread.SessionId, thread.AgentId);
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
            ConversationThread? thread = await ReadJsonAsync<ConversationThread>(ThreadPath(threadId), cancellationToken);
            _logger.LogTrace("Thread lookup completed. ThreadId={ThreadId}, Found={Found}", threadId, thread is not null);
            return thread;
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
            List<ConversationThread> threads = new();
            foreach (string path in Directory.EnumerateFiles(ThreadsDirectory, "thread.json", SearchOption.AllDirectories))
            {
                ConversationThread? thread = await ReadJsonAsync<ConversationThread>(path, cancellationToken);
                if (thread is not null && MatchesQuery(thread, query))
                {
                    threads.Add(thread);
                }
            }

            return threads
                .OrderByDescending(thread => thread.UpdatedAtUtc)
                .ThenBy(thread => thread.ThreadId, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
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
            ConversationThread? thread = await ReadJsonAsync<ConversationThread>(ThreadPath(threadId), cancellationToken);
            if (thread is null)
            {
                _logger.LogWarning("Cannot update missing thread status. ThreadId={ThreadId}, TargetStatus={TargetStatus}", threadId, status);
                throw new InvalidOperationException($"Thread '{threadId}' was not found.");
            }

            ConversationThread updated = thread with
            {
                Status = status,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            await WriteJsonAsync(ThreadPath(threadId), updated, cancellationToken);
            _logger.LogInformation("Thread status updated. ThreadId={ThreadId}, OldStatus={OldStatus}, NewStatus={NewStatus}", threadId, thread.Status, status);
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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            await WriteJsonAtomicallyAsync(CheckpointPath(checkpoint.CheckpointId), checkpoint, cancellationToken);
            await WriteCheckpointPointerAsync(LatestCheckpointPath(checkpoint.ThreadId),
                checkpoint.CheckpointId, cancellationToken);
            _logger.LogInformation(
                "Checkpoint saved. CheckpointId={CheckpointId}, Kind={Kind}, SessionId={SessionId}, ThreadId={ThreadId}, Iteration={Iteration}",
                checkpoint.CheckpointId,
                checkpoint.Kind,
                checkpoint.SessionId,
                checkpoint.ThreadId,
                checkpoint.Iteration);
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
            WorkflowCheckpoint? checkpoint = await ReadJsonAsync<WorkflowCheckpoint>(CheckpointPath(checkpointId), cancellationToken);
            _logger.LogTrace("Checkpoint lookup completed. CheckpointId={CheckpointId}, Found={Found}", checkpointId, checkpoint is not null);
            return checkpoint;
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
            string latestPath = LatestCheckpointPath(threadId);
            if (!File.Exists(latestPath))
            {
                _logger.LogTrace("Latest checkpoint was not found. ThreadId={ThreadId}", threadId);
                return null;
            }

            string checkpointId = (await ReadCheckpointPointerAsync(latestPath, cancellationToken)).Trim();
            if (string.IsNullOrWhiteSpace(checkpointId))
            {
                return null;
            }

            WorkflowCheckpoint? checkpoint = await ReadJsonAsync<WorkflowCheckpoint>(CheckpointPath(checkpointId), cancellationToken);
            _logger.LogTrace("Latest checkpoint loaded. ThreadId={ThreadId}, CheckpointId={CheckpointId}, Found={Found}", threadId, checkpointId, checkpoint is not null);
            return checkpoint;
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
            await using FileStream approvalLock = await AcquireApprovalLockAsync(
                request.ApprovalId,
                cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            ApprovalRequest? existing = await ReadJsonAsync<ApprovalRequest>(
                ApprovalPath(request.ApprovalId),
                cancellationToken);
            ApprovalDecisionStateDto? decisionState = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(request.ApprovalId),
                cancellationToken);
            if (existing is not null)
            {
                if (HasSameApprovalSnapshot(existing, request))
                {
                    return;
                }

                if (decisionState is not null ||
                    HasExecutablePayload(existing) ||
                    HasExecutablePayload(request))
                {
                    throw new InvalidOperationException(
                        $"Approval '{request.ApprovalId}' is immutable after an executable payload or decision is persisted.");
                }
            }

            await WriteJsonAtomicallyAsync(ApprovalPath(request.ApprovalId), request, cancellationToken);
            _logger.LogWarning(
                "Approval request saved. ApprovalId={ApprovalId}, SessionId={SessionId}, ThreadId={ThreadId}, SubjectKind={SubjectKind}, Title={Title}",
                request.ApprovalId,
                request.Session.SessionId,
                request.Thread.ThreadId,
                request.SubjectKind,
                request.Title);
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
            ApprovalRequest? approval = await ReadJsonAsync<ApprovalRequest>(ApprovalPath(approvalId), cancellationToken);
            _logger.LogTrace("Approval lookup completed. ApprovalId={ApprovalId}, Found={Found}", approvalId, approval is not null);
            return approval;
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
            List<ApprovalRequest> approvals = new();
            foreach (string path in Directory.EnumerateFiles(ApprovalsDirectory, "*.json"))
            {
                ApprovalRequest? approval = await ReadJsonAsync<ApprovalRequest>(path, cancellationToken);
                if (approval is not null && await MatchesApprovalQueryAsync(approval, query, cancellationToken))
                {
                    approvals.Add(approval);
                }
            }

            return approvals
                .OrderByDescending(approval => approval.CreatedAtUtc)
                .ThenBy(approval => approval.ApprovalId, StringComparer.Ordinal)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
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
            await using FileStream approvalLock = await AcquireApprovalLockAsync(
                resolution.ApprovalId,
                cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            ApprovalRequest? approval = await ReadJsonAsync<ApprovalRequest>(
                ApprovalPath(resolution.ApprovalId),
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

            ApprovalDecisionStateDto? currentState = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(resolution.ApprovalId),
                cancellationToken);
            ApprovalResolution? existingResolution = currentState?.Resolution.ToDomain();
            if (existingResolution is not null)
            {
                return new ApprovalDecisionCommitResult(
                    existingResolution.Decision == resolution.Decision
                        ? ApprovalDecisionCommitOutcome.Idempotent
                        : ApprovalDecisionCommitOutcome.Conflict,
                    existingResolution);
            }

            await WriteJsonAtomicallyAsync(
                ApprovalResolutionPath(resolution.ApprovalId),
                new ApprovalDecisionStateDto(
                    ApprovalResolutionDto.FromDomain(resolution),
                    null),
                cancellationToken);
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
            await using FileStream approvalLock = await AcquireApprovalLockAsync(
                claim.ApprovalId,
                cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            ApprovalRequest? approval = await ReadJsonAsync<ApprovalRequest>(
                ApprovalPath(claim.ApprovalId),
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

            ApprovalDecisionStateDto? currentState = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(claim.ApprovalId),
                cancellationToken);
            ApprovalResolution? resolution = currentState?.Resolution.ToDomain();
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

            ApprovalContinuation? existingContinuation = currentState?.Continuation;
            if (existingContinuation is not null)
            {
                return new ApprovalContinuationClaimResult(
                    existingContinuation.State == ApprovalContinuationState.Applied
                        ? ApprovalContinuationClaimOutcome.AlreadyApplied
                        : ApprovalContinuationClaimOutcome.AlreadyClaimed,
                    existingContinuation);
            }

            ApprovalContinuation continuation = ToApprovalContinuation(claim);
            await WriteJsonAtomicallyAsync(
                ApprovalResolutionPath(claim.ApprovalId),
                new ApprovalDecisionStateDto(
                    currentState!.Resolution,
                    continuation),
                cancellationToken);
            _logger.LogInformation(
                "Approval continuation claim committed. ApprovalId={ApprovalId}, ClaimId={ClaimId}",
                claim.ApprovalId,
                continuation.ClaimId);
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
            ApprovalDecisionStateDto? state = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(approvalId),
                cancellationToken);

            ApprovalResolution? resolution = state?.Resolution.ToDomain();
            _logger.LogTrace("Approval resolution lookup completed. ApprovalId={ApprovalId}, Found={Found}", approvalId, resolution is not null);
            return resolution;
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
            ApprovalDecisionStateDto? state = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(approvalId),
                cancellationToken);
            return state?.Continuation;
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
            await using FileStream approvalLock = await AcquireApprovalLockAsync(
                claim.ApprovalId,
                cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            ApprovalDecisionStateDto? state = await ReadApprovalDecisionStateAsync(
                ApprovalResolutionPath(claim.ApprovalId),
                cancellationToken);
            ApprovalContinuation? continuation = state?.Continuation;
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
                await WriteJsonAtomicallyAsync(
                    ApprovalResolutionPath(claim.ApprovalId),
                    state! with
                    {
                        Continuation = continuation with
                        {
                            State = ApprovalContinuationState.Applied,
                            AppliedAtUtc = appliedAtUtc
                        }
                    },
                    cancellationToken);
            }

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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await WriteJsonAsync(ToolExecutionPath(record.RecordId), record, cancellationToken);
            _logger.LogInformation(
                "Tool execution audit record saved. RecordId={RecordId}, SessionId={SessionId}, ThreadId={ThreadId}, ToolId={ToolId}, CallId={CallId}, Success={Success}",
                record.RecordId,
                record.SessionId,
                record.ThreadId,
                record.ToolId,
                record.CallId,
                record.Success);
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
            ToolExecutionRecord? record = await ReadJsonAsync<ToolExecutionRecord>(
                ToolExecutionPath(recordId),
                cancellationToken);

            _logger.LogTrace("Tool execution audit lookup completed. RecordId={RecordId}, Found={Found}", recordId, record is not null);
            return record;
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<ToolExecutionRecord> records = new();
            foreach (string path in Directory.EnumerateFiles(ToolExecutionsDirectory, "*.json"))
            {
                ToolExecutionRecord? record = await ReadJsonAsync<ToolExecutionRecord>(path, cancellationToken);
                if (record is not null && MatchesQuery(record, query))
                {
                    records.Add(record);
                }
            }

            IReadOnlyList<ToolExecutionRecord> result = records
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenByDescending(record => record.CompletedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            _logger.LogTrace(
                "Tool execution audit query completed. SessionId={SessionId}, ThreadId={ThreadId}, CapabilityId={CapabilityId}, ToolId={ToolId}, Success={Success}, ReturnedCount={ReturnedCount}",
                query.SessionId,
                query.ThreadId,
                query.CapabilityId,
                query.ToolId,
                query.Success,
                result.Count);

            return result;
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
            await using FileStream stateLock = await AcquireToolExecutionStateLockAsync(cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            foreach (string path in Directory.EnumerateFiles(ToolExecutionStatesDirectory, "*.json"))
            {
                ToolExecutionState? candidate = await ReadJsonAsync<ToolExecutionState>(path, cancellationToken);
                if (candidate is not null &&
                    ToolExecutionStateRules.SameApprovalClaim(candidate.Preparation, preparation) &&
                    !string.Equals(candidate.ExecutionId, preparation.ExecutionId, StringComparison.Ordinal))
                {
                    return new ToolExecutionPrepareResult(ToolExecutionPrepareOutcome.Conflict, candidate);
                }
            }

            string pathForExecution = ToolExecutionStatePath(preparation.ExecutionId);
            ToolExecutionState? existing = await ReadJsonAsync<ToolExecutionState>(pathForExecution, cancellationToken);
            if (existing is not null)
            {
                return new ToolExecutionPrepareResult(
                    ToolExecutionStateRules.SamePreparation(existing.Preparation, preparation)
                        ? ToolExecutionPrepareOutcome.Idempotent
                        : ToolExecutionPrepareOutcome.Conflict,
                    existing);
            }

            ToolExecutionState created = new(
                preparation,
                ToolExecutionLifecycleState.Prepared,
                ToolEffectKnowledge.KnownNotExecuted);
            await WriteJsonAtomicallyAsync(pathForExecution, created, cancellationToken);
            return new ToolExecutionPrepareResult(ToolExecutionPrepareOutcome.Created, created);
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
            await using FileStream stateLock = await AcquireToolExecutionStateLockAsync(cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = ToolExecutionStatePath(request.ExecutionId);
            ToolExecutionState? current = await ReadJsonAsync<ToolExecutionState>(path, cancellationToken);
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
            await WriteJsonAtomicallyAsync(path, started, cancellationToken);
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
            await using FileStream stateLock = await AcquireToolExecutionStateLockAsync(cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = ToolExecutionStatePath(completion.ExecutionId);
            ToolExecutionState? current = await ReadJsonAsync<ToolExecutionState>(path, cancellationToken);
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
            await WriteJsonAtomicallyAsync(path, completed, cancellationToken);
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
            return await ReadJsonAsync<ToolExecutionState>(ToolExecutionStatePath(executionId), cancellationToken);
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
            List<ToolExecutionState> states = new();
            foreach (string path in Directory.EnumerateFiles(ToolExecutionStatesDirectory, "*.json"))
            {
                ToolExecutionState? state = await ReadJsonAsync<ToolExecutionState>(path, cancellationToken);
                if (state is not null && ToolExecutionStateRules.Matches(state, query))
                {
                    states.Add(state);
                }
            }

            return states
                .OrderByDescending(state => state.Preparation.PreparedAtUtc)
                .ThenBy(state => state.ExecutionId, StringComparer.Ordinal)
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
            await WriteJsonAsync(MemoryAccessPath(record), record, cancellationToken);
            _logger.LogTrace(
                "Memory access audit record saved. RecordId={RecordId}, AgentId={AgentId}, Collection={Collection}, AccessKind={AccessKind}, IsAllowed={IsAllowed}",
                record.RecordId,
                record.AgentId,
                record.Collection,
                record.AccessKind,
                record.IsAllowed);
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
            foreach (string path in Directory.EnumerateFiles(MemoryAccessDirectory, "*.json"))
            {
                MemoryAccessRecord? record = await ReadJsonAsync<MemoryAccessRecord>(path, cancellationToken);
                if (record?.RecordId.Equals(recordId, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return record;
                }
            }

            return null;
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<MemoryAccessRecord> records = new();
            foreach (string path in Directory.EnumerateFiles(MemoryAccessDirectory, "*.json"))
            {
                MemoryAccessRecord? record = await ReadJsonAsync<MemoryAccessRecord>(path, cancellationToken);
                if (record is not null && MatchesQuery(record, query))
                {
                    records.Add(record);
                }
            }

            return records
                .OrderByDescending(record => record.CreatedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();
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

        bool lockTaken = false;
        try
        {
            await _gate.WaitAsync(cancellationToken);
            lockTaken = true;

            await WriteJsonAsync(ModelInvocationPath(record), record, cancellationToken);
            _logger.LogTrace(
                "Model invocation audit record saved. RecordId={RecordId}, ProviderName={ProviderName}, ModelName={ModelName}, Kind={Kind}, Success={Success}",
                record.RecordId,
                record.ProviderName,
                record.ModelName,
                record.Kind,
                record.Success);
        }
        finally
        {
            if (lockTaken)
            {
                _gate.Release();
            }
        }
    }

    async Task<ModelInvocationRecord?> IModelInvocationAuditStore.GetAsync(
        string recordId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (string path in Directory.EnumerateFiles(ModelInvocationsDirectory, "*.json"))
            {
                ModelInvocationRecord? record = await ReadJsonAsync<ModelInvocationRecord>(path, cancellationToken);
                if (record?.RecordId.Equals(recordId, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return record;
                }
            }

            return null;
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<ModelInvocationRecord> records = new();
            foreach (string path in Directory.EnumerateFiles(ModelInvocationsDirectory, "*.json"))
            {
                ModelInvocationRecord? record = await ReadJsonAsync<ModelInvocationRecord>(path, cancellationToken);
                if (record is not null && MatchesQuery(record, query))
                {
                    records.Add(record);
                }
            }

            return records
                .OrderByDescending(record => record.StartedAtUtc)
                .ThenBy(record => record.RecordId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();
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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await WriteJsonAsync(OrchestrationEventPath(@event), @event, cancellationToken);
            _logger.LogTrace(
                "Orchestration event saved. SessionId={SessionId}, ThreadId={ThreadId}, EventType={EventType}",
                @event.SessionId,
                GetThreadId(@event),
                @event.EventType);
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
            foreach (string path in Directory.EnumerateFiles(OrchestrationEventsDirectory, "*.json"))
            {
                OrchestrationEvent? @event = await ReadJsonAsync<OrchestrationEvent>(path, cancellationToken);
                if (@event?.EventId.Equals(eventId, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return @event;
                }
            }

            return null;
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<OrchestrationEvent> events = new();
            foreach (string path in Directory.EnumerateFiles(OrchestrationEventsDirectory, "*.json"))
            {
                OrchestrationEvent? @event = await ReadJsonAsync<OrchestrationEvent>(path, cancellationToken);
                if (@event is not null && MatchesQuery(@event, query))
                {
                    events.Add(@event);
                }
            }

            IReadOnlyList<OrchestrationEvent> result = events
                .OrderByDescending(@event => @event.CreatedAtUtc)
                .ThenBy(@event => @event.EventType)
                .Take(take)
                .ToArray();

            _logger.LogTrace(
                "Orchestration event query completed. SessionId={SessionId}, ThreadId={ThreadId}, EventType={EventType}, ReturnedCount={ReturnedCount}",
                query.SessionId,
                query.ThreadId,
                query.EventType,
                result.Count);

            return result;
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

        string artifactDirectory = ArtifactDirectory(artifactId);
        string contentPath = ArtifactContentPath(artifactId);
        string metadataPath = ArtifactMetadataPath(artifactId);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(artifactDirectory);
            await using (FileStream stream = File.Create(contentPath))
            {
                await content.CopyToAsync(stream, cancellationToken);
            }

            FileInfo contentInfo = new(contentPath);
            AgentArtifact artifact = new(
                artifactId,
                request.Kind,
                $"artifact://{artifactId}",
                request.DisplayName,
                request.MimeType,
                contentInfo.Length,
                DateTimeOffset.UtcNow,
                request.SessionId,
                request.ThreadId,
                request.AgentId,
                request.SourceToolId,
                request.SourceCallId,
                request.Metadata);

            await WriteJsonAsync(metadataPath, artifact, cancellationToken);
            _logger.LogInformation(
                "Artifact saved. ArtifactId={ArtifactId}, Kind={Kind}, SessionId={SessionId}, ThreadId={ThreadId}, SizeBytes={SizeBytes}",
                artifact.ArtifactId,
                artifact.Kind,
                artifact.SessionId,
                artifact.ThreadId,
                artifact.SizeBytes);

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
            AgentArtifact? artifact = await ReadJsonAsync<AgentArtifact>(
                ArtifactMetadataPath(artifactId),
                cancellationToken);

            _logger.LogTrace("Artifact lookup completed. ArtifactId={ArtifactId}, Found={Found}", artifactId, artifact is not null);
            return artifact;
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
            string contentPath = ArtifactContentPath(artifactId);
            if (!File.Exists(contentPath))
            {
                throw new FileNotFoundException($"Artifact '{artifactId}' was not found.", contentPath);
            }

            return File.OpenRead(contentPath);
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<AgentArtifact> artifacts = new();
            foreach (string path in Directory.EnumerateFiles(ArtifactsDirectory, "metadata.json", SearchOption.AllDirectories))
            {
                AgentArtifact? artifact = await ReadJsonAsync<AgentArtifact>(path, cancellationToken);
                if (artifact is not null && MatchesQuery(artifact, query))
                {
                    artifacts.Add(artifact);
                }
            }

            IReadOnlyList<AgentArtifact> result = artifacts
                .OrderByDescending(artifact => artifact.CreatedAtUtc)
                .ThenBy(artifact => artifact.ArtifactId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            _logger.LogTrace(
                "Artifact query completed. SessionId={SessionId}, ThreadId={ThreadId}, Kind={Kind}, ReturnedCount={ReturnedCount}",
                query.SessionId,
                query.ThreadId,
                query.Kind,
                result.Count);

            return result;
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
            await using FileStream signalLock = await AcquireExclusiveFileLockAsync(RunControlPath(signal.ThreadId) + ".lock", cancellationToken);
            List<AgentRunControlSignal> signals = await ReadJsonAsync<List<AgentRunControlSignal>>(
                RunControlPath(signal.ThreadId),
                cancellationToken) ?? new();
            List<AgentRunControlSignal> observations = await ReadJsonAsync<List<AgentRunControlSignal>>(
                RunControlPath(signal.ThreadId) + ".observations", cancellationToken) ?? new(signals);
            observations.Add(signal);
            await WriteJsonAtomicallyAsync(RunControlPath(signal.ThreadId) + ".observations", observations, cancellationToken);
            signals.Add(signal);
            await WriteJsonAtomicallyAsync(RunControlPath(signal.ThreadId), signals, cancellationToken);

            _logger.LogInformation(
                "Run control signal saved. ThreadId={ThreadId}, SignalId={SignalId}, Kind={Kind}",
                signal.ThreadId,
                signal.SignalId,
                signal.Kind);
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
            await using FileStream signalLock = await AcquireExclusiveFileLockAsync(RunControlPath(threadId) + ".lock", cancellationToken);
            List<AgentRunControlSignal> signals = await ReadJsonAsync<List<AgentRunControlSignal>>(
                RunControlPath(threadId) + ".observations", cancellationToken) ??
                await ReadJsonAsync<List<AgentRunControlSignal>>(RunControlPath(threadId), cancellationToken) ?? new();
            AgentRunControlSignal[] matches = signals.Where(s => s.ThreadId == threadId && s.SignalId == signalId)
                .DistinctBy(s => JsonSerializer.Serialize(s)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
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
            List<AgentRunControlSignal> signals = await ReadJsonAsync<List<AgentRunControlSignal>>(
                RunControlPath(threadId),
                cancellationToken) ?? new();

            return signals
                .OrderByDescending(signal => signal.CreatedAtUtc)
                .FirstOrDefault(signal => signal.Kind is AgentRunControlSignalKind.Cancel or AgentRunControlSignalKind.Suspend);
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
            await using FileStream signalLock = await AcquireExclusiveFileLockAsync(RunControlPath(threadId) + ".lock", cancellationToken);
            string path = RunControlPath(threadId);
            if (!File.Exists(path))
            {
                return;
            }

            List<AgentRunControlSignal> signals = await ReadJsonAsync<List<AgentRunControlSignal>>(path, cancellationToken) ?? new();
            List<AgentRunControlSignal> observations = await ReadJsonAsync<List<AgentRunControlSignal>>(path + ".observations", cancellationToken) ?? new();
            observations = observations.Concat(signals).DistinctBy(s => JsonSerializer.Serialize(s)).ToList();
            await WriteJsonAtomicallyAsync(path + ".observations", observations, cancellationToken);

            if (string.IsNullOrWhiteSpace(signalId))
            {
                File.Delete(path);
                return;
            }

            signals.RemoveAll(signal => signal.SignalId.Equals(signalId, StringComparison.OrdinalIgnoreCase));

            if (signals.Count == 0)
            {
                File.Delete(path);
            }
            else
            {
                await WriteJsonAtomicallyAsync(path, signals, cancellationToken);
            }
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(job.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = RunJobPath(job.JobId);
            if (File.Exists(path))
            {
                return false;
            }

            // Publish the payload before the descriptor. A crash may leave an orphan
            // payload, but readers can never observe an executable job without one.
            await WriteJsonAtomicallyAsync(
                RunJobPayloadPath(job.JobId),
                AgentRunJobPayloadDto.FromDomain(payload),
                cancellationToken);
            await WriteJsonAtomicallyAsync(path, job, cancellationToken);
            _logger.LogTrace(
                "Run job created. JobId={JobId}, SessionId={SessionId}, ThreadId={ThreadId}, Status={Status}",
                job.JobId,
                job.SessionId,
                job.ThreadId,
                job.Status);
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
            AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(
                RunJobPath(jobId),
                cancellationToken);

            if (job is not null && !string.Equals(job.JobId, jobId, StringComparison.Ordinal))
            {
                job = null;
            }

            _logger.LogTrace("Run job lookup completed. JobId={JobId}, Found={Found}", jobId, job is not null);
            return job;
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

        int take = Math.Min(query.Take, 1000);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<AgentRunJobDescriptor> jobs = new();
            foreach (string path in Directory.EnumerateFiles(RunJobsDirectory, "*.json"))
            {
                AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(path, cancellationToken);
                if (job is not null && MatchesQuery(job, query))
                {
                    jobs.Add(job);
                }
            }

            IReadOnlyList<AgentRunJobDescriptor> result = jobs
                .OrderByDescending(job => job.CreatedAtUtc)
                .ThenBy(job => job.JobId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            _logger.LogTrace(
                "Run job query completed. SessionId={SessionId}, ThreadId={ThreadId}, AgentId={AgentId}, Status={Status}, ReturnedCount={ReturnedCount}",
                query.SessionId,
                query.ThreadId,
                query.AgentId,
                query.Status,
                result.Count);

            return result;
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
            AgentRunJobPayloadDto? payload = await ReadJsonAsync<AgentRunJobPayloadDto>(
                RunJobPayloadPath(jobId),
                cancellationToken);

            if (payload is not null && !string.Equals(payload.JobId, jobId, StringComparison.Ordinal))
            {
                payload = null;
            }

            _logger.LogTrace("Run job payload lookup completed. JobId={JobId}, Found={Found}", jobId, payload is not null);
            return payload?.ToDomain();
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(jobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = RunJobPath(jobId);
            AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(path, cancellationToken);
            if (job is null ||
                !string.Equals(job.JobId, jobId, StringComparison.Ordinal) ||
                !CanAcquire(job, nowUtc))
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
            await WriteJsonAtomicallyAsync(path, acquired, cancellationToken);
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(lease.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = RunJobPath(lease.JobId);
            AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(path, cancellationToken);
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
            await WriteJsonAtomicallyAsync(path, renewed, cancellationToken);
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(lease.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string jobPath = RunJobPath(lease.JobId);
            AgentRunJobDescriptor? current = await ReadJsonAsync<AgentRunJobDescriptor>(jobPath, cancellationToken);
            if (current is null ||
                !HasSameJobIdentity(current, finalJob) ||
                !HasCurrentUnexpiredLease(current, lease, nowUtc))
            {
                return null;
            }

            string resultPath = RunJobResultPath(lease.JobId);
            AgentRunJobDescriptor published = NormalizeFinalJob(lease, finalJob);
            if (result is null)
            {
                File.Delete(resultPath);
            }
            else
            {
                await WriteJsonAtomicallyAsync(
                    resultPath,
                    PersistedJobResultDto.FromDomain(lease, result),
                    cancellationToken);
            }

            // The result envelope is intentionally written first. A crash before this
            // descriptor replacement leaves an unpublished envelope that GetResult hides.
            await WriteJsonAtomicallyAsync(jobPath, published, cancellationToken);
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(observedExpiredJob.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string jobPath = RunJobPath(observedExpiredJob.JobId);
            AgentRunJobDescriptor? current = await ReadJsonAsync<AgentRunJobDescriptor>(jobPath, cancellationToken);
            if (current is null ||
                !MatchesSnapshot(current, observedExpiredJob) ||
                !IsExecutable(current.Status) ||
                current.LeaseUntilUtc is null ||
                current.LeaseUntilUtc > nowUtc)
            {
                return null;
            }

            File.Delete(RunJobResultPath(current.JobId));
            await WriteJsonAtomicallyAsync(jobPath, recoveredJob, cancellationToken);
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(observedJob.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = RunJobPath(observedJob.JobId);
            AgentRunJobDescriptor? current = await ReadJsonAsync<AgentRunJobDescriptor>(path, cancellationToken);
            if (current is null ||
                !MatchesSnapshot(current, observedJob) ||
                !HasActiveControlLease(current, DateTimeOffset.UtcNow))
            {
                return null;
            }

            await WriteJsonAtomicallyAsync(path, requestedJob, cancellationToken);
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
            await using FileStream jobLock = await AcquireRunJobLockAsync(jobId, cancellationToken);
            AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(RunJobPath(jobId), cancellationToken);
            PersistedJobResultDto? persisted = await ReadJsonAsync<PersistedJobResultDto>(
                RunJobResultPath(jobId), cancellationToken);
            bool publish = job is not null &&
                string.Equals(job.JobId, jobId, StringComparison.Ordinal) &&
                persisted?.Lease is not null &&
                persisted.Result is not null &&
                IsPublished(job.Status) &&
                ResultMatches(job, persisted.Lease);

            _logger.LogTrace("Run job result lookup completed. JobId={JobId}, Found={Found}", jobId, publish);
            return publish ? persisted!.Result!.ToDomain() : null;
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
            await WriteJsonAsync(PlanPath(plan.PlanId), plan, cancellationToken);
            _logger.LogTrace("Agent plan saved. PlanId={PlanId}, ThreadId={ThreadId}", plan.PlanId, plan.ThreadId);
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
            return await ReadJsonAsync<AgentPlan>(PlanPath(planId), cancellationToken);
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
            List<AgentPlan> plans = new();
            foreach (string path in Directory.EnumerateFiles(PlansDirectory, "*.json"))
            {
                AgentPlan? plan = await ReadJsonAsync<AgentPlan>(path, cancellationToken);
                if (plan is not null && MatchesQuery(plan, query))
                {
                    plans.Add(plan);
                }
            }

            return plans
                .OrderByDescending(plan => plan.CreatedAtUtc)
                .ThenBy(plan => plan.PlanId, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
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
            await WriteJsonAtomicallyAsync(PlanCheckpointPath(checkpoint.CheckpointId), checkpoint, cancellationToken);
            await WriteCheckpointPointerAsync(
                LatestPlanCheckpointPath(checkpoint.PlanId),
                checkpoint.CheckpointId,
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
            string latestPath = LatestPlanCheckpointPath(planId);
            if (!File.Exists(latestPath))
            {
                return null;
            }

            string checkpointId = await ReadCheckpointPointerAsync(latestPath, cancellationToken);
            return string.IsNullOrWhiteSpace(checkpointId)
                ? null
                : await ReadJsonAsync<PlanCheckpoint>(PlanCheckpointPath(checkpointId.Trim()), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string SessionPath(string sessionId) =>
        Path.Combine(SessionsDirectory, $"{EscapeSegment(sessionId)}.json");

    private string ThreadDirectory(string threadId) =>
        Path.Combine(ThreadsDirectory, EscapeSegment(threadId));

    private string ThreadPath(string threadId) =>
        Path.Combine(ThreadDirectory(threadId), "thread.json");

    private string ThreadMessagesPath(string threadId) =>
        Path.Combine(ThreadDirectory(threadId), "messages.json");

    private string LatestCheckpointPath(string threadId) =>
        Path.Combine(ThreadDirectory(threadId), "latest-checkpoint.txt");

    private string CheckpointPath(string checkpointId) =>
        Path.Combine(CheckpointsDirectory, $"{EscapeSegment(checkpointId)}.json");

    private string ApprovalPath(string approvalId) =>
        Path.Combine(ApprovalsDirectory, $"{EscapeSegment(approvalId)}.json");

    private string ApprovalResolutionPath(string approvalId) =>
        Path.Combine(ApprovalResolutionsDirectory, $"{EscapeSegment(approvalId)}.json");

    private string ApprovalLockPath(string approvalId) =>
        Path.Combine(ApprovalLocksDirectory, $"{EscapeSegment(approvalId)}.lock");

    private string ToolExecutionPath(string recordId) =>
        Path.Combine(ToolExecutionsDirectory, $"{EscapeSegment(recordId)}.json");

    private string ToolExecutionStatePath(string executionId) =>
        Path.Combine(ToolExecutionStatesDirectory, $"{EscapeSegment(executionId)}.json");

    private string ToolExecutionStateLockPath =>
        Path.Combine(ToolExecutionStatesDirectory, ".state.lock");

    private string OrchestrationEventPath(OrchestrationEvent @event)
    {
        return Path.Combine(
            OrchestrationEventsDirectory,
            $"{@event.CreatedAtUtc.UtcTicks:D20}-{EscapeSegment(@event.SessionId)}-{EscapeSegment(@event.EventId)}.json");
    }

    private string ArtifactDirectory(string artifactId) =>
        Path.Combine(ArtifactsDirectory, EscapeSegment(artifactId));

    private string ArtifactMetadataPath(string artifactId) =>
        Path.Combine(ArtifactDirectory(artifactId), "metadata.json");

    private string ArtifactContentPath(string artifactId) =>
        Path.Combine(ArtifactDirectory(artifactId), "content.bin");

    private string RunControlPath(string threadId) =>
        Path.Combine(RunControlDirectory, $"{EscapeSegment(threadId)}.json");

    private string RunJobPath(string jobId) =>
        Path.Combine(RunJobsDirectory, $"{EscapeSegment(jobId)}.json");

    private string RunJobResultPath(string jobId) =>
        Path.Combine(RunJobResultsDirectory, $"{EscapeSegment(jobId)}.json");

    private string RunJobLockPath(string jobId) =>
        Path.Combine(RunJobLocksDirectory, $"{EscapeSegment(jobId)}.lock");

    private string RunJobPayloadPath(string jobId) =>
        Path.Combine(RunJobPayloadsDirectory, $"{EscapeSegment(jobId)}.json");

    private string PlanPath(string planId) =>
        Path.Combine(PlansDirectory, $"{EscapeSegment(planId)}.json");

    private string PlanCheckpointPath(string checkpointId) =>
        Path.Combine(PlanCheckpointsDirectory, $"{EscapeSegment(checkpointId)}.json");

    private string LatestPlanCheckpointPath(string planId) =>
        Path.Combine(PlansDirectory, $"{EscapeSegment(planId)}.latest-checkpoint.txt");

    private string MemoryAccessPath(MemoryAccessRecord record) =>
        Path.Combine(
            MemoryAccessDirectory,
            $"{record.CreatedAtUtc.UtcTicks:D20}-{EscapeSegment(record.Collection)}-{EscapeSegment(record.RecordId)}.json");

    private string ModelInvocationPath(ModelInvocationRecord record) =>
        Path.Combine(
            ModelInvocationsDirectory,
            $"{record.StartedAtUtc.UtcTicks:D20}-{EscapeSegment(record.ProviderName)}-{EscapeSegment(record.RecordId)}.json");

    private static string EscapeSegment(string value) => Uri.EscapeDataString(value);

    private static bool MatchesQuery(ToolExecutionRecord record, ToolExecutionAuditQuery query)
    {
        return Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.CapabilityId, query.CapabilityId) &&
               Matches(record.ToolId, query.ToolId) &&
               (query.Success is null || record.Success == query.Success) &&
               (query.FailureKind is null || record.FailureKind == query.FailureKind) &&
               Matches(record.Code, query.Code) &&
               (query.FromUtc is null || record.StartedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.StartedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(SessionDescriptor session, SessionQuery query)
    {
        return Matches(session.AgentId, query.AgentId) &&
               (query.FromUtc is null || session.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || session.CreatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(ConversationThread thread, ConversationThreadQuery query)
    {
        return Matches(thread.SessionId, query.SessionId) &&
               Matches(thread.AgentId, query.AgentId) &&
               (query.Status is null || thread.Status == query.Status) &&
               (query.FromUtc is null || thread.UpdatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || thread.UpdatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(AgentPlan plan, AgentPlanQuery query)
    {
        string? sessionId = plan.Metadata is not null &&
                            plan.Metadata.TryGetValue(OrchestrationEventMetadataKeys.SessionId, out string? value)
            ? value
            : null;

        return Matches(sessionId, query.SessionId) &&
               Matches(plan.ThreadId, query.ThreadId) &&
               Matches(plan.AgentId, query.AgentId) &&
               (query.FromUtc is null || plan.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || plan.CreatedAtUtc <= query.ToUtc);
    }

    private async Task<bool> MatchesApprovalQueryAsync(
        ApprovalRequest approval,
        ApprovalQuery query,
        CancellationToken cancellationToken)
    {
        if (!Matches(approval.Session.SessionId, query.SessionId) ||
            !Matches(approval.Thread.ThreadId, query.ThreadId) ||
            !Matches(approval.Thread.AgentId, query.AgentId) ||
            (query.SubjectKind is not null && approval.SubjectKind != query.SubjectKind) ||
            (query.FromUtc is not null && approval.CreatedAtUtc < query.FromUtc) ||
            (query.ToUtc is not null && approval.CreatedAtUtc > query.ToUtc))
        {
            return false;
        }

        if (query.State is null)
        {
            return true;
        }

        ApprovalDecisionStateDto? decisionState = await ReadApprovalDecisionStateAsync(
            ApprovalResolutionPath(approval.ApprovalId),
            cancellationToken);
        ApprovalState state = decisionState is null
            ? ApprovalState.Pending
            : ToApprovalState(decisionState.Resolution.Decision);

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

    private static bool MatchesQuery(OrchestrationEvent @event, OrchestrationEventQuery query)
    {
        return Matches(@event.SessionId, query.SessionId) &&
               Matches(GetThreadId(@event), query.ThreadId) &&
               (query.EventType is null || @event.EventType == query.EventType) &&
               (query.FromUtc is null || @event.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || @event.CreatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(AgentArtifact artifact, AgentArtifactQuery query)
    {
        return Matches(artifact.SessionId, query.SessionId) &&
               Matches(artifact.ThreadId, query.ThreadId) &&
               Matches(artifact.AgentId, query.AgentId) &&
               Matches(artifact.Kind, query.Kind) &&
               Matches(artifact.SourceToolId, query.SourceToolId) &&
               (query.FromUtc is null || artifact.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || artifact.CreatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(AgentRunJobDescriptor job, AgentRunJobQuery query)
    {
        return Matches(job.SessionId, query.SessionId) &&
               Matches(job.ThreadId, query.ThreadId) &&
               Matches(job.AgentId, query.AgentId) &&
               (query.Status is null || job.Status == query.Status) &&
               (query.FromUtc is null || job.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || job.CreatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(MemoryAccessRecord record, MemoryAccessAuditQuery query)
    {
        return Matches(record.Collection, query.Collection) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               (query.AccessKind is null || record.AccessKind == query.AccessKind) &&
               (query.IsAllowed is null || record.IsAllowed == query.IsAllowed) &&
               (query.FromUtc is null || record.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.CreatedAtUtc <= query.ToUtc);
    }

    private static bool MatchesQuery(ModelInvocationRecord record, ModelInvocationAuditQuery query)
    {
        return Matches(record.SessionId, query.SessionId) &&
               Matches(record.ThreadId, query.ThreadId) &&
               Matches(record.AgentId, query.AgentId) &&
               Matches(record.ProviderName, query.ProviderName) &&
               Matches(record.ModelName, query.ModelName) &&
               (query.Kind is null || record.Kind == query.Kind) &&
               (query.Success is null || record.Success == query.Success) &&
               (query.FromUtc is null || record.StartedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || record.StartedAtUtc <= query.ToUtc);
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
            or AgentRunJobStatus.WaitingForExternalInput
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
                payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is null &&
                payload.RunRequest.SessionId == job.SessionId &&
                payload.RunRequest.ThreadId == job.ThreadId,
            AgentRunJobKind.ResumeApproval => payload.ApprovalResumeRequest is not null &&
                payload.RunRequest is null && payload.ExternalInputResumeRequest is null &&
                payload.ApprovalResumeRequest.SessionId == job.SessionId &&
                payload.ApprovalResumeRequest.ThreadId == job.ThreadId,
            AgentRunJobKind.ResumeExternalInput => payload.ExternalInputResumeRequest is not null &&
                payload.RunRequest is null && payload.ApprovalResumeRequest is null &&
                payload.ExternalInputResumeRequest.SessionId == job.SessionId &&
                payload.ExternalInputResumeRequest.ThreadId == job.ThreadId,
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

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<ApprovalDecisionStateDto?> ReadApprovalDecisionStateAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            ApprovalDecisionStateDto? state = await ReadJsonAsync<ApprovalDecisionStateDto>(
                path,
                cancellationToken);
            if (state?.Resolution is not null)
            {
                return state;
            }
        }
        catch (JsonException)
        {
        }

        ApprovalResolutionDto? legacyResolution = await ReadJsonAsync<ApprovalResolutionDto>(
            path,
            cancellationToken);
        return legacyResolution is null
            ? null
            : new ApprovalDecisionStateDto(legacyResolution, null);
    }

    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            await using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            T? value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            if (typeof(T) == typeof(List<MessageDto>) && value is null)
                throw new InvalidDataException("Stored conversation history contains JSON null. Preserve the file for recovery.");
            if (value is AgentExecutionSnapshot inputSnapshot &&
                (inputSnapshot.ManagedExternalInputs is not null ||
                 inputSnapshot.StartPayload?.Payload.RunRequest?.Options?.ManagedExternalInput is not null ||
                 inputSnapshot.Start?.Schema.EndsWith(ManagedExternalInputRules.SchemaSuffix, StringComparison.Ordinal) == true ||
                 inputSnapshot.Continuations.Any(c => c.Intent == ExecutionContinuationIntent.ExternalInputContinuation)) &&
                !ManagedExternalInputRules.ValidateState(inputSnapshot))
                throw new InvalidDataException("Execution external input contains invalid durable state.");
            if (value is AgentExecutionSnapshot snapshot &&
                (snapshot.IterationBudget?.Policy.VerificationFeedbackPolicy is not null ||
                 snapshot.Start?.Schema is ExecutionVerificationFeedbackRules.StartSchema or ExecutionIterationBudgetRules.AdviceStartSchema ||
                 snapshot.StartPayload?.Payload.RunRequest?.Options?.ExecutionIterationBudget?.VerificationFeedbackPolicy is not null ||
                 snapshot.Continuations.Any(c => c.Schema is ExecutionVerificationFeedbackRules.ContinuationSchema or ExecutionIterationBudgetRules.AdviceContinuationSchema ||
                     c.Intent == ExecutionContinuationIntent.VerificationFeedback)) &&
                !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot))
                throw new InvalidDataException("Execution verification feedback contains invalid durable state.");
            return value;
        }
        catch (FileNotFoundException)
        {
            return default;
        }
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using FileStream stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
    }

    private async Task<FileStream> AcquireRunJobLockAsync(string jobId, CancellationToken cancellationToken)
    {
        return await AcquireExclusiveFileLockAsync(RunJobLockPath(jobId), cancellationToken);
    }

    private async Task<FileStream> AcquireApprovalLockAsync(
        string approvalId,
        CancellationToken cancellationToken)
    {
        return await AcquireExclusiveFileLockAsync(ApprovalLockPath(approvalId), cancellationToken);
    }

    private async Task<FileStream> AcquireToolExecutionStateLockAsync(CancellationToken cancellationToken)
    {
        return await AcquireExclusiveFileLockAsync(ToolExecutionStateLockPath, cancellationToken);
    }

    private static async Task<FileStream> AcquireExclusiveFileLockAsync(
        string path,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException exception) when (IsFileLockContention(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
            }
        }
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

        string? sourceRunId = approval.Checkpoint.Metadata is not null &&
                              approval.Checkpoint.Metadata.TryGetValue(
                                  OrchestrationEventMetadataKeys.RunId,
                                  out string? runId)
            ? runId
            : null;
        return SameExact(approval.ApprovalId, claim.ApprovalId) &&
               SameExact(approval.Session.SessionId, claim.SessionId) &&
               SameExact(approval.Thread.ThreadId, claim.ThreadId) &&
               SameExact(approval.Thread.AgentId, claim.AgentId) &&
               SameExact(approval.Checkpoint.CheckpointId, claim.CheckpointId) &&
               SameExact(sourceRunId, claim.SourceRunId) &&
               SameExact(approval.ToolCall?.CallId, claim.ToolCallId);
    }

    private static bool HasContinuationProtocol(ApprovalResolution resolution) =>
        resolution.Metadata is not null &&
        resolution.Metadata.TryGetValue(ApprovalMetadataKeys.ContinuationProtocol, out string? protocol) &&
        string.Equals(protocol, ApprovalContinuationProtocols.DecisionClaimV1, StringComparison.Ordinal);

    private static bool HasSameApprovalSnapshot(ApprovalRequest left, ApprovalRequest right) =>
        string.Equals(
            JsonSerializer.Serialize(left, JsonOptions),
            JsonSerializer.Serialize(right, JsonOptions),
            StringComparison.Ordinal);

    private static bool HasExecutablePayload(ApprovalRequest approval) =>
        approval.ToolDefinition is not null || approval.ToolCall is not null;

    private static string? ReadSourceRunId(ApprovalRequest approval) =>
        approval.Checkpoint.Metadata is not null &&
        approval.Checkpoint.Metadata.TryGetValue(OrchestrationEventMetadataKeys.RunId, out string? runId)
            ? runId
            : null;

    private static bool SameExact(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool IsFileLockContention(IOException exception)
    {
        int nativeError = exception.HResult & 0xFFFF;
        return nativeError is 32 or 33;
    }

    private static Task WriteJsonAtomicallyAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken) =>
        PublishFileAsync(path, stream => JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken),
            cancellationToken);

    private static Task WriteCheckpointPointerAsync(string path, string checkpointId, CancellationToken cancellationToken) =>
        PublishFileAsync(path, stream => stream.WriteAsync(Encoding.UTF8.GetBytes(checkpointId), cancellationToken).AsTask(),
            cancellationToken);

    private static async Task<string> ReadCheckpointPointerAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static async Task PublishFileAsync(
        string path, Func<FileStream, Task> write, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream stream = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await write(stream);
                await stream.FlushAsync(cancellationToken);
            }

            try { File.Move(temporaryPath, path, overwrite: true); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && File.Exists(path) &&
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) == 0)
            {
                // Windows MoveFileEx can reject an existing open destination even when
                // every reader shares Delete. ReplaceFile honors that sharing contract.
                // The original target must still exist. Never delete it to force a swap.
                File.Replace(temporaryPath, path, null);
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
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
            return new ToolCallDto(
                call.CallId,
                call.ToolId,
                call.ArgumentsJson,
                call.Reasoning);
        }

        public ToolCall ToDomain()
        {
            return new ToolCall(
                CallId,
                ToolId,
                ArgumentsJson,
                Reasoning);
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
            return new ArtifactRef(
                ArtifactId,
                Uri,
                Kind,
                DisplayName,
                MimeType,
                SizeBytes);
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

    private sealed record ApprovalDecisionStateDto(
        ApprovalResolutionDto Resolution,
        ApprovalContinuation? Continuation);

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

        // Read projection only. Managed request consumption remains in the Execution aggregate.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExternalInputRequest? PendingExternalInput { get; init; }

        public static AgentRunResultDto FromDomain(AgentRunResult result)
        {
            return new AgentRunResultDto(
                result.Session,
                result.Thread,
                result.AssistantMessage is null ? null : MessageDto.FromDomain(result.AssistantMessage),
                result.ToolResults.ToList(),
                result.PendingApproval,
                result.Checkpoint,
                result.IsCompleted) { GoalContinuity = result.GoalContinuity, PendingExternalInput = result.PendingExternalInput };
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
                IsCompleted) { GoalContinuity = GoalContinuity, PendingExternalInput = PendingExternalInput };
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
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ManagedExternalInputResumeRequest? ExternalInputResumeRequest { get; init; }

        public static AgentRunJobPayloadDto FromDomain(AgentRunJobPayload payload)
        {
            return new AgentRunJobPayloadDto(
                payload.JobId,
                payload.Kind,
                payload.Agent,
                payload.RunRequest is null ? null : AgentRunRequestDto.FromDomain(payload.RunRequest),
                payload.ApprovalResumeRequest is null ? null : ApprovalResumeRequestDto.FromDomain(payload.ApprovalResumeRequest),
                payload.Metadata) { VerificationFeedbackRef = payload.VerificationFeedbackRef, ExternalInputResumeRequest = payload.ExternalInputResumeRequest };
        }

        public AgentRunJobPayload ToDomain()
        {
            return new AgentRunJobPayload(
                JobId,
                Kind,
                Agent,
                RunRequest?.ToDomain(),
                ApprovalResumeRequest?.ToDomain(),
                Metadata) { VerificationFeedbackRef = VerificationFeedbackRef, ExternalInputResumeRequest = ExternalInputResumeRequest };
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
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionVerificationFeedbackRef? VerificationFeedbackRef { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionVerificationFeedbackPolicy? VerificationFeedbackPolicy { get; init; }

        public static ApprovalResumeRequestDto FromDomain(ApprovalResumeRequest request)
        {
            return new ApprovalResumeRequestDto(
                request.SessionId,
                request.ThreadId,
                request.ApprovalId,
                request.Decision,
                request.Comment,
                request.UserMessage is null ? null : MessageDto.FromDomain(request.UserMessage),
                request.ExecutionAdmission)
            {
                VerificationFeedbackRef = request.VerificationFeedbackRef,
                VerificationFeedbackPolicy = request.VerificationFeedbackPolicy
            };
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
                ExecutionAdmission = ExecutionAdmission,
                VerificationFeedbackRef = VerificationFeedbackRef,
                VerificationFeedbackPolicy = VerificationFeedbackPolicy
            };
        }
    }
}
