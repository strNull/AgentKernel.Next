using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Infrastructure.Sqlite;

public sealed partial class SqliteAgentStore : IAgentExecutionIterationBudgetStore
{
    private readonly string _memoryBudgetIdentity = "sqlite-memory:" + Guid.NewGuid().ToString("N");

    public ExecutionBudgetStoreDescriptor BudgetStoreDescriptor
    {
        get
        {
            string path = new SqliteConnectionStringBuilder(_connectionString).DataSource;
            string identity = path.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                ? _memoryBudgetIdentity
                : "sqlite:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)));
            return new(identity, ExecutionIterationBudgetRules.StoreProtocol);
        }
    }

    public async Task<ExecutionBudgetExecutionPage> ListOptedInExecutionsAsync(
        ExecutionBudgetExecutionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        AgentExecutionStoreRules.ValidateScope(query.Scope);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Take, 1000);
        if (query.AfterExecutionId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(query.AfterExecutionId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            connection.CreateCollation("budget_ordinal", StringComparer.Ordinal.Compare);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT execution_id, json FROM agent_executions
                WHERE session_id = $session_id AND agent_id = $agent_id
                  AND ($after IS NULL OR execution_id COLLATE budget_ordinal > $after)
                ORDER BY execution_id COLLATE budget_ordinal LIMIT $take
                """;
            Add(command, "$session_id", query.Scope.SessionId);
            Add(command, "$agent_id", query.Scope.AgentId);
            Add(command, "$after", query.AfterExecutionId);
            Add(command, "$take", query.Take + 1);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            List<string> optedIn = new();
            int scanned = 0;
            string? lastScanned = null;
            bool hasMore = false;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (scanned++ == query.Take) { hasMore = true; break; }
                string id = reader.GetString(0);
                AgentExecutionSnapshot? snapshot = JsonSerializer.Deserialize<AgentExecutionSnapshot>(
                    reader.GetString(1), JsonOptions);
                if (snapshot is null || snapshot.Scope != query.Scope ||
                    snapshot.Record?.AgentExecutionId != id ||
                    !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot))
                    throw new InvalidDataException("Execution budget discovery found invalid durable state.");
                lastScanned = id;
                if (snapshot.IterationBudget is not null) optedIn.Add(id);
            }
            return new(optedIn, hasMore ? lastScanned : null);
        }
        finally { _gate.Release(); }
    }
}
