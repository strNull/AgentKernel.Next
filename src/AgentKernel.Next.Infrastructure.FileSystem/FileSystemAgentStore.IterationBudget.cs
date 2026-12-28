using System.Security.Cryptography;
using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionIterationBudgetStore
{
    public ExecutionBudgetStoreDescriptor BudgetStoreDescriptor
    {
        get
        {
            string path = Path.TrimEndingDirectorySeparator(_rootDirectory);
            if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
            return new("filesystem:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))),
                ExecutionIterationBudgetRules.StoreProtocol);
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
            // Use the same cross-process lock as Start/Continuation aggregate CAS.
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(
                AgentExecutionLockPath, cancellationToken);
            List<(string Id, string Path)> candidates = new();
            foreach (string path in Directory.EnumerateFiles(AgentExecutionsDirectory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Read only identity/scope first: other scopes do not contribute budget state.
                BudgetDiscoveryHeader? header = await ReadJsonAsync<BudgetDiscoveryHeader>(path, cancellationToken);
                if (header?.Scope is null || string.IsNullOrWhiteSpace(header.Record?.AgentExecutionId))
                    throw new InvalidDataException("Execution budget discovery found invalid durable identity.");
                if (header.Scope != query.Scope) continue;
                string id = header.Record.AgentExecutionId;
                if (!StringComparer.Ordinal.Equals(path, AgentExecutionPath(id)))
                    throw new InvalidDataException("Execution budget discovery found an inconsistent durable identity.");
                if (query.AfterExecutionId is null || StringComparer.Ordinal.Compare(id, query.AfterExecutionId) > 0)
                    candidates.Add((id, path));
            }
            (string Id, string Path)[] page = candidates.OrderBy(item => item.Id, StringComparer.Ordinal)
                .Take(query.Take + 1).ToArray();
            List<string> optedIn = new();
            foreach ((string id, string path) in page.Take(query.Take))
            {
                AgentExecutionSnapshot? snapshot = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
                if (snapshot is null || snapshot.Scope != query.Scope || snapshot.Record?.AgentExecutionId != id ||
                    !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot))
                    throw new InvalidDataException("Execution budget discovery found invalid durable state.");
                if (snapshot.IterationBudget is not null) optedIn.Add(id);
            }
            return new(optedIn, page.Length > query.Take ? page[query.Take - 1].Id : null);
        }
        finally { _gate.Release(); }
    }

    private sealed record BudgetDiscoveryHeader(BudgetDiscoveryIdentity Record, AgentExecutionScope Scope);
    private sealed record BudgetDiscoveryIdentity(string AgentExecutionId);
}
