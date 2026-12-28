using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

/// <summary>
/// One atomic file per stable input key. Cross-process exclusion protects winner selection and every CAS.
/// No Execution, Job or Tool authority is copied here. Atomic rename protects process-crash recovery;
/// this is not a claim about arbitrary hardware/filesystem power-loss durability.
/// </summary>
public sealed class FileSystemAgentDecisionStore : IAgentDecisionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonSerializerOptions ValidationJsonOptions = CreateValidationJsonOptions();
    private readonly string _directory;
    public bool IsDurable => true;
    public int CandidateValidationContractVersion => 1;

    private static JsonSerializerOptions CreateValidationJsonOptions()
    {
        // All fields, including zero-valued counts, belong to the schema 3 writer's shape.
        // Apply this stricter presence check only to records that explicitly opt in.
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(info =>
        {
            if (info.Kind == JsonTypeInfoKind.Object)
                foreach (JsonPropertyInfo property in info.Properties)
                    if (property.Set is not null) property.IsRequired = true;
        });
        return new(JsonOptions) { TypeInfoResolver = resolver };
    }

    public FileSystemAgentDecisionStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _directory = Path.Combine(Path.GetFullPath(rootDirectory), "agent-decisions");
        Directory.CreateDirectory(_directory);
    }

    public async Task<AgentDecisionRecord?> GetAsync(AgentDecisionKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ReadAsync(PathFor(key), key, cancellationToken);
    }

    public async Task<AgentDecisionStoreResult> TryCreateAsync(AgentDecisionRecord record,
        CancellationToken cancellationToken = default)
    {
        record = AgentDecisionStoreRules.Clone(record);
        AgentDecisionStoreRules.ValidateCreate(record);
        string path = PathFor(record.Key);
        await using FileStream owner = await LockAsync(path + ".lock", cancellationToken);
        AgentDecisionRecord? current = await ReadAsync(path, record.Key, cancellationToken);
        if (current is not null)
            return new(AgentDecisionStoreRules.SameIdentity(current, record)
                ? AgentDecisionOutcome.Idempotent : AgentDecisionOutcome.Conflict, current);
        await WriteAsync(path, record, cancellationToken);
        return new(AgentDecisionOutcome.Created, AgentDecisionStoreRules.Clone(record));
    }

    public async Task<AgentDecisionStoreResult> TryUpdateAsync(AgentDecisionRecord record, long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        record = AgentDecisionStoreRules.Clone(record);
        AgentDecisionStoreRules.ValidateRecord(record);
        string path = PathFor(record.Key);
        await using FileStream owner = await LockAsync(path + ".lock", cancellationToken);
        AgentDecisionRecord? current = await ReadAsync(path, record.Key, cancellationToken);
        if (current is null) return new(AgentDecisionOutcome.NotFound);
        if (expectedVersion == record.Version - 1 && AgentDecisionStoreRules.Equivalent(current, record))
            return new(AgentDecisionOutcome.Idempotent, current);
        if (!AgentDecisionStoreRules.CanUpdate(current, record, expectedVersion))
            return new(AgentDecisionOutcome.Conflict, current);
        await WriteAsync(path, record, cancellationToken);
        return new(AgentDecisionOutcome.Updated, AgentDecisionStoreRules.Clone(record));
    }

    private string PathFor(AgentDecisionKey key) => Path.Combine(_directory, AgentDecisionStoreRules.StableKeyHash(key) + ".json");

    private static async Task<AgentDecisionRecord?> ReadAsync(string path, AgentDecisionKey key, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            using JsonDocument raw = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            ValidateUniqueProperties(raw.RootElement);
            int schema = ReadSchemaAndCarrier(raw.RootElement);
            Document? document = raw.RootElement.Deserialize<Document>(schema == 3 ? ValidationJsonOptions : JsonOptions);
            if (document is null || document.Record is null || document.Record.Key != key)
                throw new InvalidDataException("Decision storage identity or schema is invalid.");
            // Legacy v1 never had carrier fields. Only that exact shape is mapped; reading never rewrites it.
            AgentDecisionRecord record = schema == 1
                ? document.Record with { CarrierKind = AgentDecisionCarrierKind.FunctionCall, CarrierVersion = 1 }
                : document.Record;
            try { AgentDecisionStoreRules.ValidateRecord(record); }
            catch (ArgumentException) { throw new InvalidDataException("Decision storage state is invalid."); }
            return record;
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException) { throw new InvalidDataException("Decision storage JSON is invalid."); }
    }

    private static int ReadSchemaAndCarrier(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("SchemaVersion", out JsonElement schemaElement) ||
            schemaElement.ValueKind != JsonValueKind.Number || !schemaElement.TryGetInt32(out int schema) ||
            schema is not (1 or 2 or 3) || !root.TryGetProperty("Record", out JsonElement record) ||
            record.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Decision storage identity or schema is invalid.");

        bool hasKind = record.TryGetProperty(nameof(AgentDecisionRecord.CarrierKind), out JsonElement kind);
        bool hasVersion = record.TryGetProperty(nameof(AgentDecisionRecord.CarrierVersion), out JsonElement version);
        bool hasValidation = record.TryGetProperty(nameof(AgentDecisionRecord.Validation), out JsonElement validation);
        if (hasValidation != (schema == 3) || (hasValidation && validation.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException("Decision storage validation evidence does not match its schema.");
        if (schema == 1)
        {
            if (hasKind || hasVersion)
                throw new InvalidDataException("Legacy decision storage cannot contain carrier fields.");
        }
        else if (!hasKind || !hasVersion || kind.ValueKind != JsonValueKind.Number ||
            !kind.TryGetInt32(out int carrier) || !Enum.IsDefined((AgentDecisionCarrierKind)carrier) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int carrierVersion) || carrierVersion != 1)
            throw new InvalidDataException("Decision storage carrier fields are missing or invalid.");
        return schema;
    }

    private static void ValidateUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Decision storage contains duplicate JSON properties.");
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (JsonElement element in value.EnumerateArray()) ValidateUniqueProperties(element);
    }

    private static async Task<FileStream> LockAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous); }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
            { await Task.Delay(10, cancellationToken); }
        }
    }

    private static async Task WriteAsync(string path, AgentDecisionRecord record, CancellationToken cancellationToken)
    {
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                int schema = record.Validation is null ? 2 : 3;
                await JsonSerializer.SerializeAsync(stream, new Document(schema, record), JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

    private sealed record Document(int SchemaVersion, AgentDecisionRecord Record);
}
