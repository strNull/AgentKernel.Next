using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class ExecutionIterationBudgetCodecTests
{
    [Fact]
    public void LegacyBudgetWriter_RemainsByteCompatibleWithFrozenCandidate()
    {
        string json = BudgetJson();
        Assert.Equal("07D3786E1C3B270DB78A0551DB31DC79BC56419EC8C852A56C23677DC844951B",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
        Assert.DoesNotContain("EvaluationAdvice", json);
    }

    [Fact]
    public void ValidEnrollment_RoundTripsStrictStateAndPreservesOriginalNullRunId()
    {
        AgentExecutionSnapshot snapshot = EnrolledSnapshot();
        Assert.Null(snapshot.StartPayload!.Payload.RunRequest!.Options!.RunId);
        string json = JsonSerializer.Serialize(snapshot);
        AgentExecutionSnapshot restored = Assert.IsType<AgentExecutionSnapshot>(JsonSerializer.Deserialize<AgentExecutionSnapshot>(json));
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(restored));
        Assert.Null(restored.StartPayload!.Payload.RunRequest!.Options!.RunId);
        Assert.Equal(json, JsonSerializer.Serialize(restored));
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(restored.IterationBudget!));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("policy")]
    [InlineData("environment")]
    [InlineData("reservation")]
    [InlineData("control")]
    public void DuplicateMembers_AreRejectedEvenWhenBothValuesAreIdentical(string location)
    {
        string json = BudgetJson();
        string member = location switch
        {
            "root" => "\"Schema\":\"execution-iteration-budget-v1\"",
            "policy" => "\"MaxTotalIterationSlots\":24",
            "environment" => "\"ModelConfigurationRevision\":\"model-v1\"",
            "reservation" => "\"AllocatedIterationSlots\":8",
            _ => "\"ControlRevision\":\"control-v1\""
        };
        Assert.Contains(member, json, StringComparison.Ordinal);
        string duplicate = json.Replace(member, member + "," + member, StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(duplicate));
    }

    [Theory]
    [InlineData("Schema")]
    [InlineData("Policy.MaxTotalIterationSlots")]
    [InlineData("Policy.AuthorizationRevision")]
    [InlineData("Environment.Runtime.ModelConfigurationRevision")]
    [InlineData("StorageReadiness.DeploymentEpoch")]
    [InlineData("Reservations.0.AllocatedIterationSlots")]
    [InlineData("Reservations.0.RealControl.ControlSourceId")]
    [InlineData("Reservations.0.PredecessorObservationFingerprints")]
    public void MissingRequiredMembers_DoNotFallBackToConstructorDefaults(string path)
    {
        JsonObject budget = JsonNode.Parse(BudgetJson())!.AsObject();
        (JsonObject parent, string member) = Parent(budget, path);
        Assert.True(parent.Remove(member));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(budget.ToJsonString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Policy")]
    [InlineData("Environment.Runtime")]
    [InlineData("StorageReadiness")]
    [InlineData("Reservations.0")]
    [InlineData("Reservations.0.RealControl")]
    public void UnknownMembers_AreRejectedThroughoutTheBudgetNamespace(string path)
    {
        JsonObject budget = JsonNode.Parse(BudgetJson())!.AsObject();
        At(budget, path).AsObject()["UnsupportedAccountingField"] = "ignored-by-old-reader";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(budget.ToJsonString()));
    }

    [Theory]
    [InlineData("Policy")]
    [InlineData("Policy.AuthorizationSourceRef")]
    [InlineData("Environment.Runtime")]
    [InlineData("StorageReadiness.EvidenceRef")]
    [InlineData("Reservations.0.RealControl")]
    [InlineData("Reservations.0.PredecessorObservationFingerprints")]
    public void NullRequiredMembers_AreRejected(string path)
    {
        JsonObject budget = JsonNode.Parse(BudgetJson())!.AsObject();
        (JsonObject parent, string member) = Parent(budget, path);
        parent[member] = null;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(budget.ToJsonString()));
    }

    [Theory]
    [InlineData("future-schema")]
    [InlineData("unknown-origin")]
    [InlineData("unknown-readiness")]
    [InlineData("zero-allocation")]
    [InlineData("over-allocation")]
    [InlineData("duplicate-reservation")]
    [InlineData("string-counter")]
    [InlineData("wrong-case-member")]
    public void InvalidAccountingOrUnknownFormat_IsRejected(string corruption)
    {
        JsonObject budget = JsonNode.Parse(BudgetJson())!.AsObject();
        switch (corruption)
        {
            case "future-schema": budget["Schema"] = "execution-iteration-budget-v2"; break;
            case "unknown-origin": budget["Reservations"]![0]!["SourceKind"] = 999; break;
            case "unknown-readiness": budget["StorageReadiness"]!["Kind"] = 999; break;
            case "zero-allocation": budget["Reservations"]![0]!["AllocatedIterationSlots"] = 0; break;
            case "over-allocation": budget["Policy"]!["MaxTotalIterationSlots"] = 7; break;
            case "duplicate-reservation": budget["Reservations"]!.AsArray().Add(budget["Reservations"]![0]!.DeepClone()); break;
            case "string-counter": budget["RunIterationLimit"] = "8"; break;
            case "wrong-case-member": budget["schema"] = budget["Schema"]!.DeepClone(); budget.Remove("Schema"); break;
            default: throw new ArgumentOutOfRangeException(nameof(corruption));
        }
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(budget.ToJsonString()));
    }

    [Fact]
    public void NewBudgetSchemaWithoutState_CannotBecomeLegacyEvenIfPolicyIsRemoved()
    {
        AgentExecutionSnapshot snapshot = EnrolledSnapshot();
        AgentExecutionSnapshot stripped = snapshot with
        {
            IterationBudget = null,
            StartPayload = snapshot.StartPayload! with
            {
                Payload = snapshot.StartPayload.Payload with
                {
                    RunRequest = snapshot.StartPayload.Payload.RunRequest! with
                    {
                        Options = snapshot.StartPayload.Payload.RunRequest.Options! with { ExecutionIterationBudget = null }
                    }
                }
            }
        };
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(stripped));
        Assert.False(ExecutionIterationBudgetRules.ValidateSnapshot(stripped with
        { Start = stripped.Start! with { Schema = "agent-execution-start-budget-v2" } }));
    }

    [Fact]
    public void StrictNamespace_RemainsStrictUnderPermissiveCallerSerializerOptions()
    {
        JsonObject budget = JsonNode.Parse(BudgetJson())!.AsObject();
        budget["Reservations"]![0]!["UnknownReservationAuthority"] = true;
        JsonSerializerOptions permissive = new()
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
        };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExecutionIterationBudgetState>(budget.ToJsonString(), permissive));
    }

    private static string BudgetJson() => JsonSerializer.Serialize(EnrolledSnapshot().IterationBudget!);

    private static JsonNode At(JsonNode root, string path)
    {
        JsonNode current = root;
        foreach (string segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
            current = int.TryParse(segment, out int index) ? current[index]! : current[segment]!;
        return current;
    }

    private static (JsonObject Parent, string Member) Parent(JsonObject root, string path)
    {
        int separator = path.LastIndexOf('.');
        return separator < 0 ? (root, path) : (At(root, path[..separator]).AsObject(), path[(separator + 1)..]);
    }

    private static AgentExecutionSnapshot EnrolledSnapshot(ExecutionIterationBudgetPolicy? policyOverride = null)
    {
        AgentExecutionScope scope = new("codec-session", "codec-agent");
        AgentProfile agent = AgentProfile.CreateBasic(scope.AgentId, "Agent", "System", new(MaxToolIterations: 8));
        DateTimeOffset now = new(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        AgentExecutionSnapshot current = new(new("execution", 1, "goal", "thread", null,
            AgentExecutionLifecycleState.Created, now, now), scope, AgentExecutionReferences.Empty);
        ExecutionIterationBudgetPolicy policy = policyOverride ?? new(24, "initial-admission", "authorization-v1");
        ExecutionBudgetBinding binding = new(ExecutionIterationBudgetRules.PolicyFingerprint(scope, "execution", "start", policy),
            new(ExecutionIterationBudgetRules.AgentProfileIdentity(agent), new("test", "model", "capabilities", "model-v1", "runtime-v1"),
                "goal-source", "goal-v1", "permissions-v1", "environment-v1"),
            new("start", "run", "control-source", "control-v1", "control-chain"),
            new("isolated-test-store", "test-deployment", "readiness-evidence", ExecutionBudgetWriterReadinessKind.IsolatedNewStore));
        ExecutionStartBindRequest request = new("start", scope, "execution", 1, "source-fingerprint", ExecutionIterationBudgetRules.GetStartSchema(policy),
            new("admission", "activation", "run") { ActivationPayloadIdentity = "payload-identity" },
            new("start", AgentRunJobKind.Run, agent, new(scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "synthetic goal"), "thread",
                Options: new() { GoalContinuity = new(), ExecutionIterationBudget = policy }))) { BudgetBinding = binding };
        ExecutionStartWriteResult bound = ExecutionStartRules.Bind(current, request);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, bound.Outcome);
        AgentExecutionSnapshot result = Assert.IsType<AgentExecutionSnapshot>(bound.Snapshot);
        Assert.True(ExecutionIterationBudgetRules.ValidateSnapshot(result));
        return result;
    }
}
