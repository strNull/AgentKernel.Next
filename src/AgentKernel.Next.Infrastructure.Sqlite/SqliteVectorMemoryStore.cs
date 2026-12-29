using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Infrastructure.Sqlite;

/// <summary>
/// SQLite-backed vector memory store for embedded hosts.
/// </summary>
public sealed class SqliteVectorMemoryStore : IVectorMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<SqliteVectorMemoryStore> _logger;

    public SqliteVectorMemoryStore(
        string databasePath,
        ILogger<SqliteVectorMemoryStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("SQLite database path cannot be empty.", nameof(databasePath));
        }

        _logger = logger ?? NullLogger<SqliteVectorMemoryStore>.Instance;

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
            Pooling = false
        }.ToString();

        EnsureSchema();
    }

    public async Task UpsertAsync(
        MemoryDocument document,
        IReadOnlyList<float> embedding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(embedding);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(
                connection,
                """
                INSERT INTO vector_memory_documents (collection, document_id, json, embedding_json)
                VALUES ($collection, $document_id, $json, $embedding_json)
                ON CONFLICT(collection, document_id) DO UPDATE SET
                    json = excluded.json,
                    embedding_json = excluded.embedding_json
                """,
                command =>
                {
                    Add(command, "$collection", document.Collection);
                    Add(command, "$document_id", document.DocumentId);
                    Add(command, "$json", ToJson(document));
                    Add(command, "$embedding_json", ToJson(embedding.ToArray()));
                },
                cancellationToken);
            _logger.LogDebug(
                "SQLite vector memory document upserted. Collection={Collection}, DocumentId={DocumentId}",
                document.Collection,
                document.DocumentId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MemoryDocument?> GetAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) || string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            return await ReadSingleJsonAsync<MemoryDocument>(
                connection,
                """
                SELECT json FROM vector_memory_documents
                WHERE collection = $collection AND document_id = $document_id
                """,
                command =>
                {
                    Add(command, "$collection", collection);
                    Add(command, "$document_id", documentId);
                },
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryDocument>> QueryAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Array.Empty<MemoryDocument>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            List<string> filters = new();
            if (!string.IsNullOrWhiteSpace(query.Collection))
            {
                filters.Add("collection = $collection");
            }

            if (!string.IsNullOrWhiteSpace(query.DocumentIdPrefix))
            {
                filters.Add("document_id LIKE $document_id_prefix ESCAPE '\\'");
            }

            IReadOnlyList<MemoryDocument> candidates = await ReadManyJsonAsync<MemoryDocument>(
                connection,
                $"""
                SELECT json FROM vector_memory_documents
                {BuildWhere(filters)}
                ORDER BY collection ASC, document_id ASC
                LIMIT $limit
                """,
                command =>
                {
                    AddOptional(command, "$collection", query.Collection);
                    if (!string.IsNullOrWhiteSpace(query.DocumentIdPrefix))
                    {
                        Add(command, "$document_id_prefix", EscapeLike(query.DocumentIdPrefix) + "%");
                    }

                    Add(command, "$limit", Math.Min(Math.Max(query.Skip, 0) + Math.Min(query.Take, 1000), 2000));
                },
                cancellationToken);

            return candidates
                .Where(document => MatchesMetadata(document, query.Metadata))
                .Skip(Math.Max(query.Skip, 0))
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        VectorMemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Embedding);
        if (request.TopK <= 0 ||
            string.IsNullOrWhiteSpace(request.Collection) ||
            request.Embedding.Count == 0)
        {
            return Array.Empty<MemorySearchResult>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            IReadOnlyList<Entry> entries = await ReadManyEntriesAsync(
                connection,
                """
                SELECT json, embedding_json FROM vector_memory_documents
                WHERE collection = $collection
                """,
                command => Add(command, "$collection", request.Collection),
                cancellationToken);

            return entries
                .Where(entry => MatchesMetadata(entry.Document, request.Metadata))
                .Select(entry => new MemorySearchResult(
                    entry.Document,
                    CosineSimilarity(request.Embedding, entry.Embedding)))
                .Where(result => result.Score > 0)
                .OrderByDescending(result => result.Score)
                .ThenBy(result => result.Document.DocumentId, StringComparer.Ordinal)
                .Take(Math.Min(request.TopK, 1000))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collection) || string.IsNullOrWhiteSpace(documentId))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            int affected = await ExecuteScalarIntAsync(
                connection,
                """
                DELETE FROM vector_memory_documents
                WHERE collection = $collection AND document_id = $document_id;
                SELECT changes();
                """,
                command =>
                {
                    Add(command, "$collection", collection);
                    Add(command, "$document_id", documentId);
                },
                cancellationToken);
            return affected > 0;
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
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS vector_memory_documents (
                collection TEXT NOT NULL,
                document_id TEXT NOT NULL,
                json TEXT NOT NULL,
                embedding_json TEXT NOT NULL,
                PRIMARY KEY (collection, document_id)
            );

            CREATE INDEX IF NOT EXISTS idx_vector_memory_documents_query
                ON vector_memory_documents(collection, document_id);
            """;
        command.ExecuteNonQuery();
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

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> ExecuteScalarIntAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null || value is DBNull ? 0 : Convert.ToInt32(value);
    }

    private static async Task<T?> ReadSingleJsonAsync<T>(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<T> values = await ReadManyJsonAsync<T>(connection, sql, configure, cancellationToken);
        return values.Count == 0 ? default : values[0];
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
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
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

    private static async Task<IReadOnlyList<Entry>> ReadManyEntriesAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);

        List<Entry> entries = new();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            MemoryDocument? document = JsonSerializer.Deserialize<MemoryDocument>(reader.GetString(0), JsonOptions);
            float[]? embedding = JsonSerializer.Deserialize<float[]>(reader.GetString(1), JsonOptions);
            if (document is not null && embedding is not null)
            {
                entries.Add(new Entry(document, embedding));
            }
        }

        return entries;
    }

    private static string BuildWhere(List<string> filters)
    {
        return filters.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", filters);
    }

    private static void AddOptional(SqliteCommand command, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Add(command, name, value);
        }
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string ToJson<T>(T value)
    {
        return JsonSerializer.Serialize(value, JsonOptions);
    }

    private static bool MatchesMetadata(
        MemoryDocument document,
        IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return true;
        }

        if (document.Metadata is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> expected in metadata)
        {
            if (!document.Metadata.TryGetValue(expected.Key, out string? actual) ||
                !string.Equals(actual, expected.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string EscapeLike(string value)
    {
        return value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }

    private static double CosineSimilarity(
        IReadOnlyList<float> left,
        IReadOnlyList<float> right)
    {
        int dimensions = Math.Min(left.Count, right.Count);
        if (dimensions == 0)
        {
            return 0;
        }

        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (int index = 0; index < dimensions; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        return leftNorm <= 0 || rightNorm <= 0
            ? 0
            : dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private sealed record Entry(
        MemoryDocument Document,
        IReadOnlyList<float> Embedding);
}
