using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class VerificationFeedbackStoreTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");
    private static readonly ExecutionVerificationFeedbackPolicy VerificationPolicy = new(
        "verification-consent", "v1", "criteria-host", "criteria", "v1", "criteria-content",
        "verifier", "v1", "stored-evidence-grant", "v1");
    private static readonly ExecutionIterationBudgetPolicy Policy = new(24, "test.authorization", "v1")
    { VerificationFeedbackPolicy = VerificationPolicy };
    private static AgentProfile Agent => AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System", new(MaxToolIterations: 8));

    [Theory]
    [InlineData("memory")]
    [InlineData("memory-runtime")]
    [InlineData("sqlite")]
    public async Task UnsupportedStores_RejectNewEnrollmentWithoutChangingLegacyBudgetBehavior(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        Assert.False(f.Store is IAgentExecutionVerificationFeedbackStore);
        ExecutionStartBindRequest request = StartRequest(f.Store);
        Assert.Equal(ExecutionStartWriteOutcome.Conflict, (await f.Store.TryBindStartAsync(request)).Outcome);
        AgentExecutionSnapshot untouched = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(1, untouched.Record.Version);
        Assert.Null(untouched.Start);
        Assert.Null(untouched.IterationBudget);
        ExecutionIterationBudgetPolicy oldPolicy = Policy with { VerificationFeedbackPolicy = null };
        ExecutionStartBindRequest budgetOnly = request with
        {
            Schema = ExecutionIterationBudgetRules.StartSchema,
            BudgetBinding = request.BudgetBinding! with
            { PolicyFingerprint = ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", request.RequestId, oldPolicy) },
            Payload = request.Payload with { RunRequest = request.Payload.RunRequest! with
            { Options = request.Payload.RunRequest.Options! with { ExecutionIterationBudget = oldPolicy } } }
        };
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(budgetOnly)).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await f.Reopen().TryBindStartAsync(budgetOnly)).Outcome);
        Assert.Equal(ExecutionIterationBudgetRules.StateSchema, (await f.Store.GetAsync(Scope, "execution"))!.IterationBudget!.Schema);
    }

    [Fact]
    public async Task FileSystem_AtomicFeedbackBinding_ReopensExactEnvelopePlanPayloadAndReservation()
    {
        using Fixture f = await Fixture.CreateAsync();
        IAgentExecutionVerificationFeedbackStore capability = Assert.IsAssignableFrom<IAgentExecutionVerificationFeedbackStore>(f.Store);
        Assert.Equal(f.Store.BudgetStoreDescriptor.StorageIdentity, capability.VerificationFeedbackStoreDescriptor.StorageIdentity);
        Assert.Equal(ExecutionVerificationFeedbackRules.StoreProtocol, capability.VerificationFeedbackStoreDescriptor.Protocol);
        ExecutionStartBindRequest start = StartRequest(f.Store);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(start)).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await f.Reopen().TryBindStartAsync(start)).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest request = await FeedbackRequestAsync(f.Store);
        ExecutionContinuationWriteResult bound = await f.Store.TryBindContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        Assert.Equal(request.ExpectedExecutionVersion + 1, bound.Snapshot!.Record.Version);
        Assert.Equal(ExecutionVerificationFeedbackRules.StateSchema, bound.Snapshot.IterationBudget!.Schema);
        Assert.Equal(16, bound.Snapshot.IterationBudget.Reservations.Sum(r => r.AllocatedIterationSlots));
        Assert.Equal(ExecutionBudgetActivationOrigin.VerificationFeedback, bound.Snapshot.IterationBudget.Reservations[^1].SourceKind);
        Assert.Equal(bound.Snapshot.IterationBudget.Reservations[0].RealControl, bound.Snapshot.IterationBudget.Reservations[^1].RealControl);
        Assert.Equal(JsonSerializer.Serialize(request.VerificationFeedback), JsonSerializer.Serialize(bound.Continuation!.VerificationFeedback));
        AgentExecutionSnapshot reopened = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(JsonSerializer.Serialize(bound.Snapshot), JsonSerializer.Serialize(reopened));
        Assert.Equal(request.Payload.VerificationFeedbackRef, Assert.Single(reopened.ContinuationPayloads).Payload.VerificationFeedbackRef);
        Assert.Equal(request.Plan, Assert.Single(reopened.Continuations).Plan);
        for (int attempt = 0; attempt < 3; attempt++)
            Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(request)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(reopened), JsonSerializer.Serialize(await f.Reopen().GetAsync(Scope, "execution")));
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(SessionId: Scope.SessionId)));
        Assert.Null(await f.Reopen().GetContinuationAsync(new("other", Scope.AgentId), "execution", request.RequestId));
        Assert.Equal(ExecutionContinuationWriteOutcome.NotFound,
            (await f.Store.TryBindContinuationAsync(request with { Scope = new("other", Scope.AgentId) })).Outcome);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request with { ExpectedExecutionVersion = request.ExpectedExecutionVersion + 1 })).Outcome);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request with { VerificationFeedback = request.VerificationFeedback! with { GapSummary = "changed immutable feedback" } })).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileSystem_RealCrossProcessRace_OneFeedbackReservation(bool sameRequest)
    {
        using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest request = await FeedbackRequestAsync(f.Store);
        ExecutionContinuationBindRequest competitor = sameRequest ? request : ManualRequest(request);
        string[] outcomes = await RaceProcessesAsync(f, request, competitor);
        Assert.Single(outcomes, x => x == "Bound");
        Assert.Single(outcomes, x => x == (sameRequest ? "Idempotent" : "Conflict"));
        AgentExecutionSnapshot actual = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(request.ExpectedExecutionVersion + 1, actual.Record.Version);
        Assert.Single(actual.Continuations);
        Assert.Single(actual.ContinuationPayloads);
        Assert.Equal(2, actual.IterationBudget!.Reservations.Count);
        Assert.Equal(16, actual.IterationBudget.Reservations.Sum(r => r.AllocatedIterationSlots));
        ExecutionContinuationBindRequest winner = actual.Continuations[0].RequestId == request.RequestId ? request : competitor;
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(winner)).Outcome);
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(SessionId: Scope.SessionId)));
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("policy")]
    [InlineData("feedback")]
    [InlineData("payload-ref")]
    [InlineData("options-ref")]
    [InlineData("budget")]
    public async Task FileSystem_MalformedNewState_FailsClosedOnReopenAndDiscovery(string corruption)
    {
        using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(await FeedbackRequestAsync(f.Store))).Outcome);
        await f.ChangeStoredJsonAsync(json =>
        {
            switch (corruption)
            {
                case "schema": json["IterationBudget"]!["Schema"] = "unknown-verification-version"; break;
                case "policy": json["IterationBudget"]!["Policy"]!.AsObject().Remove("VerificationFeedbackPolicy"); break;
                case "feedback": json["Continuations"]![0]!.AsObject().Remove("VerificationFeedback"); break;
                case "payload-ref": json["ContinuationPayloads"]![0]!["Payload"]!.AsObject().Remove("VerificationFeedbackRef"); break;
                case "options-ref": json["ContinuationPayloads"]![0]!["Payload"]!["RunRequest"]!["Options"]!.AsObject().Remove("VerificationFeedbackRef"); break;
                case "budget": json.Remove("IterationBudget"); break;
            }
        });
        Exception? readError = await Record.ExceptionAsync(() => f.Reopen().GetAsync(Scope, "execution"));
        Assert.True(readError is JsonException or InvalidDataException, readError?.ToString() ?? "Corruption was silently accepted.");
        Exception? discoveryError = await Record.ExceptionAsync(() => f.Reopen().ListOptedInExecutionsAsync(new(Scope)));
        Assert.True(discoveryError is JsonException or InvalidDataException, discoveryError?.ToString() ?? "Corruption was silently discovered.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileSystem_JobPayloadRoundTrip_PreservesFeedbackReferenceAndApprovalPolicy(bool approval)
    {
        using Fixture f = await Fixture.CreateAsync();
        ExecutionVerificationFeedbackRef reference = new("verification-request", "canonical-feedback");
        AgentRunJobKind kind = approval ? AgentRunJobKind.ResumeApproval : AgentRunJobKind.Run;
        AgentRunJobPayload payload = approval
            ? new("job", kind, Agent, ApprovalResumeRequest: new(Scope.SessionId, "thread", "approval", ApprovalDecisionKind.Approved)
                { VerificationFeedbackRef = reference, VerificationFeedbackPolicy = VerificationPolicy })
            : new("job", kind, Agent, new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "original control"), "thread",
                Options: new() { VerificationFeedbackRef = reference, ExecutionIterationBudget = Policy }));
        payload = payload with { VerificationFeedbackRef = reference };
        Assert.True(await ((IAgentRunJobStore)f.Store).CreateAsync(
            new("job", kind, AgentRunJobStatus.Queued, Scope.AgentId, Scope.SessionId, "thread", DateTimeOffset.UtcNow), payload));
        AgentRunJobPayload actual = (await ((IAgentRunJobStore)f.Reopen()).GetPayloadAsync("job"))!;
        Assert.Equal(JsonSerializer.Serialize(payload), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public async Task FileSystem_NoProgressAndSharedOriginalBudget_SurviveReopen()
    {
        using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(await FeedbackRequestAsync(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest repeatedObservation = await FeedbackRequestAsync(f.Reopen());
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Reopen().TryBindContinuationAsync(repeatedObservation)).Outcome);
        AgentExecutionSnapshot unchanged = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(repeatedObservation.ExpectedExecutionVersion, unchanged.Record.Version);
        Assert.Equal(16, unchanged.IterationBudget!.Reservations.Sum(r => r.AllocatedIterationSlots));
        ExecutionContinuationBindRequest novel = await FeedbackRequestAsync(f.Reopen(), "new-semantic-observation");
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Reopen().TryBindContinuationAsync(novel)).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest fourth = await FeedbackRequestAsync(f.Reopen(), "another-semantic-observation");
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Reopen().TryBindContinuationAsync(fourth)).Outcome);
        AgentExecutionSnapshot final = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(fourth.ExpectedExecutionVersion, final.Record.Version);
        Assert.Equal(24, final.IterationBudget!.Reservations.Sum(r => r.AllocatedIterationSlots));
        Assert.Equal(3, final.IterationBudget.Reservations.Count);
    }

    [Fact]
    public async Task FileSystem_ApprovalContinuation_KeepsFeedbackOriginWithoutAllocatingAnotherRun()
    {
        using Fixture f = await Fixture.CreateAsync();
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest feedback = await FeedbackRequestAsync(f.Store);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(feedback)).Outcome);
        await CloseCurrentAsync(f.Store, approval: true);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        ExecutionContinuationBindRequest approval = new("approval-continuation", Scope, "execution", snapshot.Record.Version,
            snapshot.AcceptedExitReceipt!.ExitReceiptId, "approval-fingerprint", ExecutionIterationBudgetRules.GetContinuationSchema(Policy),
            ExecutionContinuationIntent.ApprovalContinuation,
            new("approval-admission", "approval-activation", feedback.Plan.RunId) { ActivationPayloadIdentity = "payload" },
            new("approval-continuation", AgentRunJobKind.ResumeApproval, Agent,
                ApprovalResumeRequest: new(Scope.SessionId, "thread", "approval", ApprovalDecisionKind.Approved)
                { VerificationFeedbackRef = feedback.Payload.VerificationFeedbackRef, VerificationFeedbackPolicy = VerificationPolicy })
                { VerificationFeedbackRef = feedback.Payload.VerificationFeedbackRef }) { BudgetBinding = feedback.BudgetBinding };
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(approval)).Outcome);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(approval)).Outcome);
        AgentExecutionSnapshot actual = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(2, actual.IterationBudget!.Reservations.Count);
        Assert.Equal(16, actual.IterationBudget.Reservations.Sum(r => r.AllocatedIterationSlots));
        Assert.Equal(JsonSerializer.Serialize(feedback.VerificationFeedback),
            JsonSerializer.Serialize(ExecutionVerificationFeedbackRules.GetFeedback(actual, approval.Plan.AdmissionId)));
        Assert.Equal(feedback.Plan.RunId, actual.Continuations[^1].Plan.RunId);
        Assert.Null(actual.Continuations[^1].VerificationFeedback);
    }

    private static async Task<ExecutionContinuationBindRequest> FeedbackRequestAsync(IAgentExecutionIterationBudgetStore store,
        string observationIdentity = "semantic-observation")
    {
        AgentExecutionSnapshot snapshot = (await store.GetAsync(Scope, "execution"))!;
        ExecutionIterationBudgetState budget = snapshot.IterationBudget!;
        ExecutionVerificationRequest verification = ExecutionVerificationFeedbackRules.CreateRequest(snapshot)!;
        ExecutionVerificationEvidenceManifest manifest = new(verification.VerificationRequestId, "pending",
            ExecutionVerificationFeedbackRules.CriteriaIdentity(VerificationPolicy), verification.ControlChainIdentity,
            [new("stored-observer", "observation", "v1", Scope, "execution", verification.RunId, "target", "target-v1",
                "observation-content", "covers-candidate", VerificationPolicy.ObservationGrantRef, VerificationPolicy.ObservationGrantRevision)]);
        manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
        ExecutionVerificationFeedback feedback = new(verification, ExecutionVerificationConclusion.NotSatisfied,
            new(VerificationPolicy.VerifierAuthority, "verification-record", "v1", "verification-content"),
            manifest, observationIdentity, "The stored evidence shows the requested value is missing.");
        ExecutionVerificationFeedbackRef reference = ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
        string requestId = ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(verification), runId = "run-feedback-" + budget.Reservations.Count;
        return new(requestId, Scope, "execution", snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            "fingerprint-feedback", ExecutionIterationBudgetRules.GetContinuationSchema(Policy), ExecutionContinuationIntent.VerificationFeedback,
            new("admission-" + runId, "activation-" + runId, runId) { ActivationPayloadIdentity = "payload" },
            new(requestId, AgentRunJobKind.Run, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "original control"), "thread",
                    Options: new(RunId: runId) { GoalContinuity = new(), ExecutionIterationBudget = Policy, VerificationFeedbackRef = reference }))
                { VerificationFeedbackRef = reference })
        {
            BudgetBinding = new(budget.PolicyFingerprint, budget.Environment, budget.Reservations[^1].RealControl, budget.StorageReadiness),
            VerificationFeedback = feedback
        };
    }

    private static ExecutionContinuationBindRequest ManualRequest(ExecutionContinuationBindRequest request) => request with
    {
        RequestId = "manual", Fingerprint = "manual-fingerprint", Intent = ExecutionContinuationIntent.NormalResume, VerificationFeedback = null,
        Plan = new("admission-manual", "activation-manual", "run-manual") { ActivationPayloadIdentity = "payload" },
        BudgetBinding = request.BudgetBinding! with { RealControl = new("manual", "run-manual", "control-manual", "v1", "chain-manual") },
        Payload = request.Payload with
        {
            JobId = "manual", VerificationFeedbackRef = null,
            RunRequest = request.Payload.RunRequest! with
            { Options = request.Payload.RunRequest.Options! with { RunId = "run-manual", VerificationFeedbackRef = null } }
        }
    };

    private static async Task<string[]> RaceProcessesAsync(Fixture fixture, ExecutionContinuationBindRequest first, ExecutionContinuationBindRequest second)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(System.IO.Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        string firstPath = System.IO.Path.Combine(fixture.Path, "probe-a.json"), secondPath = System.IO.Path.Combine(fixture.Path, "probe-b.json");
        JsonSerializerOptions options = new();
        options.Converters.Add(new ExecutionContinuationPayloadConverter());
        await File.WriteAllTextAsync(firstPath, JsonSerializer.Serialize(first, options));
        await File.WriteAllTextAsync(secondPath, JsonSerializer.Serialize(second, options));
        using Process a = StartProcess(firstPath);
        using Process b = StartProcess(secondPath);
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(a.ExitCode == 0, await a.StandardError.ReadToEndAsync());
            Assert.True(b.ExitCode == 0, await b.StandardError.ReadToEndAsync());
            return [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }

        Process StartProcess(string requestPath)
        {
            ProcessStartInfo start = new("dotnet")
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { helper, fixture.Path, "verification-probe", "budget-bind", requestPath, "continuation", "file" }) start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "verification-store-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _backend;
        public IAgentExecutionIterationBudgetStore Store { get; }
        private Fixture(string backend) { _backend = backend; Directory.CreateDirectory(Path); Store = Reopen(); }
        public IAgentExecutionIterationBudgetStore Reopen() => _backend switch
        {
            "memory" => Store ?? new InMemoryAgentExecutionStore(),
            "memory-runtime" => Store ?? new InMemoryAgentRuntimeStore(),
            "sqlite" => new SqliteAgentStore(System.IO.Path.Combine(Path, "store.db")),
            _ => new FileSystemAgentStore(Path)
        };
        public static async Task<Fixture> CreateAsync(string backend = "file")
        {
            Fixture fixture = new(backend);
            await fixture.Store.CreateAsync(new(Scope, "execution", "goal", "thread"));
            return fixture;
        }
        public async Task ChangeStoredJsonAsync(Action<JsonObject> change)
        {
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("execution")));
            string path = System.IO.Path.Combine(Path, "agent-executions", digest + ".json");
            JsonObject json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            change(json);
            await File.WriteAllTextAsync(path, json.ToJsonString());
        }
        public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(Path, true); }
    }
    private static ExecutionStartBindRequest StartRequest(IAgentExecutionIterationBudgetStore store, string id = "execution")
    {
        string requestId = "start-" + id, runId = "run-" + id;
        ExecutionBudgetBinding binding = new(ExecutionIterationBudgetRules.PolicyFingerprint(Scope, id, requestId, Policy),
            new(ExecutionIterationBudgetRules.AgentProfileIdentity(Agent), new("test", "model", "capability", "model-v1", "runtime-v1"),
                "goal", "goal-v1", "permission-v1", "environment-v1"),
            new(requestId, runId, "control", "control-v1", "chain-v1"),
            new(store.BudgetStoreDescriptor.StorageIdentity, "deployment-v1", "test.isolated", ExecutionBudgetWriterReadinessKind.IsolatedNewStore));
        return new(requestId, Scope, id, 1, "fingerprint-" + requestId, ExecutionIterationBudgetRules.GetStartSchema(Policy),
            new("admission-" + id, "activation-" + id, runId) { ActivationPayloadIdentity = "payload" },
            new(requestId, AgentRunJobKind.Run, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "start"), "thread" + (id == "execution" ? "" : "-" + id),
                    Options: new(RunId: runId) { GoalContinuity = new(), ExecutionIterationBudget = Policy }))) { BudgetBinding = binding };
    }

    private static async Task CloseCurrentAsync(IAgentExecutionIterationBudgetStore store, bool approval = false)
    {
        AgentExecutionSnapshot current = (await store.GetAsync(Scope, "execution"))!;
        ExecutionContinuationRecord? continuation = current.Continuations.LastOrDefault();
        ExecutionContinuationPlan plan = continuation?.Plan ?? current.Start!.Plan;
        string? startId = continuation is null ? current.Start!.RequestId : null;
        string? continuationId = continuation?.RequestId;
        if (current.Admission?.Phase == ExecutionAdmissionPhase.Yielded)
        {
            Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.AcceptHandoffAsync(new(
                ExecutionBoundaryRules.CreateFence(current), current.AcceptedExitReceipt!.ExitReceiptId,
                new(ExecutionControlReferenceKind.Approval, "approval")) { ContinuationRequestId = continuationId })).Outcome);
            current = (await store.GetAsync(Scope, "execution"))!;
        }
        ExecutionAdmissionWriteResult reserved = await store.TryReserveAdmissionAsync(new(Scope, "execution", current.Record.Version, plan.AdmissionId, plan.RunId)
        { StartRequestId = startId, ContinuationRequestId = continuationId, PredecessorExitReceiptId = continuation?.PredecessorExitReceiptId });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        long generation = reserved.Claim!.ExecutionVersion;
        ExecutionActivationKind kind = continuation?.Intent == ExecutionContinuationIntent.ApprovalContinuation ? ExecutionActivationKind.ApprovalResume : ExecutionActivationKind.Run;
        string? approvalId = kind == ExecutionActivationKind.ApprovalResume ? "approval" : null;
        ExecutionAdmissionWriteResult ready = await store.TryMarkAdmissionReadyAsync(new(Scope, "execution", reserved.Snapshot!.Record.Version, plan.AdmissionId, generation, plan.RunId, "thread")
        { StartRequestId = startId, ContinuationRequestId = continuationId, Kind = kind, ApprovalId = approvalId });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, ready.Outcome);
        ExecutionAdmissionWriteResult activated = await store.TryActivateAdmissionAsync(new(Scope, "execution", ready.Snapshot!.Record.Version, plan.AdmissionId, generation, plan.RunId, ExecutionAdmissionPhase.Ready, plan.ActivationId, "payload", "thread")
        { StartRequestId = startId, ContinuationRequestId = continuationId, Kind = kind, ApprovalId = approvalId });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, activated.Outcome);
        string delivery = approvalId is null ? plan.RunId : ExecutionContinuationRules.CreateApprovalResumeJobId(
            AgentExecutionActivationFence.FromReceipt(activated.Claim!.ActivationReceipt!), Scope.SessionId, Scope.AgentId, "thread");
        ExecutionAdmissionWriteResult entered = await store.TryEnterActivatedAdmissionAsync(new(Scope, "execution", activated.Snapshot!.Record.Version, plan.AdmissionId, generation, plan.RunId, plan.ActivationId, "payload", ExecutionActivationDeliveryKind.Job, delivery)
        { StartRequestId = startId, ContinuationRequestId = continuationId });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, entered.Outcome);
        ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(entered.Snapshot!);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.TryDispatchWorkAsync(new(fence, "runtime", ExecutionWorkKind.Runtime), () => { })).Outcome);
        string checkpoint = "checkpoint-" + plan.ActivationId;
        AgentExecutionReferences refs = entered.Snapshot!.References with
        { WorkflowCheckpointId = checkpoint, AssociationsComplete = true, ApprovalIds = approval ? ["approval"] : entered.Snapshot.References.ApprovalIds };
        ExecutionCheckpointBinding binding = new(checkpoint, "digest", "schema", plan.RunId, plan.ActivationId, "thread");
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.RegisterAuthorityReferencesAsync(new(fence, "runtime", refs, binding))).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.SettleWorkAsync(new(fence, "runtime", ExecutionWorkOutcome.Settled))).Outcome);
        current = (await store.GetAsync(Scope, "execution"))!;
        string exit = "exit-" + plan.ActivationId;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.BeginHandoffAsync(new(ExecutionBoundaryRules.CreateFence(current), exit))).Outcome);
        current = (await store.GetAsync(Scope, "execution"))!;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Updated, (await store.CommitBoundaryAsync(new(ExecutionBoundaryRules.CreateFence(current), exit,
            approval ? ExecutionExitClassification.WaitingForApproval : ExecutionExitClassification.Returned,
            binding, new(refs, []), approval ? new(ExecutionControlReferenceKind.Approval, "approval") : null))).Outcome);
    }


}
