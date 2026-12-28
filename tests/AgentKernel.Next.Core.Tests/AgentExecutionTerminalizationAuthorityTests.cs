using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using static AgentKernel.Next.Core.Tests.TerminalizationFixture;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Only the ephemeral authority view is faulted. The fixture's durable history remains
/// the real managed runtime's output, and every baseline must pass before testing a fault.</summary>
public sealed class AgentExecutionTerminalizationAuthorityTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("id")]
    [InlineData("session")]
    [InlineData("thread")]
    [InlineData("agent")]
    [InlineData("run")]
    [InlineData("content")]
    public async Task ExactCheckpoint_IsRequired_NotLatestOrSimilarContent(string fault)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory");
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        WorkflowCheckpoint checkpoint = view.Checkpoint!;
        WorkflowCheckpoint? changed = fault switch
        {
            "missing" => null,
            "id" => checkpoint with { CheckpointId = "other" },
            "session" => checkpoint with { SessionId = "other" },
            "thread" => checkpoint with { ThreadId = "other" },
            "agent" => checkpoint with { AgentId = "other" },
            "run" => checkpoint with { Metadata = new Dictionary<string, string>(checkpoint.Metadata!)
                { [OrchestrationEventMetadataKeys.RunId] = "other" } },
            _ => checkpoint with { Iteration = checkpoint.Iteration + 1 }
        };
        await RejectWithoutWriteAsync(f, snapshot, view with { Checkpoint = changed }, AgentExecutionTerminalizationDisposition.Unknown);
    }

    [Theory]
    [InlineData("job")]
    [InlineData("approval")]
    [InlineData("tool")]
    public async Task QueryAtCap_IsUnknown_NotAnEmptyOrCompleteObservation(string authority)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [HighToolId, LowToolId]);
        await f.RunToExitAsync();
        await f.DecideAndContinueAsync(ApprovalDecisionKind.Approved);
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        ExecutionTerminalizationAuthorityView capped = authority switch
        {
            "job" => view with { Jobs = Enumerable.Repeat(view.Jobs[0], ExecutionTerminalizationValidator.QueryLimit).ToArray() },
            "approval" => view with { Approvals = Enumerable.Repeat(view.Approvals[0], ExecutionTerminalizationValidator.QueryLimit).ToArray() },
            _ => view with { Tools = Enumerable.Repeat(view.Tools[0], ExecutionTerminalizationValidator.QueryLimit).ToArray() }
        };
        await RejectWithoutWriteAsync(f, snapshot, capped, AgentExecutionTerminalizationDisposition.Unknown);
    }

    [Theory]
    [InlineData("queued", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("running", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("cancel-request", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("suspend-request", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("future-lease", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("expired-lease", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("retry", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("owner", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("attempt", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("completed-at", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("kind", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("scope", AgentExecutionTerminalizationDisposition.Unknown)]
    public async Task JobStatusAlone_DoesNotProveDeliveryQuiescent(string fault,
        AgentExecutionTerminalizationDisposition expected)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory");
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        AgentRunJobDescriptor job = Assert.Single(view.Jobs);
        AgentRunJobDescriptor changed = fault switch
        {
            "queued" => job with { Status = AgentRunJobStatus.Queued },
            "running" => job with { Status = AgentRunJobStatus.Running },
            "cancel-request" => job with { Status = AgentRunJobStatus.CancelRequested },
            "suspend-request" => job with { Status = AgentRunJobStatus.SuspendRequested },
            "future-lease" => job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5) },
            "expired-lease" => job with { LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(-5) },
            "retry" => job with { NextAttemptAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) },
            "owner" => job with { OwnerId = null },
            "attempt" => job with { Attempt = 0 },
            "completed-at" => job with { CompletedAtUtc = null },
            "kind" => job with { Kind = AgentRunJobKind.ResumeApproval },
            _ => job with { AgentId = "other" }
        };
        await RejectWithoutWriteAsync(f, snapshot, view with { Jobs = [changed] }, expected);
    }

    [Theory]
    [InlineData("job-missing")]
    [InlineData("job-extra")]
    [InlineData("tool-missing")]
    [InlineData("tool-extra")]
    [InlineData("tool-duplicate")]
    public async Task OriginalAuthorityQueryAndSeal_MustMatchExactly(string fault)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [LowToolId]);
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        ToolExecutionState tool = Assert.Single(view.Tools);
        ExecutionTerminalizationAuthorityView changed = fault switch
        {
            "job-missing" => view with { Jobs = [] },
            "job-extra" => view with { Jobs = [.. view.Jobs, view.Jobs[0] with { JobId = "orphan" }] },
            "tool-missing" => view with { Tools = [] },
            "tool-extra" => view with { Tools = [tool, tool with { Preparation = tool.Preparation with { ExecutionId = "orphan" } }] },
            _ => view with { Tools = [tool, tool] }
        };
        await RejectWithoutWriteAsync(f, snapshot, changed, AgentExecutionTerminalizationDisposition.Unknown);
    }

    [Fact]
    public async Task SealedEvidenceReferences_WithoutOriginalReader_AreUnknown()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory");
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        RunExitReceipt exit = snapshot.AcceptedExitReceipt!;
        RunExitReceipt changed = exit with { AuthoritySeal = exit.AuthoritySeal with
            { References = exit.AuthoritySeal.References with { EvidenceIds = ["execution-evidence"] } } };
        AgentExecutionSnapshot unobservable = ReplaceLatest(snapshot, changed) with
            { References = snapshot.References with { EvidenceIds = ["execution-evidence"] } };
        await RejectWithoutWriteAsync(f, unobservable, view, AgentExecutionTerminalizationDisposition.Unknown);
    }

    [Theory]
    [InlineData("pending", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("no-continuation", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("claimed", AgentExecutionTerminalizationDisposition.NeedStop)]
    [InlineData("no-applied-time", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("claim-id", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("claim-run", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("claim-scope", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("decision-id", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData("unknown-protocol", AgentExecutionTerminalizationDisposition.Unknown)]
    public async Task ApprovedDecision_DoesNotReplaceExactAppliedClaim(string fault,
        AgentExecutionTerminalizationDisposition expected)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [HighToolId]);
        await f.RunToExitAsync();
        await f.DecideAndContinueAsync(ApprovalDecisionKind.Approved);
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        ExecutionTerminalizationApprovalAuthority approval = Assert.Single(view.Approvals);
        ExecutionTerminalizationApprovalAuthority changed = fault switch
        {
            "pending" => approval with { Resolution = null },
            "no-continuation" => approval with { Continuation = null },
            "claimed" => approval with { Continuation = approval.Continuation! with { State = ApprovalContinuationState.Claimed } },
            "no-applied-time" => approval with { Continuation = approval.Continuation! with { AppliedAtUtc = null } },
            "claim-id" => approval with { Continuation = approval.Continuation! with { ClaimId = "other" } },
            "claim-run" => approval with { Continuation = approval.Continuation! with { SourceRunId = "other" } },
            "claim-scope" => approval with { Continuation = approval.Continuation! with { SessionId = "other" } },
            "decision-id" => approval with { Resolution = approval.Resolution! with { ApprovalId = "other" } },
            _ => approval with { Resolution = approval.Resolution! with { Metadata =
                new Dictionary<string, string> { [ApprovalMetadataKeys.ContinuationProtocol] = "future-protocol" } } }
        };
        await RejectWithoutWriteAsync(f, snapshot, view with { Approvals = [changed] }, expected);
    }

    [Fact]
    public async Task DenialWithoutManagedCompletionProvenance_CannotCloseExecution()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [HighToolId, LowToolId]);
        await f.RunToExitAsync();
        await f.DecideAndContinueAsync(ApprovalDecisionKind.Rejected);
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        await RejectWithoutWriteAsync(f, snapshot with { Continuations = [] }, view,
            AgentExecutionTerminalizationDisposition.NeedStop);
        Assert.Null(Assert.Single(view.Approvals).Continuation);
        Assert.DoesNotContain(view.Tools, t => t.Preparation.ToolId == HighToolId);
    }

    [Theory]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "unknown", AgentExecutionTerminalizationDisposition.NeedReconciliation)]
    [InlineData(AgentExecutionTerminalOutcome.Failed, "unknown", AgentExecutionTerminalizationDisposition.NeedReconciliation)]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "prepared", AgentExecutionTerminalizationDisposition.NeedReconciliation)]
    [InlineData(AgentExecutionTerminalOutcome.Failed, "started", AgentExecutionTerminalizationDisposition.NeedReconciliation)]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "missing-result", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "scope", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "run", AgentExecutionTerminalizationDisposition.Unknown)]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, "call", AgentExecutionTerminalizationDisposition.Unknown)]
    public async Task ToolEffectAuthority_IsSeparateFromHostOutcome(AgentExecutionTerminalOutcome outcome, string fault,
        AgentExecutionTerminalizationDisposition expected)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [LowToolId]);
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        ToolExecutionState tool = Assert.Single(view.Tools);
        ToolExecutionState changed = fault switch
        {
            "unknown" => tool with { EffectKnowledge = ToolEffectKnowledge.Unknown },
            "prepared" => tool with { Lifecycle = ToolExecutionLifecycleState.Prepared },
            "started" => tool with { Lifecycle = ToolExecutionLifecycleState.Started },
            "missing-result" => tool with { Result = null },
            "scope" => tool with { Preparation = tool.Preparation with { AgentId = "other" } },
            "run" => tool with { Preparation = tool.Preparation with { RunId = "other" } },
            _ => tool with { Result = tool.Result! with { CallId = "other" } }
        };
        await RejectWithoutWriteAsync(f, snapshot, view with { Tools = [changed] }, expected, outcome);
    }

    [Fact]
    public async Task KnownNotExecuted_IsNotMistakenForUnknownOrGoalFailure()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory", [LowToolId]);
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        ToolExecutionState tool = Assert.Single(view.Tools);
        ToolExecutionState known = tool with
        {
            EffectKnowledge = ToolEffectKnowledge.KnownNotExecuted, StartClaimId = null,
            StartedAtUtc = null, Result = tool.Result! with { Success = false }
        };
        AgentExecutionTerminalizationResult result = await ExecutionTerminalizationValidator.EvaluateAsync(
            snapshot, f.Request(snapshot), view with { Tools = [known] }, default);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Committed, result.Disposition);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    [Theory]
    [InlineData("entry-fingerprint")]
    [InlineData("generation")]
    [InlineData("duplicate-exit")]
    [InlineData("unsealed")]
    [InlineData("blocking-reference")]
    [InlineData("missing-binding")]
    public async Task LatestAcceptedBoundary_MustRemainExactAndSealed(string fault)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory");
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        RunExitReceipt exit = snapshot.AcceptedExitReceipt!;
        RunExitReceipt changed = fault switch
        {
            "entry-fingerprint" => exit with { EntryFingerprint = "other" },
            "generation" => exit with { AdmissionGeneration = exit.AdmissionGeneration + 1 },
            "unsealed" => exit with { AuthoritySeal = exit.AuthoritySeal with
                { References = exit.AuthoritySeal.References with { AssociationsComplete = false } } },
            "blocking-reference" => exit with { AuthoritySeal = exit.AuthoritySeal with { BlockingReferenceIds = ["blocked"] } },
            "missing-binding" => exit with { CheckpointBinding = null },
            _ => exit
        };
        AgentExecutionSnapshot invalid = ReplaceLatest(snapshot, changed);
        if (fault == "duplicate-exit") invalid = invalid with { ExitReceipts = [.. invalid.ExitReceipts, exit] };
        await RejectWithoutWriteAsync(f, invalid, view, AgentExecutionTerminalizationDisposition.Unknown);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("time")]
    [InlineData("lifecycle")]
    [InlineData("exit")]
    [InlineData("receipt-history")]
    public async Task HistoricalReceipt_DoesNotMaskAggregateCorruption(string fault)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("memory");
        await f.RunToExitAsync();
        (AgentExecutionSnapshot snapshot, ExecutionTerminalizationAuthorityView view) = await BaselineAsync(f);
        AgentExecutionTerminalizationRequest request = f.Request(snapshot);
        AgentExecutionSnapshot committed = (await ExecutionTerminalizationValidator.EvaluateAsync(snapshot, request, view, default)).Snapshot!;
        AgentExecutionSnapshot invalid = fault switch
        {
            "version" => committed with { Record = committed.Record with { Version = committed.Record.Version + 1 } },
            "time" => committed with { Terminalization = committed.Terminalization! with { CommittedAt = DateTimeOffset.MinValue } },
            "lifecycle" => committed with { Record = committed.Record with { LifecycleState = AgentExecutionLifecycleState.Active } },
            "exit" => committed with { AcceptedExitReceipt = committed.AcceptedExitReceipt! with { ExitReceiptId = "other" } },
            _ => committed with { ExitReceipts = [] }
        };
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown,
            ExecutionTerminalizationValidator.EvaluateExisting(invalid, request)!.Disposition);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    private static AgentExecutionSnapshot ReplaceLatest(AgentExecutionSnapshot snapshot, RunExitReceipt exit) => snapshot with
    {
        AcceptedExitReceipt = exit,
        ExitReceipts = snapshot.ExitReceipts.Select(e => e.ExitReceiptId == snapshot.AcceptedExitReceipt!.ExitReceiptId ? exit : e).ToArray(),
        Admission = snapshot.Admission! with { Boundary = snapshot.Admission.Boundary! with { ExitReceipt = exit } }
    };

    private static async Task<(AgentExecutionSnapshot Snapshot, ExecutionTerminalizationAuthorityView View)> BaselineAsync(TerminalizationFixture f)
    {
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        WorkflowCheckpoint? checkpoint = await f.Kernel.ThreadStateStore.GetCheckpointAsync(snapshot.AcceptedExitReceipt!.CheckpointBinding!.CheckpointId);
        IReadOnlyList<AgentRunJobDescriptor> jobs = await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId, Take: 1000));
        Dictionary<string, AgentRunResult?> results = [];
        foreach (AgentRunJobDescriptor job in jobs) results.Add(job.JobId, await f.Jobs.GetResultAsync(job.JobId));
        List<ExecutionTerminalizationApprovalAuthority> approvals = [];
        foreach (ApprovalRequest approval in await f.Kernel.ApprovalStore.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId, Take: 1000)))
            approvals.Add(new(approval, await f.Kernel.ApprovalStore.GetResolutionAsync(approval.ApprovalId),
                await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId)));
        IReadOnlyList<ToolExecutionState> tools = await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId, Take: 1000));
        ExecutionTerminalizationAuthorityView view = new(checkpoint, jobs, results, approvals, tools);
        AgentExecutionTerminalizationResult baseline = await ExecutionTerminalizationValidator.EvaluateAsync(snapshot, f.Request(snapshot), view, default);
        Assert.True(baseline.Disposition == AgentExecutionTerminalizationDisposition.Committed, string.Join(",", baseline.Issues));
        return (snapshot, view);
    }

    private static async Task RejectWithoutWriteAsync(TerminalizationFixture f, AgentExecutionSnapshot snapshot,
        ExecutionTerminalizationAuthorityView view, AgentExecutionTerminalizationDisposition expected,
        AgentExecutionTerminalOutcome outcome = AgentExecutionTerminalOutcome.Succeeded)
    {
        string before = JsonSerializer.Serialize(await f.CurrentAsync());
        string history = await f.AuthoritiesAsync();
        int modelCalls = f.Model.Calls;
        int toolCalls = f.Tool.Calls;
        AgentExecutionTerminalizationResult result = await ExecutionTerminalizationValidator.EvaluateAsync(snapshot, f.Request(snapshot, outcome), view, default);
        Assert.Equal(expected, result.Disposition);
        Assert.NotEmpty(result.Issues);
        Assert.All(result.Issues, issue => Assert.StartsWith("terminalization.", issue));
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(history, await f.AuthoritiesAsync());
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
    }
}
