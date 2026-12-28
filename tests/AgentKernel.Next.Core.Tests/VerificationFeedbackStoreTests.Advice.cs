using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class VerificationFeedbackStoreTests
{
    private static readonly ExecutionEvaluationAdvicePolicy AdvicePolicy = new(
        "independent-evidence", "1", "evaluate-stored-evidence", "synthetic", "advice-consent", "1");
    private static ExecutionIterationBudgetPolicy EnrolledAdvicePolicy => Policy with { EvaluationAdvicePolicy = AdvicePolicy };

    [Fact]
    public async Task Advice_ChargeReopensAndDoesNotChangeParentVersion_ExactRetryNeverWinsAgain()
    {
        using Fixture f = await AdviceFixtureAsync();
        AgentExecutionSnapshot before = (await f.Store.GetAsync(Scope, "execution"))!;
        EvaluationDispatchContext context = AdviceContext(before);
        var store = (IExecutionEvaluationAdviceStore)f.Store;
        var readiness = before.IterationBudget!.StorageReadiness;
        Assert.Equal(ExecutionIterationBudgetRules.AdviceStoreProtocol, store.EvaluationAdviceStoreDescriptor.Protocol);
        Assert.Equal(EvaluationAdviceWriteDisposition.Charged, await store.TryChargeOnceAsync(context, readiness));
        AgentExecutionSnapshot after = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(before.Record, after.Record);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
        Assert.Equal(ExecutionEvaluationAdviceState.Charged, after.IterationBudget!.EvaluationAdviceSlot!.State);
        Assert.Equal(2, after.IterationBudget.EvaluationAdviceSlot.Version);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget));
        var reopened = (IExecutionEvaluationAdviceStore)f.Reopen();
        Assert.Equal(EvaluationAdviceWriteDisposition.Existing, await reopened.TryChargeOnceAsync(context, readiness));
        Assert.Equal(EvaluationAdviceWriteDisposition.Conflict,
            await reopened.TryChargeOnceAsync(context with { ProjectionDigest = new string('B', 64) }, readiness));
        Assert.Equal(EvaluationAdviceWriteDisposition.Unavailable,
            await reopened.TryChargeOnceAsync(context with { Request = context.Request with { Scope = new("other", Scope.AgentId) } }, readiness));
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new(SessionId: Scope.SessionId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advice_ImmutableFinishedReceiptSurvivesReopenAndParentCas(bool unknown)
    {
        using Fixture f = await AdviceFixtureAsync();
        var before = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(before);
        var readiness = before.IterationBudget!.StorageReadiness;
        var store = (IExecutionEvaluationAdviceStore)f.Store;
        Assert.Equal(EvaluationAdviceWriteDisposition.Charged, await store.TryChargeOnceAsync(context, readiness));
        var charged = (await f.Store.GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!;
        var completed = AdviceCompletion(charged, unknown);
        Assert.Equal(EvaluationAdviceWriteDisposition.Finished, await store.TryFinishAsync(context, readiness, completed));
        var reopened = (IExecutionEvaluationAdviceStore)f.Reopen();
        Assert.Equal(EvaluationAdviceWriteDisposition.Existing, await reopened.TryFinishAsync(context, readiness, completed));
        Assert.Equal(EvaluationAdviceWriteDisposition.Conflict,
            await reopened.TryFinishAsync(context, readiness, completed with { DiagnosticCode = "changed" }));
        Assert.Equal(EvaluationAdviceWriteDisposition.Existing, await reopened.TryChargeOnceAsync(context, readiness));
        var snapshot = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(before.Record.Version, snapshot.Record.Version);
        Assert.Equal(JsonSerializer.Serialize(completed), JsonSerializer.Serialize(snapshot.IterationBudget!.EvaluationAdviceSlot));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.UpdateCasAsync(new(Scope, "execution", snapshot.Record.Version,
            snapshot.Record.LifecycleState, snapshot.References)));
        var continuation = await AdviceContinuationAsync(f.Store);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(continuation)).Outcome);
        await CloseCurrentAsync(f.Store);
        Assert.Equal(JsonSerializer.Serialize(completed),
            JsonSerializer.Serialize((await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot));
    }

    [Fact]
    public async Task Advice_ParentContinuationKeepsCharge_UnknownMaySettleButLaterBoundaryCannotSpendAgain()
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(current);
        var readiness = current.IterationBudget!.StorageReadiness;
        var store = (IExecutionEvaluationAdviceStore)f.Store;
        Assert.Equal(EvaluationAdviceWriteDisposition.Charged, await store.TryChargeOnceAsync(context, readiness));
        var charged = (await f.Store.GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!;
        var next = await AdviceContinuationAsync(f.Store);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, (await f.Store.TryBindContinuationAsync(next)).Outcome);
        Assert.Equal(JsonSerializer.Serialize(charged),
            JsonSerializer.Serialize((await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot));
        await CloseCurrentAsync(f.Store);
        current = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(JsonSerializer.Serialize(charged), JsonSerializer.Serialize(current.IterationBudget!.EvaluationAdviceSlot));
        Assert.Equal(17, ExecutionIterationBudgetRules.ReservedIterationSlots(current.IterationBudget));
        Assert.Equal(EvaluationAdviceWriteDisposition.Stale,
            await store.TryFinishAsync(context, readiness, AdviceCompletion(charged, false)));
        Assert.Equal(EvaluationAdviceWriteDisposition.Finished,
            await store.TryFinishAsync(context, readiness, AdviceCompletion(charged, true)));
        Assert.Equal(EvaluationAdviceWriteDisposition.SpentForAnotherBoundary,
            await store.TryChargeOnceAsync(AdviceContext(current), readiness));
    }

    [Theory]
    [InlineData("DeploymentEpoch")]
    [InlineData("StorageIdentity")]
    [InlineData("EvidenceRef")]
    [InlineData("Unverified")]
    public async Task Advice_RestoredOrUnprovenWriterCannotConsumeSlot(string mismatch)
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var readiness = current.IterationBudget!.StorageReadiness;
        readiness = mismatch switch
        {
            "DeploymentEpoch" => readiness with { DeploymentEpoch = "restored-generation" },
            "StorageIdentity" => readiness with { StorageIdentity = "other" },
            "EvidenceRef" => readiness with { EvidenceRef = "other" },
            _ => readiness with { Kind = ExecutionBudgetWriterReadinessKind.Unverified }
        };
        Assert.Equal(EvaluationAdviceWriteDisposition.Unavailable,
            await ((IExecutionEvaluationAdviceStore)f.Store).TryChargeOnceAsync(AdviceContext(current), readiness));
        Assert.Equal(ExecutionEvaluationAdviceState.Unused,
            (await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advice_ChargeCommitAcknowledgementLossHasOneDurableWinner(bool committed)
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(current);
        var backend = (FileSystemAgentStore)f.Store;
        backend.EvaluationAdviceStageObserver = stage => stage == (committed ? "charge.after_commit" : "charge.before_commit")
            ? Task.FromException(new IOException("simulated process loss")) : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() =>
            ((IExecutionEvaluationAdviceStore)backend).TryChargeOnceAsync(context, current.IterationBudget!.StorageReadiness));
        backend.EvaluationAdviceStageObserver = null;
        var reopened = f.Reopen();
        var slot = (await reopened.GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!;
        Assert.Equal(committed ? ExecutionEvaluationAdviceState.Charged : ExecutionEvaluationAdviceState.Unused, slot.State);
        Assert.Equal(current.Record.Version, (await reopened.GetAsync(Scope, "execution"))!.Record.Version);
        if (committed)
            Assert.Equal(EvaluationAdviceWriteDisposition.Existing,
                await ((IExecutionEvaluationAdviceStore)reopened).TryChargeOnceAsync(context, current.IterationBudget!.StorageReadiness));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advice_FinishAcknowledgementLossLeavesExactReceiptOrChargedWithoutAnotherDispatch(bool committed)
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(current);
        var readiness = current.IterationBudget!.StorageReadiness;
        var backend = (FileSystemAgentStore)f.Store;
        var store = (IExecutionEvaluationAdviceStore)backend;
        Assert.Equal(EvaluationAdviceWriteDisposition.Charged, await store.TryChargeOnceAsync(context, readiness));
        var charged = (await f.Store.GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!;
        var complete = AdviceCompletion(charged, false);
        backend.EvaluationAdviceStageObserver = stage => stage == (committed ? "finish.after_commit" : "finish.before_commit")
            ? Task.FromException(new IOException("simulated acknowledgement loss")) : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => store.TryFinishAsync(context, readiness, complete));
        backend.EvaluationAdviceStageObserver = null;
        var reopened = f.Reopen();
        var after = (await reopened.GetAsync(Scope, "execution"))!;
        Assert.Equal(current.Record.Version, after.Record.Version);
        Assert.Equal(JsonSerializer.Serialize(committed ? complete : charged),
            JsonSerializer.Serialize(after.IterationBudget!.EvaluationAdviceSlot));
        Assert.Equal(EvaluationAdviceWriteDisposition.Existing,
            await ((IExecutionEvaluationAdviceStore)reopened).TryChargeOnceAsync(context, readiness));
    }

    [Fact]
    public async Task Advice_CancelledBeforeChargeKeepsUnused_CancelledFinishKeepsCharged()
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(current);
        var readiness = current.IterationBudget!.StorageReadiness;
        var store = (IExecutionEvaluationAdviceStore)f.Store;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.TryChargeOnceAsync(context, readiness, cancelled.Token));
        Assert.Equal(ExecutionEvaluationAdviceRecord.Unused,
            (await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot);
        Assert.Equal(EvaluationAdviceWriteDisposition.Charged, await store.TryChargeOnceAsync(context, readiness));
        var charged = (await f.Store.GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.TryFinishAsync(context, readiness, AdviceCompletion(charged, false), cancelled.Token));
        Assert.Equal(ExecutionEvaluationAdviceState.Charged,
            (await f.Reopen().GetAsync(Scope, "execution"))!.IterationBudget!.EvaluationAdviceSlot!.State);
    }

    [Theory]
    [InlineData("missing-slot")]
    [InlineData("null-slot")]
    [InlineData("missing-state")]
    [InlineData("missing-version")]
    [InlineData("changed-version")]
    [InlineData("missing-policy")]
    [InlineData("unknown-member")]
    public async Task Advice_CorruptOrIncompleteDurableSlotCannotReopenAsUnused(string defect)
    {
        using Fixture f = await AdviceFixtureAsync();
        await f.ChangeStoredJsonAsync(json =>
        {
            var budget = json["IterationBudget"]!.AsObject();
            switch (defect)
            {
                case "missing-slot": budget.Remove("EvaluationAdviceSlot"); break;
                case "null-slot": budget["EvaluationAdviceSlot"] = null; break;
                case "missing-state": budget["EvaluationAdviceSlot"]!.AsObject().Remove("State"); break;
                case "missing-version": budget["EvaluationAdviceSlot"]!.AsObject().Remove("Version"); break;
                case "changed-version": budget["EvaluationAdviceSlot"]!["Version"] = 2; break;
                case "missing-policy": budget["Policy"]!.AsObject().Remove("EvaluationAdvicePolicy"); break;
                default: budget["EvaluationAdviceSlot"]!["UnknownField"] = 0; break;
            }
        });
        Exception? error = await Record.ExceptionAsync(() => f.Reopen().GetAsync(Scope, "execution"));
        Assert.True(error is JsonException or InvalidDataException, error?.ToString() ?? "Invalid slot reopened.");
    }

    [Fact]
    public async Task Advice_TwoProcessesCanAcknowledgeOnlyOneCharge()
    {
        using Fixture f = await AdviceFixtureAsync();
        var current = (await f.Store.GetAsync(Scope, "execution"))!;
        var context = AdviceContext(current);
        string[] results = await RaceAdviceProcessesAsync(f, context, current.IterationBudget!.StorageReadiness);
        Assert.Equal(new[] { "Charged", "Existing" }, results.Order(StringComparer.Ordinal).ToArray());
        var reopened = (await f.Reopen().GetAsync(Scope, "execution"))!;
        Assert.Equal(current.Record.Version, reopened.Record.Version);
        Assert.Equal(2, reopened.IterationBudget!.EvaluationAdviceSlot!.Version);
    }

    private static async Task<Fixture> AdviceFixtureAsync()
    {
        Fixture f = await Fixture.CreateAsync();
        var request = StartRequest(f.Store);
        request = request with
        {
            Schema = ExecutionIterationBudgetRules.GetStartSchema(EnrolledAdvicePolicy),
            BudgetBinding = request.BudgetBinding! with
            { PolicyFingerprint = ExecutionIterationBudgetRules.PolicyFingerprint(Scope, "execution", request.RequestId, EnrolledAdvicePolicy) },
            Payload = request.Payload with
            {
                RunRequest = request.Payload.RunRequest! with
                { Options = request.Payload.RunRequest.Options! with { ExecutionIterationBudget = EnrolledAdvicePolicy } }
            }
        };
        Assert.Equal(ExecutionStartWriteOutcome.Bound, (await f.Store.TryBindStartAsync(request)).Outcome);
        await CloseCurrentAsync(f.Store);
        return f;
    }

    private static EvaluationDispatchContext AdviceContext(AgentExecutionSnapshot snapshot)
    {
        var verification = ExecutionVerificationFeedbackRules.CreateRequest(snapshot)!;
        var context = new EvaluationDispatchContext(verification, "pending", new string('A', 64),
            new string('C', 64), snapshot.IterationBudget!.Environment.Runtime, AdvicePolicy);
        return context with { EvaluationId = ExecutionEvaluationAdviceRules.EvaluationId(
            verification, context.ManifestIdentity, context.ProjectionDigest, AdvicePolicy, context.Runtime) };
    }

    private static async Task<ExecutionContinuationBindRequest> AdviceContinuationAsync(IAgentExecutionIterationBudgetStore store)
    {
        var request = await FeedbackRequestAsync(store);
        return request with
        {
            Schema = ExecutionIterationBudgetRules.GetContinuationSchema(EnrolledAdvicePolicy),
            Payload = request.Payload with
            {
                RunRequest = request.Payload.RunRequest! with
                { Options = request.Payload.RunRequest.Options! with { ExecutionIterationBudget = EnrolledAdvicePolicy } }
            }
        };
    }

    private static ExecutionEvaluationAdviceRecord AdviceCompletion(ExecutionEvaluationAdviceRecord charged, bool unknown)
    {
        ExecutionEvaluationAdvice advice = new(ExecutionEvaluationAdviceConclusion.InsufficientInformation,
            [0], [ExecutionEvaluationGapKind.MissingEvidence]);
        return charged with
        {
            Version = 3, State = unknown ? ExecutionEvaluationAdviceState.Unknown : ExecutionEvaluationAdviceState.Recorded,
            Advice = unknown ? null : advice, FromModel = !unknown,
            AdviceDigest = unknown ? null : ExecutionEvaluationAdviceRules.AdviceDigest(advice, true),
            DiagnosticCode = unknown ? "evaluation_advice.outcome_unknown" : null,
            UpdatedAtUtc = charged.CreatedAtUtc.AddMilliseconds(1)
        };
    }

    private static async Task<string[]> RaceAdviceProcessesAsync(Fixture fixture, EvaluationDispatchContext context,
        ExecutionBudgetStorageReadiness readiness)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        string input = Path.Combine(fixture.Path, "advice-context.json"), writer = Path.Combine(fixture.Path, "advice-readiness.json");
        await File.WriteAllTextAsync(input, JsonSerializer.Serialize(context));
        await File.WriteAllTextAsync(writer, JsonSerializer.Serialize(readiness));
        using Process a = Start();
        using Process b = Start();
        try
        {
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            string errors = await a.StandardError.ReadToEndAsync() + await b.StandardError.ReadToEndAsync();
            Assert.True(a.ExitCode == 0 && b.ExitCode == 0, errors);
            return [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }

        Process Start()
        {
            ProcessStartInfo start = new("dotnet")
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { helper, fixture.Path, "advice-probe", "advice-charge", input, writer }) start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }
    }
}
