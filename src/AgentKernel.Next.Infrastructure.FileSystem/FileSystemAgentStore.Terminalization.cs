using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionTerminalizationStore
{
    // Test-only fault/barrier seam. No Host can replace the authority validator.
    internal Func<string, Task>? TerminalizationStageObserver { get; set; }

    public async Task<AgentExecutionTerminalizationResult> TryTerminalizeAsync(
        AgentExecutionTerminalizationRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionTerminalizationResult? invalid = ExecutionTerminalizationValidator.ValidateIdentity(request);
        if (invalid is not null) return invalid;

        bool commitAttempted = false;
        try
        {
            // Preserve original lock order; acquire the shared root guard last, so waiting
            // for an unrelated operation on this instance never holds up all root writers.
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                    AgentExecutionLockPath, cancellationToken);
                await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
                // Only direct reads follow: no public _gate re-entry or other entity locks.
                TerminalizationReadBudget readBudget = new();
                string path = AgentExecutionPath(request.AgentExecutionId);
                AgentExecutionSnapshot? current = await ReadTerminalizationJsonAsync<AgentExecutionSnapshot>(
                    path, readBudget, cancellationToken);
                if (current is null && File.Exists(path)) throw new InvalidDataException();
                if (current is null || current.Scope != request.Scope ||
                    current.Record.AgentExecutionId != request.AgentExecutionId)
                    return new(AgentExecutionTerminalizationDisposition.NotFound, []);

                // A durable exact retry must not depend on the continued availability of
                // readers used to prove the original commit. Changed payloads still conflict.
                AgentExecutionTerminalizationResult? existing =
                    ExecutionTerminalizationValidator.EvaluateExisting(current, request);
                if (existing is not null) return existing;

                ExecutionTerminalizationAuthorityView authorities =
                    await ReadTerminalizationAuthoritiesAsync(current, readBudget, cancellationToken);
                await ObserveTerminalizationStageAsync("AuthoritiesRead");
                AgentExecutionTerminalizationResult result =
                    await ExecutionTerminalizationValidator.EvaluateAsync(current, request, authorities, cancellationToken);
                if (result.Disposition != AgentExecutionTerminalizationDisposition.Committed) return result;

                TerminalizationReadBudget.CheckWritableSnapshot(result.Snapshot!);
                await ObserveTerminalizationStageAsync("BeforeCommit");
                cancellationToken.ThrowIfCancellationRequested();
                commitAttempted = true;
                // Receipt, lifecycle and version share the original aggregate's atomic
                // replacement. No Job, Approval, Tool or checkpoint authority is rewritten.
                await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
                await ObserveTerminalizationStageAsync("Committed");
                return result;
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException)
        {
            // Cancellation (including a lost acknowledgement after replacement) is not
            // evidence of rollback. Diagnose/retry the immutable original request.
            throw;
        }
        catch (Exception)
        {
            // Never publish paths, arguments, Tool output or deserialization exceptions.
            return new(AgentExecutionTerminalizationDisposition.Unknown,
                [commitAttempted ? "terminalization.commit_outcome_unknown" : "terminalization.authority_unavailable"]);
        }
    }

    private Task ObserveTerminalizationStageAsync(string stage) =>
        TerminalizationStageObserver?.Invoke(stage) ?? Task.CompletedTask;

    private async Task<ExecutionTerminalizationAuthorityView> ReadTerminalizationAuthoritiesAsync(
        AgentExecutionSnapshot current, TerminalizationReadBudget readBudget, CancellationToken cancellationToken)
    {
        AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
            current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
        references = ExecutionBoundaryRules.Union(references,
            current.AcceptedExitReceipt?.AuthoritySeal.References ?? AgentExecutionReferences.Empty);

        List<AgentRunJobDescriptor> jobs = [];
        Dictionary<string, AgentRunResult?> results = new(StringComparer.Ordinal);
        foreach (string path in EnumerateTerminalizationAuthorityPaths(RunJobsDirectory))
        {
            AgentRunJobDescriptor job = await ReadRequiredTerminalizationAuthorityAsync<AgentRunJobDescriptor>(
                path, readBudget, cancellationToken);
            EnsureTerminalizationIdentityPath(path, job.JobId, RunJobPath);
            if (!references.JobIds.Contains(job.JobId, StringComparer.Ordinal) &&
                !IsTerminalizationThread(current, job.SessionId, job.ThreadId)) continue;

            jobs.Add(job);
            EnsureTerminalizationCapacity(jobs.Count);
            PersistedJobResultDto? persisted = await ReadTerminalizationJsonAsync<PersistedJobResultDto>(
                RunJobResultPath(job.JobId), readBudget, cancellationToken);
            if (persisted is null)
            {
                if (File.Exists(RunJobResultPath(job.JobId))) throw new InvalidDataException();
                results.Add(job.JobId, null);
                continue;
            }
            if (persisted.Lease is null || persisted.Result is null ||
                !IsPublished(job.Status) || !ResultMatches(job, persisted.Lease))
                throw new InvalidDataException();
            AgentRunResult result = persisted.Result.ToDomain();
            if (result.Session.SessionId != job.SessionId || result.Session.AgentId != job.AgentId ||
                result.Thread.ThreadId != job.ThreadId || result.Thread.SessionId != job.SessionId ||
                result.Thread.AgentId != job.AgentId)
                throw new InvalidDataException();
            results.Add(job.JobId, result);
        }

        // Read requests and their original decision/continuation records, not a derived
        // status projection. Orphan decisions cannot be silently treated as no approval.
        Dictionary<string, ApprovalRequest> allApprovals = new(StringComparer.Ordinal);
        foreach (string path in EnumerateTerminalizationAuthorityPaths(ApprovalsDirectory))
        {
            ApprovalRequest approval = await ReadRequiredTerminalizationAuthorityAsync<ApprovalRequest>(
                path, readBudget, cancellationToken);
            EnsureTerminalizationIdentityPath(path, approval.ApprovalId, ApprovalPath);
            allApprovals.Add(approval.ApprovalId, approval);
        }
        Dictionary<string, ApprovalDecisionStateDto> decisions = new(StringComparer.Ordinal);
        foreach (string path in EnumerateTerminalizationAuthorityPaths(ApprovalResolutionsDirectory))
        {
            // The existing compatibility reader may deserialize the same file again
            // as a legacy resolution. Reserve both reads before invoking it.
            readBudget.Check(path, maximumReads: 2);
            ApprovalDecisionStateDto decision = await ReadApprovalDecisionStateAsync(path, cancellationToken)
                ?? throw new InvalidDataException();
            if (decision.Resolution is null) throw new InvalidDataException();
            string id = decision.Resolution.ApprovalId;
            EnsureTerminalizationIdentityPath(path, id, ApprovalResolutionPath);
            if (!allApprovals.ContainsKey(id)) throw new InvalidDataException();
            decisions.Add(id, decision);
        }

        List<ExecutionTerminalizationApprovalAuthority> approvals = [];
        foreach (ApprovalRequest approval in allApprovals.Values)
        {
            if (!references.ApprovalIds.Contains(approval.ApprovalId, StringComparer.Ordinal) &&
                !IsTerminalizationThread(current, approval.Session.SessionId, approval.Thread.ThreadId)) continue;
            decisions.TryGetValue(approval.ApprovalId, out ApprovalDecisionStateDto? decision);
            approvals.Add(new(approval, decision?.Resolution.ToDomain(), decision?.Continuation));
            EnsureTerminalizationCapacity(approvals.Count);
        }

        List<ToolExecutionState> tools = [];
        foreach (string path in EnumerateTerminalizationAuthorityPaths(ToolExecutionStatesDirectory))
        {
            ToolExecutionState tool = await ReadRequiredTerminalizationAuthorityAsync<ToolExecutionState>(
                path, readBudget, cancellationToken);
            EnsureTerminalizationIdentityPath(path, tool.ExecutionId, ToolExecutionStatePath);
            if (!references.ToolExecutionIds.Contains(tool.ExecutionId, StringComparer.Ordinal) &&
                !IsTerminalizationThread(current, tool.Preparation.SessionId, tool.Preparation.ThreadId)) continue;
            tools.Add(tool);
            EnsureTerminalizationCapacity(tools.Count);
        }

        WorkflowCheckpoint? checkpoint = null;
        if (current.AcceptedExitReceipt?.CheckpointBinding is { } binding)
        {
            string path = CheckpointPath(binding.CheckpointId);
            checkpoint = await ReadTerminalizationJsonAsync<WorkflowCheckpoint>(path, readBudget, cancellationToken);
            if (checkpoint is not null)
                EnsureTerminalizationIdentityPath(path, checkpoint.CheckpointId, CheckpointPath);
        }
        return new(checkpoint, jobs, results, approvals, tools);
    }

    private static bool IsTerminalizationThread(AgentExecutionSnapshot current, string sessionId, string? threadId) =>
        sessionId == current.Scope.SessionId && threadId == current.Record.PrimaryThreadId;

    private static async Task<T> ReadRequiredTerminalizationAuthorityAsync<T>(string path,
        TerminalizationReadBudget readBudget, CancellationToken cancellationToken) where T : class =>
        await ReadTerminalizationJsonAsync<T>(path, readBudget, cancellationToken) ?? throw new InvalidDataException();

    private static Task<T?> ReadTerminalizationJsonAsync<T>(string path,
        TerminalizationReadBudget readBudget, CancellationToken cancellationToken)
    {
        readBudget.Check(path);
        return ReadJsonAsync<T>(path, cancellationToken);
    }

    private sealed class TerminalizationReadBudget
    {
        // Cooperative same-root writers are excluded by the closure guard during
        // length-check/read. These are conservative data limits, not an OS I/O deadline.
        private const long MaximumFileBytes = 1024 * 1024;
        private const long MaximumTotalBytes = 16 * 1024 * 1024;
        private long _reservedBytes;

        internal void Check(string path, int maximumReads = 1)
        {
            FileInfo file = new(path);
            if (!file.Exists) return;
            long length = file.Length;
            long reserved = checked(length * maximumReads);
            if (length > MaximumFileBytes || reserved > MaximumTotalBytes - _reservedBytes)
                throw new InvalidDataException();
            _reservedBytes += reserved;
        }

        internal static void CheckWritableSnapshot(AgentExecutionSnapshot snapshot)
        {
            // Match the actual writer's options, including indentation, so the new
            // receipt cannot produce a record this capability cannot read on retry.
            if (JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions).LongLength > MaximumFileBytes)
                throw new InvalidDataException();
        }
    }

    private static void EnsureTerminalizationIdentityPath(string path, string id, Func<string, string> expectedPath)
    {
        if (string.IsNullOrWhiteSpace(id) || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedPath(id)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private static void EnsureTerminalizationCapacity(int count)
    {
        // Reaching the shared bounded-reader ceiling is not evidence of completeness.
        if (count >= ExecutionTerminalizationValidator.QueryLimit) throw new InvalidDataException();
    }

    private static IEnumerable<string> EnumerateTerminalizationAuthorityPaths(string directory)
    {
        // There is no trustworthy scoped index in this backend. Bound physical reads,
        // including other scopes, rather than hold the shared writer guard indefinitely.
        // A large root fails closed; it never truncates discovery into an empty proof.
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            EnsureTerminalizationCapacity(++count);
            yield return path;
        }
    }
}
