using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore : IAgentExecutionAbandonStore
{
    public async Task<AgentExecutionAbandonResult> TryAbandonAsync(AgentExecutionAbandonRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentExecutionAbandonRules.Validate(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            // The original Job and Execution rows share this immediate write transaction.
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AgentExecutionSnapshot? current = await ReadExecutionAsync(connection, transaction,
                request.AgentExecutionId, request.Scope, cancellationToken);
            if (current is null) return new(AgentExecutionAbandonDisposition.NotFound, []);
            if (current.Abandon is not null) return AgentExecutionAbandonRules.Apply(current, request, []);
            AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
                current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
            List<AgentRunJobDescriptor> jobs = [];
            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT job_id, json FROM run_jobs";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    AgentRunJobDescriptor? job = JsonSerializer.Deserialize<AgentRunJobDescriptor>(reader.GetString(1), JsonOptions);
                    if (job is null || job.JobId != reader.GetString(0))
                        return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.job_unavailable"], current);
                    if (references.JobIds.Contains(job.JobId, StringComparer.Ordinal) ||
                        job.SessionId == current.Scope.SessionId && job.AgentId == current.Scope.AgentId &&
                        job.ThreadId == current.Record.PrimaryThreadId) jobs.Add(job);
                }
            }
            AgentExecutionAbandonResult result = AgentExecutionAbandonRules.Apply(current, request, jobs);
            if (result.Disposition != AgentExecutionAbandonDisposition.Abandoned) return result;
            if (await PersistAdmissionCasAsync(connection, transaction, result.Snapshot!, current.Record.Version, cancellationToken) != 1)
                return new(AgentExecutionAbandonDisposition.Conflict, ["abandon.version_conflict"]);
            // Admission CAS normally changes only nonterminal states; terminalize its index
            // in the same transaction so thread discovery agrees with aggregate JSON.
            await ExecuteAsync(connection,
                "UPDATE agent_executions SET is_terminal = 1 WHERE execution_id = $id AND version = $version",
                command =>
                {
                    command.Transaction = transaction;
                    Add(command, "$id", request.AgentExecutionId);
                    Add(command, "$version", result.Snapshot!.Record.Version);
                }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.authority_unavailable"]);
        }
        finally { _gate.Release(); }
    }
}
