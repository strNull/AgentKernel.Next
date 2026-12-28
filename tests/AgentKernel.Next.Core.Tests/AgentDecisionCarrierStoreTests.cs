using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentDecisionCarrierStoreTests
{
    private static readonly AgentDecisionKey Key = new(new("carrier-host", "actor", "conversation", "agent"), "input", 1);

    [Theory]
    [InlineData("memory", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("memory", AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData("memory", AgentDecisionCarrierKind.StructuredResponse)]
    [InlineData("file", AgentDecisionCarrierKind.FunctionCall)]
    [InlineData("file", AgentDecisionCarrierKind.StrictTextResponse)]
    [InlineData("file", AgentDecisionCarrierKind.StructuredResponse)]
    public async Task CarrierRoundTripsAndCannotChangeAfterReservation(string backend, AgentDecisionCarrierKind carrier)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record() with { CarrierKind = carrier };
        Assert.Equal(AgentDecisionOutcome.Created, (await fixture.Store.TryCreateAsync(initial)).Outcome);
        AgentDecisionRecord actual = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(carrier, actual.CarrierKind);
        Assert.Equal(1, actual.CarrierVersion);
        AgentDecisionCarrierKind other = carrier == AgentDecisionCarrierKind.FunctionCall
            ? AgentDecisionCarrierKind.StrictTextResponse : AgentDecisionCarrierKind.FunctionCall;
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryCreateAsync(initial with { CarrierKind = other })).Outcome);
        AgentDecisionRecord next = Next(actual) with { InvocationCount = 1 };
        Assert.Equal(AgentDecisionOutcome.Conflict,
            (await fixture.Store.TryUpdateAsync(next with { CarrierKind = other }, actual.Version)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(next, actual.Version)).Outcome);
        AgentDecisionRecord readAgain = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(carrier, readAgain.CarrierKind);
        Assert.Equal(1, readAgain.CarrierVersion);
        Assert.Equal(2, readAgain.Version);
        if (backend == "file")
        {
            JsonObject document = JsonNode.Parse(await File.ReadAllTextAsync(fixture.RecordPath))!.AsObject();
            Assert.Equal(2, document["SchemaVersion"]!.GetValue<int>());
            Assert.Equal((int)carrier, document["Record"]!["CarrierKind"]!.GetValue<int>());
            Assert.Equal(1, document["Record"]!["CarrierVersion"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task InvalidCarrierOrVersionIsRejectedBeforeWriting(string backend)
    {
        using Fixture fixture = new(backend);
        foreach (AgentDecisionRecord invalid in new[]
        {
            Record() with { CarrierKind = (AgentDecisionCarrierKind)99 },
            Record() with { CarrierKind = (AgentDecisionCarrierKind)(-1) },
            Record() with { CarrierVersion = 0 }, Record() with { CarrierVersion = 2 }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryCreateAsync(invalid));
        Assert.Null(await fixture.Store.GetAsync(Key));
        await fixture.Store.TryCreateAsync(Record());
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.TryUpdateAsync(Next(Record()) with { CarrierVersion = 2 }, 1));
        Assert.Equal(1, (await fixture.Store.GetAsync(Key))!.Version);
    }

    [Fact]
    public async Task FileSystem_LegacySampling_ReadAndIdempotentRetryDoNotMigrate_FirstCasWritesV2()
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord initial = Record();
        string legacy = Document(initial, 1).ToJsonString();
        await File.WriteAllTextAsync(fixture.RecordPath, legacy);
        AgentDecisionRecord read = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(AgentDecisionCarrierKind.FunctionCall, read.CarrierKind);
        Assert.Equal(1, read.CarrierVersion);
        Assert.Equal(initial.DecisionId, read.DecisionId);
        Assert.Equal(initial.RequestFingerprint, read.RequestFingerprint);
        Assert.Equal(legacy, await File.ReadAllTextAsync(fixture.RecordPath));
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Store.TryCreateAsync(initial)).Outcome);
        Assert.Equal(legacy, await File.ReadAllTextAsync(fixture.RecordPath));
        AgentDecisionRecord sampled = Next(read) with { InvocationCount = 1 };
        Assert.Equal(AgentDecisionOutcome.Updated, (await fixture.Store.TryUpdateAsync(sampled, 1)).Outcome);
        AssertWrittenV2(await File.ReadAllTextAsync(fixture.RecordPath), sampled);
        Assert.Equal(sampled.DecisionThreadId, (await fixture.Reopen().GetAsync(Key))!.DecisionThreadId);
    }

    [Fact]
    public async Task FileSystem_LegacyAwaitingHost_CasResolutionPreservesIdentityAndProtocolAndWritesV2()
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord pending = Pending();
        string legacy = Document(pending, 1).ToJsonString();
        await File.WriteAllTextAsync(fixture.RecordPath, legacy);
        AgentDecisionRecord read = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(AgentDecisionState.AwaitingHost, read.State);
        Assert.Equal(AgentDecisionCarrierKind.FunctionCall, read.CarrierKind);
        Assert.Equal(1, read.CarrierVersion);
        Assert.Equal(legacy, await File.ReadAllTextAsync(fixture.RecordPath));
        AgentDecisionRecord resolved = Next(read) with
        {
            State = AgentDecisionState.Resolved,
            HostReceipts = [new("resolution", "resolution-fingerprint",
                [new("proposal", AgentDecisionHostDisposition.Accepted, "synthetic-authority")], read.UpdatedAtUtc)]
        };
        Assert.Equal(AgentDecisionOutcome.Updated,
            (await fixture.Reopen().TryUpdateAsync(resolved, read.Version)).Outcome);
        AssertWrittenV2(await File.ReadAllTextAsync(fixture.RecordPath), resolved);
        AgentDecisionRecord reopened = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(pending.DecisionId, reopened.DecisionId);
        Assert.Equal(pending.Key, reopened.Key);
        Assert.Equal(pending.RequestFingerprint, reopened.RequestFingerprint);
        Assert.Equal(pending.ProtocolStateJson, reopened.ProtocolStateJson);
        Assert.Equal(pending.CreatedAtUtc, reopened.CreatedAtUtc);
        Assert.Equal(pending.Version + 1, reopened.Version);
        Assert.Equal(AgentDecisionState.Resolved, reopened.State);
        Assert.Single(reopened.HostReceipts);
        string upgraded = await File.ReadAllTextAsync(fixture.RecordPath);
        Assert.Equal(AgentDecisionOutcome.Idempotent,
            (await fixture.Store.TryUpdateAsync(resolved, read.Version)).Outcome);
        Assert.Equal(upgraded, await File.ReadAllTextAsync(fixture.RecordPath));
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("version")]
    [InlineData("both")]
    public async Task FileSystem_LegacyDocumentCannotSmuggleCarrierFields(string fields)
    {
        using Fixture fixture = new("file");
        JsonObject document = Document(Record(), 1);
        if (fields is "kind" or "both") document["Record"]!["CarrierKind"] = 0;
        if (fields is "version" or "both") document["Record"]!["CarrierVersion"] = 1;
        await AssertInvalidFileAsync(fixture, document.ToJsonString());
    }

    [Theory]
    [InlineData("missing-kind")]
    [InlineData("missing-version")]
    [InlineData("unknown-kind")]
    [InlineData("negative-kind")]
    [InlineData("string-kind")]
    [InlineData("fractional-kind")]
    [InlineData("null-kind")]
    [InlineData("unknown-version")]
    [InlineData("zero-version")]
    [InlineData("string-version")]
    [InlineData("null-version")]
    [InlineData("missing-schema")]
    [InlineData("unknown-schema")]
    [InlineData("string-schema")]
    [InlineData("missing-record")]
    [InlineData("null-record")]
    [InlineData("root-extra")]
    [InlineData("record-extra")]
    [InlineData("scope-extra")]
    public async Task FileSystem_V2RawContractIsRequiredAndStrict(string corruption)
    {
        using Fixture fixture = new("file");
        JsonObject document = Document(Record(), 2);
        JsonObject record = document["Record"]!.AsObject();
        switch (corruption)
        {
            case "missing-kind": record.Remove("CarrierKind"); break;
            case "missing-version": record.Remove("CarrierVersion"); break;
            case "unknown-kind": record["CarrierKind"] = 99; break;
            case "negative-kind": record["CarrierKind"] = -1; break;
            case "string-kind": record["CarrierKind"] = "FunctionCall"; break;
            case "fractional-kind": record["CarrierKind"] = 1.5; break;
            case "null-kind": record["CarrierKind"] = null; break;
            case "unknown-version": record["CarrierVersion"] = 2; break;
            case "zero-version": record["CarrierVersion"] = 0; break;
            case "string-version": record["CarrierVersion"] = "1"; break;
            case "null-version": record["CarrierVersion"] = null; break;
            case "missing-schema": document.Remove("SchemaVersion"); break;
            case "unknown-schema": document["SchemaVersion"] = 3; break;
            case "string-schema": document["SchemaVersion"] = "2"; break;
            case "missing-record": document.Remove("Record"); break;
            case "null-record": document["Record"] = null; break;
            case "root-extra": document["Unexpected"] = true; break;
            case "record-extra": record["Unexpected"] = true; break;
            case "scope-extra": record["Key"]!["Scope"]!["Unexpected"] = true; break;
            default: throw new ArgumentOutOfRangeException(nameof(corruption));
        }
        await AssertInvalidFileAsync(fixture, document.ToJsonString());
    }

    [Theory]
    [InlineData("root")]
    [InlineData("carrier")]
    [InlineData("escaped-carrier")]
    [InlineData("scope")]
    [InlineData("proposal-array")]
    [InlineData("truncated")]
    [InlineData("null")]
    [InlineData("array")]
    public async Task FileSystem_RejectsDuplicatesAndMalformedJsonWithoutOverwrite(string corruption)
    {
        using Fixture fixture = new("file");
        string json = Document(Pending(), 2).ToJsonString();
        json = corruption switch
        {
            "root" => json.Replace("\"SchemaVersion\":2", "\"SchemaVersion\":2,\"SchemaVersion\":2", StringComparison.Ordinal),
            "carrier" => json.Replace("\"CarrierKind\":0", "\"CarrierKind\":0,\"CarrierKind\":0", StringComparison.Ordinal),
            "escaped-carrier" => json.Replace("\"CarrierKind\":0", "\"CarrierKind\":0,\"\\u0043arrierKind\":0", StringComparison.Ordinal),
            "scope" => json.Replace("\"HostId\":\"carrier-host\"", "\"HostId\":\"carrier-host\",\"HostId\":\"carrier-host\"", StringComparison.Ordinal),
            "proposal-array" => json.Replace("\"SchemaVersion\":\"1\"", "\"SchemaVersion\":\"1\",\"SchemaVersion\":\"1\"", StringComparison.Ordinal),
            "truncated" => json[..^1], "null" => "null", "array" => "[]",
            _ => throw new ArgumentOutOfRangeException(nameof(corruption))
        };
        await AssertInvalidFileAsync(fixture, json);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task CompetingCarriersShareOneWinnerKey(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord function = Record();
        AgentDecisionRecord text = function with { CarrierKind = AgentDecisionCarrierKind.StrictTextResponse };
        Assert.Equal(AgentDecisionStoreRules.StableKeyHash(function.Key), AgentDecisionStoreRules.StableKeyHash(text.Key));
        AgentDecisionStoreResult[] outcomes = await Task.WhenAll(
            Task.Run(() => fixture.Reopen().TryCreateAsync(function)),
            Task.Run(() => fixture.Reopen().TryCreateAsync(text)));
        Assert.Single(outcomes, result => result.Outcome == AgentDecisionOutcome.Created);
        Assert.Single(outcomes, result => result.Outcome == AgentDecisionOutcome.Conflict);
        AgentDecisionRecord winner = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(outcomes.Single(result => result.Outcome == AgentDecisionOutcome.Created).Record!.CarrierKind, winner.CarrierKind);
        Assert.Equal(1, winner.Version);
    }

    private static async Task AssertInvalidFileAsync(Fixture fixture, string json)
    {
        await File.WriteAllTextAsync(fixture.RecordPath, json);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Reopen().GetAsync(Key));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Reopen().TryCreateAsync(Record()));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Reopen().TryUpdateAsync(Next(Record()), 1));
        Assert.Equal(json, await File.ReadAllTextAsync(fixture.RecordPath));
    }

    private static JsonObject Document(AgentDecisionRecord record, int schema)
    {
        JsonObject stored = JsonSerializer.SerializeToNode(record)!.AsObject();
        if (schema == 1)
        {
            stored.Remove(nameof(AgentDecisionRecord.CarrierKind));
            stored.Remove(nameof(AgentDecisionRecord.CarrierVersion));
        }
        return new JsonObject { ["SchemaVersion"] = schema, ["Record"] = stored };
    }

    private static void AssertWrittenV2(string json, AgentDecisionRecord expected)
    {
        JsonObject document = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(2, document["SchemaVersion"]!.GetValue<int>());
        Assert.Equal((int)AgentDecisionCarrierKind.FunctionCall, document["Record"]!["CarrierKind"]!.GetValue<int>());
        Assert.Equal(1, document["Record"]!["CarrierVersion"]!.GetValue<int>());
        Assert.Equal(expected.DecisionId, document["Record"]!["DecisionId"]!.GetValue<string>());
        Assert.Equal(expected.Version, document["Record"]!["Version"]!.GetValue<long>());
    }

    private static AgentDecisionRecord Record() => new(Key, "decision", "input-fingerprint", "snapshot-1", 1,
        AgentDecisionState.Sampling, 0, 2, "decision-session", "decision-thread", null, [], null, false, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static AgentDecisionRecord Next(AgentDecisionRecord record) => record with
    { Version = record.Version + 1, UpdatedAtUtc = record.UpdatedAtUtc.AddSeconds(1) };

    private static AgentDecisionRecord Pending() => Record() with
    {
        Version = 3, State = AgentDecisionState.AwaitingHost, InvocationCount = 1, ProtocolClosed = true,
        UpdatedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(2), ProtocolStateJson = "{\"legacy-closed-protocol\":true}",
        Candidate = new(["candidate reply"], [], [new("proposal", "action", "host.action", "1", "{}", ["part-0"], [], [])])
    };

    private sealed class Fixture : IDisposable
    {
        private readonly string _backend;
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "decision-carrier-tests-" + Guid.NewGuid().ToString("N"));
        public string RecordPath => System.IO.Path.Combine(Path, "agent-decisions", AgentDecisionStoreRules.StableKeyHash(Key) + ".json");
        public IAgentDecisionStore Store { get; }
        public Fixture(string backend)
        {
            _backend = backend;
            Store = backend == "file" ? new FileSystemAgentDecisionStore(Path) : new InMemoryAgentDecisionStore();
        }
        public IAgentDecisionStore Reopen() => _backend == "file" ? new FileSystemAgentDecisionStore(Path) : Store;
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
