using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionAbandonStore
{
    public async Task<AgentExecutionAbandonResult> TryAbandonAsync(AgentExecutionAbandonRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionAbandonRules.Validate(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            string executionPath = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(executionPath, cancellationToken);
            if (current is null || current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId)
                return new(AgentExecutionAbandonDisposition.NotFound, []);
            // A durable request retry is independent of subsequently unavailable Job storage.
            if (current.Abandon is not null) return AgentExecutionAbandonRules.Apply(current, request, []);
            AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
                current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
            string[] paths = Directory.GetFiles(RunJobsDirectory, "*.json").Order(StringComparer.Ordinal).ToArray();
            List<AgentRunJobDescriptor> candidates = [];
            foreach (string path in paths)
            {
                AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(path, cancellationToken);
                if (job is null || string.IsNullOrWhiteSpace(job.JobId) ||
                    !string.Equals(Path.GetFullPath(path), Path.GetFullPath(RunJobPath(job.JobId)), StringComparison.OrdinalIgnoreCase))
                    return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.job_unavailable"], current);
                if (references.JobIds.Contains(job.JobId, StringComparer.Ordinal) ||
                    job.SessionId == current.Scope.SessionId && job.AgentId == current.Scope.AgentId &&
                    job.ThreadId == current.Record.PrimaryThreadId) candidates.Add(job);
            }
            List<FileStream> locks = [];
            try
            {
                // Match existing managed-boundary lock order: Execution, then canonical Job locks.
                foreach (AgentRunJobDescriptor job in candidates.OrderBy(j => RunJobLockPath(j.JobId), StringComparer.Ordinal))
                    locks.Add(await AcquireRunJobLockAsync(job.JobId, cancellationToken));
                // Discovery precedes the guard solely to acquire the original Job locks.
                // Re-read all candidates and verify the complete path set under the guard.
                await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
                List<AgentRunJobDescriptor> jobs = [];
                foreach (AgentRunJobDescriptor candidate in candidates)
                {
                    AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(RunJobPath(candidate.JobId), cancellationToken);
                    if (job is null || job.JobId != candidate.JobId)
                        return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.job_unavailable"], current);
                    jobs.Add(job);
                }
                if (!paths.SequenceEqual(Directory.GetFiles(RunJobsDirectory, "*.json").Order(StringComparer.Ordinal)))
                    return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.job_set_changed"], current);
                AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(current, request, jobs);
                if (result.Disposition == AgentExecutionAbandonDisposition.Abandoned)
                    await WriteJsonAtomicallyAsync(executionPath, result.Snapshot!, cancellationToken);
                return result;
            }
            finally
            {
                for (int i = locks.Count - 1; i >= 0; i--) await locks[i].DisposeAsync();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Do not leak storage paths or deserialize failures into public diagnostics.
            return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.authority_unavailable"]);
        }
        finally { _gate.Release(); }
    }
}
