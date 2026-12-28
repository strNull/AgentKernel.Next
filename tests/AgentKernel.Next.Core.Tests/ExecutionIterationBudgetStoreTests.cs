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

public sealed class ExecutionIterationBudgetStoreTests
{
    private static readonly AgentExecutionScope Scope = new("boundary-session", "boundary-agent");
    private static readonly ExecutionIterationBudgetPolicy Policy = new(24, "test.authorization", "v1");
    private static AgentProfile Agent => AgentProfile.CreateBasic(Scope.AgentId, "Agent", "System",
        new(MaxToolIterations: 8));

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task EnrollmentAndExactRetry_AreOneAtomicVersionAndReservation_AcrossReopen(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest request = StartRequest(f.Store);
        ExecutionStartWriteResult bound = await f.Store.TryBindStartAsync(request);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, bound.Outcome);
        Assert.Equal(2, bound.Snapshot!.Record.Version);
        Assert.Equal(8, Assert.Single(bound.Snapshot.IterationBudget!.Reservations).AllocatedIterationSlots);
        IAgentExecutionIterationBudgetStore reopened = f.Reopen();
        Assert.Equal(f.Store.BudgetStoreDescriptor, reopened.BudgetStoreDescriptor);
        Assert.DoesNotContain(f.Path, reopened.BudgetStoreDescriptor.StorageIdentity, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ExecutionIterationBudgetRules.StoreProtocol, reopened.BudgetStoreDescriptor.Protocol);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await reopened.TryBindStartAsync(request)).Outcome);
        AgentExecutionSnapshot actual = (await reopened.GetAsync(Scope, "execution"))!;
        Assert.Equal(JsonSerializer.Serialize(bound.Snapshot), JsonSerializer.Serialize(actual));
        Assert.Equal(ExecutionStartWriteOutcome.Conflict,
            (await reopened.TryBindStartAsync(request with { ExpectedExecutionVersion = 2 })).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.NotFound,
            (await reopened.TryBindStartAsync(request with { Scope = new("other", Scope.AgentId) })).Outcome);
        Assert.Null(await reopened.GetAsync(new("other", Scope.AgentId), "execution"));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ManualAndAutomaticRunsChargeFullReservation_ApprovalAndRetriesDoNot(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await CloseCurrentAsync(f.Store, approval: true);
        ExecutionContinuationBindRequest approval = await ContinuationRequestAsync(f.Store, "approval-resume", ExecutionContinuationIntent.ApprovalContinuation);
        ExecutionContinuationWriteResult approved = await f.Store.TryBindContinuationAsync(approval);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, approved.Outcome);
        Assert.Single(approved.Snapshot!.IterationBudget!.Reservations);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(approval)).Outcome);
        await CloseCurrentAsync(f.Store);

        ExecutionContinuationBindRequest manual = await ContinuationRequestAsync(f.Store, "manual", ExecutionContinuationIntent.NormalResume);
        Assert.Null(manual.Payload.RunRequest!.Options!.ExecutionIterationBudget);
        ExecutionContinuationWriteResult manualResult = await f.Store.TryBindContinuationAsync(manual);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, manualResult.Outcome);
        Assert.Equal(manual.ExpectedExecutionVersion + 1, manualResult.Snapshot!.Record.Version);
        Assert.Equal(16, manualResult.Snapshot.IterationBudget!.Reservations.Sum(r => r.AllocatedIterationSlots));
        await CloseCurrentAsync(f.Store);

        ExecutionContinuationBindRequest automatic = await ContinuationRequestAsync(f.Store, "automatic", ExecutionContinuationIntent.BudgetSegment);
        ExecutionContinuationWriteResult automaticResult = await f.Store.TryBindContinuationAsync(automatic);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, automaticResult.Outcome);
        Assert.Equal(automatic.ExpectedExecutionVersion + 1, automaticResult.Snapshot!.Record.Version);
        Assert.Equal(24, automaticResult.Snapshot.IterationBudget!.Reservations.Sum(r => r.AllocatedIterationSlots));
        Assert.Equal(ExecutionBudgetActivationOrigin.BudgetSegment, automaticResult.Snapshot.IterationBudget.Reservations[^1].SourceKind);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, (await f.Reopen().TryBindContinuationAsync(automatic)).Outcome);
        await CloseCurrentAsync(f.Store);

        ExecutionContinuationBindRequest fourth = await ContinuationRequestAsync(f.Store, "fourth", ExecutionContinuationIntent.NormalResume);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Store.TryBindContinuationAsync(fourth)).Outcome);
        AgentExecutionSnapshot final = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(fourth.ExpectedExecutionVersion, final.Record.Version);
        Assert.Equal(3, final.IterationBudget!.Reservations.Count);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ConcurrentSameAndDifferentRequests_CannotDuplicateBudgetDebit(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest initial = StartRequest(f.Store);
        ExecutionStartWriteResult[] start = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindStartAsync(initial)),
            Task.Run(() => f.Reopen().TryBindStartAsync(initial)));
        Assert.Single(start, x => x.Outcome == ExecutionStartWriteOutcome.Bound);
        Assert.Single(start, x => x.Outcome == ExecutionStartWriteOutcome.Idempotent);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest manual = await ContinuationRequestAsync(f.Store, "manual", ExecutionContinuationIntent.NormalResume);
        ExecutionContinuationBindRequest automatic = await ContinuationRequestAsync(f.Store, "automatic", ExecutionContinuationIntent.BudgetSegment);
        ExecutionContinuationWriteResult[] race = await Task.WhenAll(
            Task.Run(() => f.Store.TryBindContinuationAsync(manual)),
            Task.Run(() => f.Reopen().TryBindContinuationAsync(automatic)));
        Assert.Single(race, x => x.Outcome == ExecutionContinuationWriteOutcome.Bound);
        Assert.Single(race, x => x.Outcome == ExecutionContinuationWriteOutcome.Conflict);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Single(snapshot.Continuations);
        Assert.Equal(2, snapshot.IterationBudget!.Reservations.Count);
        Assert.Equal(manual.ExpectedExecutionVersion + 1, snapshot.Record.Version);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ActualStoreIdentityAndEnrollment_CannotBeBypassedThroughOldBindEntry(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest start = StartRequest(f.Store);
        ExecutionStartBindRequest wrongStore = start with { BudgetBinding = start.BudgetBinding! with
        { StorageReadiness = start.BudgetBinding.StorageReadiness with { StorageIdentity = "unrelated-store" } } };
        Assert.Equal(ExecutionStartWriteOutcome.Conflict, (await f.Store.TryBindStartAsync(wrongStore)).Outcome);
        AgentExecutionSnapshot untouched = (await f.Store.GetAsync(Scope, "execution"))!;
        Assert.Equal(1, untouched.Record.Version);
        Assert.Null(untouched.Start);
        Assert.Null(untouched.IterationBudget);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(start)).Outcome);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest next = await ContinuationRequestAsync(f.Store, "manual", ExecutionContinuationIntent.NormalResume);
        ExecutionContinuationBindRequest wrongContinuationStore = next with { BudgetBinding = next.BudgetBinding! with
        { StorageReadiness = next.BudgetBinding.StorageReadiness with { StorageIdentity = "unrelated-store" } } };
        ExecutionContinuationBindRequest changedPolicy = next with { Payload = next.Payload with
        { RunRequest = next.Payload.RunRequest! with { Options = next.Payload.RunRequest.Options! with
        { ExecutionIterationBudget = Policy with { MaxTotalIterationSlots = 100 } } } } };
        foreach (ExecutionContinuationBindRequest invalid in new[]
        {
            next with { BudgetBinding = null, Schema = "legacy-schema" }, wrongContinuationStore, changedPolicy,
            next with { ExpectedExecutionVersion = next.ExpectedExecutionVersion - 1 }
        })
            Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, (await f.Store.TryBindContinuationAsync(invalid)).Outcome);
        AgentExecutionSnapshot current = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(next.ExpectedExecutionVersion, current.Record.Version);
        Assert.Empty(current.Continuations);
        Assert.Single(current.IterationBudget!.Reservations);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task LegacyStartRemainsUnenrolled_AndCannotBeRetrofitted(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest enrolled = StartRequest(f.Store);
        ExecutionStartBindRequest legacy = enrolled with
        {
            Schema = "legacy-start", BudgetBinding = null,
            Payload = enrolled.Payload with { RunRequest = enrolled.Payload.RunRequest! with
            { Options = enrolled.Payload.RunRequest.Options! with { ExecutionIterationBudget = null } } }
        };
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(legacy)).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.Idempotent, (await f.Reopen().TryBindStartAsync(legacy)).Outcome);
        Assert.Equal(ExecutionStartWriteOutcome.Conflict, (await f.Store.TryBindStartAsync(enrolled)).Outcome);
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Null(snapshot.IterationBudget);
        Assert.DoesNotContain("IterationBudget", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.Empty((await f.Store.ListOptedInExecutionsAsync(new(Scope))).ExecutionIds);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ScopedPaginationAdvancesAcrossLegacyRows_AndUsesOrdinalIdentityOrder(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        string[] ids = ["a-legacy", "b-budget", "c-legacy", "d-budget", "\U00010000-budget", "\uE000-budget"];
        foreach (string id in ids)
        {
            await f.Store.CreateAsync(new(Scope, id, "goal", "thread-" + id));
            if (id.EndsWith("budget", StringComparison.Ordinal))
                Assert.Equal(ExecutionStartWriteOutcome.Bound,
                    (await f.Store.TryBindStartAsync(StartRequest(f.Store, id))).Outcome);
        }
        AgentExecutionScope other = new("other-session", Scope.AgentId);
        await f.Store.CreateAsync(new(other, "foreign", "goal", "foreign-thread"));
        List<string> observed = new();
        string? cursor = null;
        int pages = 0;
        do
        {
            ExecutionBudgetExecutionPage page = await f.Reopen().ListOptedInExecutionsAsync(new(Scope, cursor, 1));
            observed.AddRange(page.ExecutionIds);
            Assert.True(page.NextCursor is null || cursor is null || StringComparer.Ordinal.Compare(page.NextCursor, cursor) > 0);
            cursor = page.NextCursor;
            Assert.True(++pages <= ids.Length + 1);
        } while (cursor is not null);
        Assert.Equal(ids.Where(id => id.EndsWith("budget", StringComparison.Ordinal)).Order(StringComparer.Ordinal), observed);
        Assert.Empty((await f.Store.ListOptedInExecutionsAsync(new(other))).ExecutionIds);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Store.ListOptedInExecutionsAsync(new(Scope, Take: 1001)));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task MissingNewFormatBudgetState_FailsDiscovery_InsteadOfBecomingLegacy(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await f.RemoveBudgetStateAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Reopen().ListOptedInExecutionsAsync(new(Scope)));
    }

    [Theory]
    [InlineData("sqlite", "schema")]
    [InlineData("file", "schema")]
    [InlineData("sqlite", "reservation")]
    [InlineData("file", "reservation")]
    public async Task MalformedDurableBudget_FailsDiscoveryWithoutLegacyFallback(string backend, string corruption)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(StartRequest(f.Store))).Outcome);
        await f.ChangeStoredJsonAsync(json =>
        {
            JsonObject budget = json["IterationBudget"]!.AsObject();
            if (corruption == "schema") budget["Schema"] = "unrecognized-budget-format";
            else budget["Reservations"]![0]!["AllocatedIterationSlots"] = 0;
        });
        await Assert.ThrowsAsync<JsonException>(() => f.Reopen().ListOptedInExecutionsAsync(new(Scope)));
    }

    [Fact]
    public void MemoryRuntimeWrapper_ExposesSameStableCapability_WithoutSharingUnrelatedStoreIdentity()
    {
        IAgentExecutionIterationBudgetStore first = new InMemoryAgentRuntimeStore();
        IAgentExecutionIterationBudgetStore second = new InMemoryAgentRuntimeStore();
        Assert.Equal(first.BudgetStoreDescriptor, first.BudgetStoreDescriptor);
        Assert.NotEqual(first.BudgetStoreDescriptor.StorageIdentity, second.BudgetStoreDescriptor.StorageIdentity);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task DurableStores_RealCrossProcessEnrollmentAndManualAutomaticRaces_CommitOneDebit(string backend)
    {
        using Fixture f = await Fixture.CreateAsync(backend);
        ExecutionStartBindRequest first = StartRequest(f.Store);
        ExecutionStartBindRequest second = first with
        {
            RequestId = "other-start", Fingerprint = "other-fingerprint",
            Payload = first.Payload with { JobId = "other-start" },
            BudgetBinding = first.BudgetBinding! with
            {
                PolicyFingerprint = ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", "other-start", Policy),
                RealControl = first.BudgetBinding.RealControl with { SourceRequestId = "other-start" }
            }
        };
        await RaceProcessesAsync(f, first, second, "start");
        Assert.Single((await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.Reservations);
        await CloseCurrentAsync(f.Store);
        ExecutionContinuationBindRequest manual = await ContinuationRequestAsync(f.Store, "manual", ExecutionContinuationIntent.NormalResume);
        ExecutionContinuationBindRequest automatic = await ContinuationRequestAsync(f.Store, "automatic", ExecutionContinuationIntent.BudgetSegment);
        await RaceProcessesAsync(f, manual, automatic, "continuation");
        AgentExecutionSnapshot snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(2, snapshot.IterationBudget!.Reservations.Count);
        Assert.Single(snapshot.Continuations);
        Assert.Equal(manual.ExpectedExecutionVersion + 1, snapshot.Record.Version);
    }

    private static async Task RaceProcessesAsync<T>(Fixture fixture, T first, T second, string kind)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(System.IO.Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        string firstPath = System.IO.Path.Combine(fixture.Path, "probe-a.json");
        string secondPath = System.IO.Path.Combine(fixture.Path, "probe-b.json");
        JsonSerializerOptions probeOptions = new();
        probeOptions.Converters.Add(new ExecutionContinuationPayloadConverter());
        await File.WriteAllTextAsync(firstPath, JsonSerializer.Serialize(first, probeOptions));
        await File.WriteAllTextAsync(secondPath, JsonSerializer.Serialize(second, probeOptions));
        using Process a = StartProcess(helper, fixture.Path, firstPath, kind, fixture.Backend);
        using Process b = StartProcess(helper, fixture.Path, secondPath, kind, fixture.Backend);
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            await AssertReadyAsync(a);
            await AssertReadyAsync(b);
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(a.ExitCode == 0, await a.StandardError.ReadToEndAsync());
            Assert.True(b.ExitCode == 0, await b.StandardError.ReadToEndAsync());
            string[] results = [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(results, r => r == "Bound");
            Assert.Single(results, r => r == "Conflict");
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }
    }

    private static async Task AssertReadyAsync(Process process)
    {
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        string error = line is null ? await process.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20)) : string.Empty;
        Assert.True(line == "READY", "Budget process failed before barrier: " + error);
    }

    private static Process StartProcess(string helper, string path, string requestPath, string kind, string backend)
    {
        ProcessStartInfo start = new("dotnet")
        { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { helper, path, "budget-probe", "budget-bind", requestPath, kind, backend }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private static ExecutionStartBindRequest StartRequest(IAgentExecutionIterationBudgetStore store, string id = "execution")
    {
        string requestId = "start-" + id, runId = "run-" + id;
        ExecutionBudgetBinding binding = new(ExecutionIterationBudgetRules.PolicyFingerprint(Scope, id, requestId, Policy),
            new(ExecutionIterationBudgetRules.AgentProfileIdentity(Agent), new("test", "model", "capability", "model-v1", "runtime-v1"),
                "goal", "goal-v1", "permission-v1", "environment-v1"),
            new(requestId, runId, "control", "control-v1", "chain-v1"),
            new(store.BudgetStoreDescriptor.StorageIdentity, "deployment-v1", "test.isolated", ExecutionBudgetWriterReadinessKind.IsolatedNewStore));
        return new(requestId, Scope, id, 1, "fingerprint-" + requestId, ExecutionIterationBudgetRules.StartSchema,
            new("admission-" + id, "activation-" + id, runId) { ActivationPayloadIdentity = "payload" },
            new(requestId, AgentRunJobKind.Run, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "start"), "thread" + (id == "execution" ? "" : "-" + id),
                    Options: new(RunId: runId) { GoalContinuity = new(), ExecutionIterationBudget = Policy }))) { BudgetBinding = binding };
    }

    private static async Task<ExecutionContinuationBindRequest> ContinuationRequestAsync(
        IAgentExecutionIterationBudgetStore store, string requestId, ExecutionContinuationIntent intent)
    {
        AgentExecutionSnapshot snapshot = (await store.GetAsync(Scope, "execution"))!;
        ExecutionIterationBudgetState budget = snapshot.IterationBudget!;
        bool approval = intent == ExecutionContinuationIntent.ApprovalContinuation;
        bool automatic = intent == ExecutionContinuationIntent.BudgetSegment;
        if (automatic) requestId = ExecutionIterationBudgetRules.CreateSegmentRequestId(
            Scope, "execution", budget.PolicyFingerprint, snapshot.AcceptedExitReceipt!.ExitReceiptId);
        string runId = approval ? snapshot.Admission!.RunId : "run-" + requestId;
        ExecutionBudgetBinding binding = new(budget.PolicyFingerprint, budget.Environment,
            approval || automatic ? budget.Reservations[^1].RealControl : new(requestId, runId, "control-" + requestId, "v1", "chain-" + requestId),
            budget.StorageReadiness)
        { PredecessorObservationFingerprints = automatic ? [new string('a', 64)] : [] };
        return new(requestId, Scope, "execution", snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            "fingerprint-" + requestId, ExecutionIterationBudgetRules.ContinuationSchema, intent,
            new("admission-" + requestId, "activation-" + requestId, runId) { ActivationPayloadIdentity = "payload" },
            approval ? new(requestId, AgentRunJobKind.ResumeApproval, Agent,
                ApprovalResumeRequest: new(Scope.SessionId, "thread", "approval", ApprovalDecisionKind.Approved))
            : new(requestId, AgentRunJobKind.Run, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), "thread",
                    Options: new(RunId: runId) { GoalContinuity = new() }))) { BudgetBinding = binding };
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

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "budget-store-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _backend;
        public string Backend => _backend;
        public IAgentExecutionIterationBudgetStore Store { get; }
        private Fixture(string backend) { _backend = backend; Directory.CreateDirectory(Path); Store = Reopen(); }
        public IAgentExecutionIterationBudgetStore Reopen() => _backend switch
        { "memory" => Store ?? new InMemoryAgentExecutionStore(), "sqlite" => new SqliteAgentStore(System.IO.Path.Combine(Path, "store.db")), _ => new FileSystemAgentStore(Path) };
        public static async Task<Fixture> CreateAsync(string backend)
        {
            Fixture fixture = new(backend);
            await fixture.Store.CreateAsync(new(Scope, "execution", "goal", "thread"));
            return fixture;
        }
        public Task RemoveBudgetStateAsync() => ChangeStoredJsonAsync(json => json.Remove("IterationBudget"));
        public async Task ChangeStoredJsonAsync(Action<JsonObject> change)
        {
            JsonObject json = JsonSerializer.SerializeToNode((await Store.GetAsync(Scope, "execution"))!)!.AsObject();
            change(json);
            if (_backend == "file")
            {
                string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("execution")));
                string path = System.IO.Path.Combine(Path, "agent-executions", digest + ".json");
                Assert.True(File.Exists(path));
                await File.WriteAllTextAsync(path, json.ToJsonString());
            }
            else
            {
                await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = System.IO.Path.Combine(Path, "store.db"), Pooling = false }.ToString());
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "UPDATE agent_executions SET json=$json WHERE execution_id='execution'";
                command.Parameters.AddWithValue("$json", json.ToJsonString());
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
        }
        public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(Path, true); }
    }
}
