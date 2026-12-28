using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionStoreTests
{
    private static readonly AgentDecisionValidationProfile Profile = new("validation", "r1");

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task Validation_BindsProfileCandidateAndChargeBeforeHandoff(string backend)
    {
        using Fixture fixture = new(backend);
        Assert.Equal(1, fixture.Store.CandidateValidationContractVersion);
        AgentDecisionRecord initial = Record() with { Validation = new(Profile, []) };
        Assert.Equal(AgentDecisionOutcome.Created, (await fixture.Store.TryCreateAsync(initial)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryCreateAsync(Record())).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryCreateAsync(initial with
        { Validation = new(Profile with { RulesVersion = "r2" }, []) })).Outcome);

        AgentDecisionRecord charged = Charge(initial);
        AgentDecisionRecord ready = Handoff(charged, Candidate());
        // Even a correctly shaped Ready evidence record cannot combine the charge and handoff.
        await AssertUpdateRejectedAsync(fixture, initial, ready with { Version = 2 });
        await UpdateAsync(fixture.Store, charged);
        await AssertUpdateRejectedAsync(fixture, charged, Charge(charged));
        AgentDecisionValidationAttempt last = Assert.Single(ready.Validation!.Attempts);
        foreach (AgentDecisionRecord invalid in new[]
        {
            ready with { Validation = null },
            ready with { Validation = new(Profile, []) },
            ready with { Validation = new(Profile with { ValidatorId = "other" }, [last]) },
            ready with { Validation = new(Profile, [last with { CandidateDigest = new string('E', 64) }]) },
            ready with { Validation = new(Profile, [last with { InvocationOrdinal = 2 }]) },
            ready with { Validation = new(Profile, [last, last]) },
            ready with { Candidate = ready.Candidate! with { ClarificationRequests = ["replaced"] } },
            ready with { ProtocolClosed = false },
            ready with { Validation = new(Profile, [last with { Disposition = AgentDecisionValidationDisposition.Unavailable }]) }
        }) await AssertUpdateRejectedAsync(fixture, charged, invalid);

        await UpdateAsync(fixture.Store, ready);
        Assert.Equal(AgentDecisionOutcome.Idempotent,
            (await fixture.Reopen().TryUpdateAsync(ready, charged.Version)).Outcome);
        AgentDecisionRecord partial = Next(ready) with { HostReceipts = [Receipt("req", "proposal-a", AgentDecisionHostDisposition.Accepted)] };
        AgentDecisionRecord rewritten = Handoff(charged, Candidate() with { ReplyDrafts = ["new"] });
        await AssertUpdateRejectedAsync(fixture, ready, partial with { Candidate = rewritten.Candidate, Validation = rewritten.Validation });
        await UpdateAsync(fixture.Reopen(), partial);
        Assert.Equal(last.CandidateDigest, Assert.Single((await fixture.Reopen().GetAsync(Key))!.Validation!.Attempts).CandidateDigest);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("file")]
    public async Task Validation_ClosedCorrectableCanChargeOnceAndPreservesThePreviousAttempt(string backend)
    {
        using Fixture fixture = new(backend);
        AgentDecisionRecord initial = Record() with { Validation = new(Profile, []) };
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord charged = Charge(initial);
        await UpdateAsync(fixture.Store, charged);
        List<AgentDecisionValidationIssue> issues = [new(AgentDecisionValidationIssueKind.ConstraintMismatch, 0, 0)];
        AgentDecisionValidationAttempt first = new(1, AgentDecisionValidationRules.CandidateDigest(Candidate()),
            AgentDecisionValidationDisposition.Correctable, issues);
        AgentDecisionRecord needsRepair = Next(charged) with
        {
            Validation = new(Profile, [first]), ProtocolStateJson = "[{}]", ProtocolClosed = true,
            DiagnosticCode = "decision.validation.correctable"
        };
        await UpdateAsync(fixture.Store, needsRepair);
        issues.Clear();
        AgentDecisionRecord saved = (await fixture.Reopen().GetAsync(Key))!;
        Assert.Equal(AgentDecisionValidationIssueKind.ConstraintMismatch,
            Assert.Single(Assert.Single(saved.Validation!.Attempts).Issues).Kind);
        AgentDecisionRecord secondCharge = Charge(saved);
        AgentDecisionRecord dropped = secondCharge with { Validation = new(Profile, []) };
        await AssertUpdateRejectedAsync(fixture, saved, dropped);
        await UpdateAsync(fixture.Reopen(), secondCharge);

        AgentDecisionCandidate replacement = Candidate() with { ReplyDrafts = ["replacement"] };
        AgentDecisionRecord final = Handoff(secondCharge, replacement);
        AgentDecisionValidationAttempt second = final.Validation!.Attempts[1];
        await AssertUpdateRejectedAsync(fixture, secondCharge, final with
        { Validation = new(Profile, [saved.Validation.Attempts[0] with { CandidateDigest = second.CandidateDigest }, second]) });
        await UpdateAsync(fixture.Reopen(), final);
        AgentDecisionRecord reopened = (await fixture.Reopen().GetAsync(Key))!;
        Assert.True(AgentDecisionStoreRules.Equivalent(final, reopened));
        Assert.Equal(2, reopened.InvocationCount);
        Assert.Empty(reopened.HostReceipts);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Store.TryCreateAsync(initial)).Outcome);
    }

    [Fact]
    public async Task Validation_DefaultV2WriteIsReadableWithTheLegacyShapeAndReadsPreserveItsBytes()
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord original = Record();
        await fixture.Store.TryCreateAsync(original);
        string path = StoredPath(fixture);
        byte[] actual = await File.ReadAllBytesAsync(path);
        const string expected = """
            {"SchemaVersion":2,"Record":{"Key":{"Scope":{"HostId":"decision-host","ActorId":"actor","ConversationId":"conversation","AgentId":"agent"},"InputId":"input","Revision":1},"DecisionId":"decision","RequestFingerprint":"fingerprint","ScopeSnapshotRef":"snapshot-1","Version":1,"State":0,"InvocationCount":0,"InvocationLimit":2,"DecisionSessionId":"decision-session","DecisionThreadId":"decision-thread","Candidate":null,"HostReceipts":[],"ProtocolStateJson":null,"ProtocolClosed":false,"DiagnosticCode":null,"CreatedAtUtc":"1970-01-01T00:00:00+00:00","UpdatedAtUtc":"1970-01-01T00:00:00+00:00","CarrierKind":0,"CarrierVersion":1}}
            """;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)));
        Assert.Null((await fixture.Reopen().GetAsync(Key))!.Validation);
        Assert.Equal(AgentDecisionOutcome.Idempotent, (await fixture.Reopen().TryCreateAsync(original)).Outcome);
        Assert.Equal(actual, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task Validation_LegacySchemaRejectsEvenNullValidationMember(int schema, bool nullValue)
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord initial = Record() with { Validation = new(Profile, []) };
        await fixture.Store.TryCreateAsync(initial);
        JsonObject document = JsonNode.Parse(await File.ReadAllTextAsync(StoredPath(fixture)))!.AsObject();
        document["SchemaVersion"] = schema;
        JsonObject record = document["Record"]!.AsObject();
        if (schema == 1)
        {
            record.Remove("CarrierKind");
            record.Remove("CarrierVersion");
        }
        if (nullValue) record["Validation"] = null;
        await AssertCorruptFileIsPreservedAsync(fixture, initial, document.ToJsonString());
    }

    [Theory]
    [InlineData("InvocationCount")]
    [InlineData("ProtocolClosed")]
    [InlineData("State")]
    public async Task Validation_V3ReservationRequiresEvenDefaultValuedMembers(string field)
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord initial = Record() with { Validation = new(Profile, []) };
        await fixture.Store.TryCreateAsync(initial);
        JsonObject doc = JsonNode.Parse(await File.ReadAllTextAsync(StoredPath(fixture)))!.AsObject();
        Assert.True(doc["Record"]!.AsObject().Remove(field));
        await AssertCorruptFileIsPreservedAsync(fixture, initial, doc.ToJsonString());
    }

    [Theory]
    [InlineData("missing-validation")]
    [InlineData("null-validation")]
    [InlineData("missing-attempts")]
    [InlineData("null-attempts")]
    [InlineData("missing-profile")]
    [InlineData("absent-rules-version")]
    [InlineData("invalid-profile")]
    [InlineData("missing-protocol-closed")]
    [InlineData("absent-ordinal")]
    [InlineData("absent-digest")]
    [InlineData("absent-disposition")]
    [InlineData("absent-issues")]
    [InlineData("unknown-property")]
    [InlineData("unknown-disposition")]
    [InlineData("wrong-digest")]
    [InlineData("duplicate-field")]
    public async Task Validation_FileSystemV3FailsClosedAndDoesNotOverwriteCorruptRecords(string defect)
    {
        using Fixture fixture = new("file");
        AgentDecisionRecord initial = Record() with { Validation = new(Profile, []) };
        await fixture.Store.TryCreateAsync(initial);
        AgentDecisionRecord charged = Charge(initial);
        await UpdateAsync(fixture.Store, charged);
        await UpdateAsync(fixture.Store, Handoff(charged, Candidate()));
        JsonObject doc = JsonNode.Parse(await File.ReadAllTextAsync(StoredPath(fixture)))!.AsObject();
        Assert.Equal(3, doc["SchemaVersion"]!.GetValue<int>());
        JsonObject record = doc["Record"]!.AsObject();
        JsonObject evidence = record["Validation"]!.AsObject();
        JsonObject profile = evidence["Profile"]!.AsObject();
        JsonObject attempt = evidence["Attempts"]![0]!.AsObject();
        switch (defect)
        {
            case "missing-validation": record.Remove("Validation"); break;
            case "null-validation": record["Validation"] = null; break;
            case "missing-attempts": evidence.Remove("Attempts"); break;
            case "null-attempts": evidence["Attempts"] = null; break;
            case "missing-profile": evidence.Remove("Profile"); break;
            case "absent-rules-version": profile.Remove("RulesVersion"); break;
            case "invalid-profile": profile["RulesVersion"] = ""; break;
            case "missing-protocol-closed": record.Remove("ProtocolClosed"); break;
            case "absent-ordinal": attempt.Remove("InvocationOrdinal"); break;
            case "absent-digest": attempt.Remove("CandidateDigest"); break;
            case "absent-disposition": attempt.Remove("Disposition"); break;
            case "absent-issues": attempt.Remove("Issues"); break;
            case "unknown-property": attempt["Unexpected"] = 1; break;
            case "unknown-disposition": attempt["Disposition"] = 999; break;
            case "wrong-digest": attempt["CandidateDigest"] = new string('E', 64); break;
            case "duplicate-field":
                string duplicate = doc.ToJsonString().Replace("\"InvocationOrdinal\":1",
                    "\"InvocationOrdinal\":1,\"InvocationOrdinal\":1", StringComparison.Ordinal);
                Assert.NotEqual(doc.ToJsonString(), duplicate);
                await AssertCorruptFileIsPreservedAsync(fixture, initial, duplicate);
                return;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        await AssertCorruptFileIsPreservedAsync(fixture, initial, doc.ToJsonString());
    }

    private static string StoredPath(Fixture fixture) => Path.Combine(fixture.Path, "agent-decisions",
        AgentDecisionStoreRules.StableKeyHash(Key) + ".json");

    private static async Task AssertCorruptFileIsPreservedAsync(Fixture fixture, AgentDecisionRecord initial, string json)
    {
        string path = StoredPath(fixture);
        await File.WriteAllTextAsync(path, json);
        IAgentDecisionStore reopened = fixture.Reopen();
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.GetAsync(Key));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.TryCreateAsync(initial));
        Assert.Equal(json, await File.ReadAllTextAsync(path));
    }

    private static AgentDecisionRecord Charge(AgentDecisionRecord current) => Next(current) with
    { InvocationCount = current.InvocationCount + 1, ProtocolStateJson = "[]", ProtocolClosed = false };

    private static AgentDecisionRecord Handoff(AgentDecisionRecord charged, AgentDecisionCandidate candidate)
    {
        AgentDecisionValidationAttempt ready = new(charged.InvocationCount, AgentDecisionValidationRules.CandidateDigest(candidate),
            AgentDecisionValidationDisposition.Ready, []);
        return Next(charged) with
        {
            State = AgentDecisionState.AwaitingHost, Candidate = candidate, ProtocolClosed = true, ProtocolStateJson = "[{}]",
            DiagnosticCode = null, Validation = new(Profile, [.. charged.Validation!.Attempts, ready])
        };
    }

    private static async Task UpdateAsync(IAgentDecisionStore store, AgentDecisionRecord next) =>
        Assert.Equal(AgentDecisionOutcome.Updated, (await store.TryUpdateAsync(next, next.Version - 1)).Outcome);

    private static async Task AssertUpdateRejectedAsync(Fixture fixture, AgentDecisionRecord before, AgentDecisionRecord next)
    {
        // Malformed records fail validation; well-formed records with illegal transitions lose their CAS.
        try { Assert.Equal(AgentDecisionOutcome.Conflict, (await fixture.Store.TryUpdateAsync(next, before.Version)).Outcome); }
        catch (ArgumentException) { }
        Assert.True(AgentDecisionStoreRules.Equivalent(before, (await fixture.Reopen().GetAsync(Key))!));
    }
}
