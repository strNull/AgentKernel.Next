using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using static AgentKernel.Next.Core.Tests.TerminalizationFixture;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentExecutionTerminalizationTests
{
    [Theory]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded, AgentExecutionLifecycleState.Completed)]
    [InlineData(AgentExecutionTerminalOutcome.Failed, AgentExecutionLifecycleState.Failed)]
    public async Task TrustedHostVerdict_ClosesOnlyExecution_AndRetainsEveryOriginalAuthority(
        AgentExecutionTerminalOutcome outcome, AgentExecutionLifecycleState expectedState)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file", [LowToolId]);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.Returned, before.AcceptedExitReceipt!.Classification);
        Assert.Equal(ExecutionAdmissionPhase.Closed, before.Admission!.Phase);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.Jobs.GetAsync(f.JobId!))!.Status);
        string authorities = await f.AuthoritiesAsync();
        int modelCalls = f.Model.Calls;
        int toolCalls = f.Tool.Calls;
        AgentExecutionTerminalizationRequest request = f.Request(before, outcome);

        AgentExecutionTerminalizationResult result = await f.Kernel.TerminalizeAgentExecutionAsync(request);

        AssertCommitted(result);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(expectedState, after.Record.LifecycleState);
        Assert.Equal(before.Record.Version + 1, after.Record.Version);
        Assert.Equal(request, after.Terminalization!.Request);
        Assert.Equal(after.Record.Version, after.Terminalization.CommittedExecutionVersion);
        Assert.Equal(after.Record.UpdatedAt, after.Terminalization.CommittedAt);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after with
            { Record = before.Record, Terminalization = before.Terminalization }));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
        Assert.Null(after.Abandon);
    }

    [Fact]
    public async Task LostResponse_ReopenExactRetryAndReadOnlyDiagnose_ReturnOriginalReceiptWithoutWork()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = f.Request(await f.CurrentAsync());
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(request));
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        string authorities = await f.AuthoritiesAsync();
        await f.ReopenAsync();

        AgentExecutionTerminalizationResult retry = await f.Kernel.TerminalizeAgentExecutionAsync(request);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Idempotent, retry.Disposition);
        AgentExecutionTerminalizationResult diagnosed = await f.Kernel.DiagnoseAgentExecutionTerminalizationAsync(Scope, ExecutionId, request.RequestId);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Committed, diagnosed.Disposition);
        Assert.Equal(committed.Terminalization, retry.Snapshot!.Terminalization);
        Assert.Equal(committed.Terminalization, diagnosed.Snapshot!.Terminalization);
        Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(AgentExecutionTerminalizationDisposition.NotFound,
            (await f.Kernel.DiagnoseAgentExecutionTerminalizationAsync(Scope, ExecutionId, "other-request")).Disposition);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("version")]
    [InlineData("exit")]
    [InlineData("outcome")]
    [InlineData("goal")]
    [InlineData("authority")]
    [InlineData("verification-id")]
    [InlineData("revision")]
    [InlineData("content")]
    [InlineData("schema")]
    [InlineData("reason")]
    public async Task CommittedRequest_IsImmutable_FieldByField(string changedField)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = f.Request(await f.CurrentAsync());
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(request));
        string committed = JsonSerializer.Serialize(await f.CurrentAsync());
        AgentExecutionHostVerdict verdict = request.HostVerdict;
        AgentExecutionVerificationReference reference = verdict.VerificationRef;
        AgentExecutionTerminalizationRequest changed = changedField switch
        {
            "request" => request with { RequestId = "other-request" },
            "version" => request with { ExpectedExecutionVersion = request.ExpectedExecutionVersion + 1 },
            "exit" => request with { AcceptedExitReceiptId = "other-exit" },
            "outcome" => request with { HostVerdict = verdict with { Outcome = AgentExecutionTerminalOutcome.Failed } },
            "goal" => request with { HostVerdict = verdict with { GoalAnchorRef = "other-goal" } },
            "authority" => request with { HostVerdict = verdict with { VerificationRef = reference with { Authority = "other-host" } } },
            "verification-id" => request with { HostVerdict = verdict with { VerificationRef = reference with { Id = "other-evidence" } } },
            "revision" => request with { HostVerdict = verdict with { VerificationRef = reference with { Revision = "revision-2" } } },
            "content" => request with { HostVerdict = verdict with { VerificationRef = reference with { ContentIdentity = "sha256:" + new string('b', 64) } } },
            "schema" => request with { HostVerdict = verdict with { VerificationRef = reference with { Schema = "future-schema" } } },
            _ => request with { HostVerdict = verdict with { ReasonCode = "host.changed" } }
        };
        Assert.Equal(AgentExecutionTerminalizationDisposition.Conflict,
            (await f.Kernel.TerminalizeAgentExecutionAsync(changed)).Disposition);
        Assert.Equal(committed, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(long.MaxValue)]
    public async Task StaleFutureOrOverflowVersion_NeverImplicitlyRefreshes(long delta)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionTerminalizationRequest request = f.Request(before) with
        { ExpectedExecutionVersion = delta == long.MaxValue ? long.MaxValue : before.Record.Version + delta };
        Assert.Equal(AgentExecutionTerminalizationDisposition.Conflict,
            (await f.Kernel.TerminalizeAgentExecutionAsync(request)).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactScopeIsolation_DoesNotRevealOrModifyOtherExecution(bool otherSession)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionScope wrongScope = otherSession ? new("other-session", Scope.AgentId) : new(Scope.SessionId, "other-agent");
        AgentExecutionTerminalizationResult result = await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before) with { Scope = wrongScope });
        Assert.Equal(AgentExecutionTerminalizationDisposition.NotFound, result.Disposition);
        Assert.Null(result.Snapshot);
        Assert.Equal(AgentExecutionTerminalizationDisposition.NotFound,
            (await f.Kernel.DiagnoseAgentExecutionTerminalizationAsync(wrongScope, ExecutionId, "terminalize")).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task StoreWithoutConsistentClosureCapability_IsExplicitlyUnknown(string backend)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync(backend);
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionTerminalizationResult result = await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before));
        Assert.Equal(AgentExecutionTerminalizationDisposition.Unknown, result.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task IdentityOnly_IsNotProofOfQuiescence_AndDoesNotStartRun()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AssertRejected(await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)));
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Empty(await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Theory]
    [InlineData(AgentExecutionTerminalOutcome.Succeeded)]
    [InlineData(AgentExecutionTerminalOutcome.Failed)]
    public async Task UnknownToolEffect_BlocksBothOutcomes_WithoutReconciliationOrHistoryRewrite(AgentExecutionTerminalOutcome outcome)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file", [LowToolId]);
        f.Tool.Unknown = true;
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.UnsettledEffect, before.AcceptedExitReceipt!.Classification);
        ToolExecutionState effect = Assert.Single(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, effect.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
        string authorities = await f.AuthoritiesAsync();
        Assert.Equal(AgentExecutionTerminalizationDisposition.NeedReconciliation,
            (await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before, outcome))).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    [InlineData(ApprovalDecisionKind.Cancelled)]
    public async Task UnsettledApprovalDecision_DoesNotCreateClaimOrPretendReturned(ApprovalDecisionKind? decision)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file", [HighToolId]);
        await f.RunToExitAsync();
        ApprovalRequest approval = await f.PendingApprovalAsync();
        if (decision is not null) await f.RecordDecisionAsync(approval, decision.Value);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        string authorities = await f.AuthoritiesAsync();
        Assert.Equal(AgentExecutionTerminalizationDisposition.NeedStop,
            (await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before))).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
        Assert.Empty(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(0, f.Tool.Calls);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    [InlineData(ApprovalDecisionKind.Cancelled)]
    public async Task SettledMixedBatch_TerminalizesWithoutChangingApprovalOrA48Facts(ApprovalDecisionKind decision)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file", [HighToolId, LowToolId]);
        await f.RunToExitAsync();
        ApprovalRequest approval = await f.PendingApprovalAsync();
        await f.DecideAndContinueAsync(decision);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.Returned, before.AcceptedExitReceipt!.Classification);
        string authorities = await f.AuthoritiesAsync();
        int expectedToolCalls = decision == ApprovalDecisionKind.Approved ? 2 : 1;
        Assert.Equal(expectedToolCalls, f.Tool.Calls);
        if (decision != ApprovalDecisionKind.Approved)
        {
            Assert.DoesNotContain(HighToolId, f.Tool.ExecutedIds);
            Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
            Assert.DoesNotContain(await f.Tools.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)),
                t => t.Preparation.ToolId == HighToolId);
            Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(ThreadId, 100)), m => m.Role == MessageRole.Tool);
        }
        else Assert.Equal(ApprovalContinuationState.Applied,
            (await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId))!.State);

        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)));
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(expectedToolCalls, f.Tool.Calls);
        Assert.Equal(2, (await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId))).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleHistoricalDeliveries_AreVerifiedAgainstTheirOwnGeneration(bool withApproval)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync("file",
            withApproval ? new[] { HighToolId } : Array.Empty<string>());
        await f.RunToExitAsync();
        if (withApproval) await f.DecideAndContinueAsync(ApprovalDecisionKind.Approved);
        for (int i = 0; i < 2; i++)
        {
            AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(f.Continue(await f.CurrentAsync(), "normal-" + i));
            Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, next.Disposition);
            await f.WaitForExitAsync(next.Job!.JobId);
        }
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(withApproval ? 4 : 3, before.ExitReceipts.Count);
        Assert.Equal(withApproval ? 3 : 2, before.Continuations.Count);
        string authorities = await f.AuthoritiesAsync();
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)));
        await f.ReopenAsync();
        Assert.Equal(authorities, await f.AuthoritiesAsync());
        Assert.Equal(before.ExitReceipts.Count, (await f.CurrentAsync()).ExitReceipts.Count);
    }

    [Fact]
    public async Task BoundContinuationWithoutJob_AlreadyConsumesOldExitAndBlocksTerminalization()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        ExecutionContinuationBindRequest bind = new("bound-only", Scope, ExecutionId, before.Record.Version,
            before.AcceptedExitReceipt!.ExitReceiptId, "fingerprint", "schema", ExecutionContinuationIntent.NormalResume,
            new("next-admission", "next-activation", "next-run") { ActivationPayloadIdentity = "payload" },
            new("bound-only", AgentRunJobKind.Run, f.Agent));
        ExecutionContinuationWriteResult bound = await ((IAgentExecutionContinuationStore)f.Runtime).TryBindContinuationAsync(bind);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        AgentExecutionSnapshot afterBind = await f.CurrentAsync();
        Assert.Equal(AgentExecutionTerminalizationDisposition.Conflict,
            (await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before))).Disposition);
        AssertRejected(await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(afterBind)));
        Assert.Equal(JsonSerializer.Serialize(afterBind), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
    }

    [Fact]
    public async Task TerminalReceipt_ClosesExistingAdmissionActivationAndContinuationGates()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)));
        AgentExecutionSnapshot terminal = await f.CurrentAsync();
        IAgentExecutionAdmissionStore admissions = (IAgentExecutionAdmissionStore)f.Runtime;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryReserveAdmissionAsync(
            new(Scope, ExecutionId, terminal.Record.Version, "late-admission", "late-run"))).Outcome);
        ExecutionAdmissionClaim claim = before.Admission!;
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryMarkAdmissionReadyAsync(
            new(Scope, ExecutionId, terminal.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId, ThreadId)
            { StartRequestId = f.Start.StartRequestId })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryActivateAdmissionAsync(
            new(Scope, ExecutionId, terminal.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId,
                ExecutionAdmissionPhase.Ready, claim.ActivationReceipt!.ActivationId, claim.ActivationReceipt.PayloadIdentity, ThreadId)
            { StartRequestId = f.Start.StartRequestId })).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await admissions.TryEnterActivatedAdmissionAsync(
            new(Scope, ExecutionId, terminal.Record.Version, claim.AdmissionId, claim.ExecutionVersion, claim.RunId,
                claim.ActivationReceipt.ActivationId, claim.ActivationReceipt.PayloadIdentity, ExecutionActivationDeliveryKind.Job,
                claim.EntryReceipt!.DeliveryId) { StartRequestId = f.Start.StartRequestId })).Outcome);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(f.Continue(terminal, "late-continuation"))).Disposition);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, (await f.Kernel.StartAgentExecutionAsync(f.Start)).Disposition);
        Assert.Equal(AgentExecutionAbandonDisposition.Conflict,
            (await f.Kernel.AbandonAgentExecutionAsync(new(Scope, ExecutionId, "late-abandon", terminal.Record.Version, "host.stop"))).Disposition);
        Assert.Equal(JsonSerializer.Serialize(terminal), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
    }

    [Theory]
    [InlineData("missing-verdict")]
    [InlineData("missing-reference")]
    [InlineData("empty-authority")]
    [InlineData("empty-revision")]
    [InlineData("empty-content")]
    [InlineData("unsupported-schema")]
    [InlineData("invalid-outcome")]
    [InlineData("wrong-goal")]
    [InlineData("wrong-exit")]
    public async Task FinalModelText_IsNotTrustedVerification_AndMalformedHostVerdictsFailClosed(string fault)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionTerminalizationRequest request = f.Request(before);
        AgentExecutionHostVerdict verdict = request.HostVerdict;
        AgentExecutionVerificationReference reference = verdict.VerificationRef;
        request = fault switch
        {
            "missing-verdict" => request with { HostVerdict = null! },
            "missing-reference" => request with { HostVerdict = verdict with { VerificationRef = null! } },
            "empty-authority" => request with { HostVerdict = verdict with { VerificationRef = reference with { Authority = "" } } },
            "empty-revision" => request with { HostVerdict = verdict with { VerificationRef = reference with { Revision = "" } } },
            "empty-content" => request with { HostVerdict = verdict with { VerificationRef = reference with { ContentIdentity = "" } } },
            "unsupported-schema" => request with { HostVerdict = verdict with { VerificationRef = reference with { Schema = "unsupported" } } },
            "invalid-outcome" => request with { HostVerdict = verdict with { Outcome = (AgentExecutionTerminalOutcome)99 } },
            "wrong-goal" => request with { HostVerdict = verdict with { GoalAnchorRef = "other-goal" } },
            _ => request with { AcceptedExitReceiptId = "other-exit" }
        };
        AgentExecutionTerminalizationResult result = await f.Kernel.TerminalizeAgentExecutionAsync(request);
        Assert.Contains(result.Disposition, new[] { AgentExecutionTerminalizationDisposition.NeedVerification, AgentExecutionTerminalizationDisposition.Conflict });
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData("artifact-verifier", "opaque-artifact-goal-v7")]
    [InlineData("dataset-verifier", "opaque-dataset-goal-v2")]
    public async Task DistinctOpaqueHostVerifiers_UseSameGenericContract(string authority, string goal)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateForGoalAsync(goal);
        await f.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = f.Request(await f.CurrentAsync());
        request = request with { HostVerdict = request.HostVerdict with
        { GoalAnchorRef = goal, VerificationRef = request.HostVerdict.VerificationRef with { Authority = authority } } };
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoProcesses_RequestIdentityControlsConflictOrIdempotentRetry(bool sameRequest)
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        using Process first = SpawnProbe(f.Root, "first", "terminalize");
        using Process second = SpawnProbe(f.Root, sameRequest ? "first" : "second", "terminalize");
        try
        {
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal("READY", await first.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal("READY", await second.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            await Task.WhenAll(first.StandardInput.WriteLineAsync("GO"), second.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(first.WaitForExitAsync(), second.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(first.ExitCode == 0, await first.StandardError.ReadToEndAsync());
            Assert.True(second.ExitCode == 0, await second.StandardError.ReadToEndAsync());
            string[] results = [(await first.StandardOutput.ReadToEndAsync()).Trim(), (await second.StandardOutput.ReadToEndAsync()).Trim()];
            Assert.Single(results, x => x == "Committed");
            Assert.Single(results, x => x == (sameRequest ? "Idempotent" : "Conflict"));
            await f.ReopenAsync();
            AgentExecutionSnapshot terminal = await f.CurrentAsync();
            Assert.Equal(AgentExecutionLifecycleState.Completed, terminal.Record.LifecycleState);
            Assert.Contains(terminal.Terminalization!.Request.RequestId, new[] { "first", "second" });
            Assert.Equal(1, f.Model.Calls);
            Assert.Equal(0, f.Tool.Calls);
        }
        finally
        {
            if (!first.HasExited) first.Kill(true);
            if (!second.HasExited) second.Kill(true);
        }
    }

    [Fact]
    public async Task ContinuationAndTerminalizationRace_CannotBothAcquireFutureProgress()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        using Barrier barrier = new(2);
        Task<AgentExecutionTerminalizationResult> terminalize = Task.Run(async () =>
        { barrier.SignalAndWait(); return await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)); });
        Task<AgentExecutionContinuationResult> continuation = Task.Run(async () =>
        { barrier.SignalAndWait(); return await f.Kernel.ContinueAgentExecutionAsync(f.Continue(before, "race-resume")); });
        await Task.WhenAll(terminalize, continuation);
        AgentExecutionTerminalizationResult terminal = await terminalize;
        AgentExecutionContinuationResult resume = await continuation;
        bool committed = terminal.Disposition == AgentExecutionTerminalizationDisposition.Committed;
        bool submitted = resume.Disposition == AgentExecutionContinuationDisposition.JobSubmitted;
        Assert.True(committed ^ submitted,
            $"terminal={terminal.Disposition}:{string.Join(',', terminal.Issues)} continuation={resume.Disposition}:{string.Join(',', resume.Issues)}");
        if (submitted) await f.WaitForExitAsync(resume.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(committed, after.Terminalization is not null);
        Assert.Equal(committed ? 1 : 2, (await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId))).Count);
        Assert.Equal(committed ? 1 : 2, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task AbandonAndTerminalizationRace_KeepExactlyOneDistinctTerminalIntent()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        using Barrier barrier = new(2);
        Task<AgentExecutionTerminalizationResult> terminalize = Task.Run(async () =>
        { barrier.SignalAndWait(); return await f.Kernel.TerminalizeAgentExecutionAsync(f.Request(before)); });
        Task<AgentExecutionAbandonResult> abandon = Task.Run(async () =>
        { barrier.SignalAndWait(); return await f.Kernel.AbandonAgentExecutionAsync(new(Scope, ExecutionId, "race-abandon", before.Record.Version, "host.stop")); });
        await Task.WhenAll(terminalize, abandon);
        AgentExecutionTerminalizationResult terminal = await terminalize;
        AgentExecutionAbandonResult abandoned = await abandon;
        bool committed = terminal.Disposition == AgentExecutionTerminalizationDisposition.Committed;
        bool stopped = abandoned.Disposition == AgentExecutionAbandonDisposition.Abandoned;
        Assert.True(committed ^ stopped, $"terminal={terminal.Disposition} abandon={abandoned.Disposition}");
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(committed, after.Terminalization is not null);
        Assert.Equal(stopped, after.Abandon is not null);
        Assert.Equal(before.Record.Version + 1, after.Record.Version);
        Assert.Equal(committed ? AgentExecutionLifecycleState.Completed : AgentExecutionLifecycleState.Abandoned, after.Record.LifecycleState);
        Assert.Single(await f.Jobs.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task CommittedReceipt_DoesNotDependOnLaterReadableAuthorityDetails()
    {
        await using TerminalizationFixture f = await TerminalizationFixture.CreateAsync();
        await f.RunToExitAsync();
        AgentExecutionTerminalizationRequest request = f.Request(await f.CurrentAsync());
        AssertCommitted(await f.Kernel.TerminalizeAgentExecutionAsync(request));
        AgentExecutionSnapshot committed = await f.CurrentAsync();
        // Simulate an unrelated historical-detail read failure only in this disposable store.
        string jobFile = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-jobs"), "*.json"));
        await File.WriteAllTextAsync(jobFile, "unreadable historical detail");
        await f.ReopenAsync();

        AgentExecutionTerminalizationResult diagnosed = await f.Kernel.DiagnoseAgentExecutionTerminalizationAsync(Scope, ExecutionId, request.RequestId);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Committed, diagnosed.Disposition);
        Assert.Equal(committed.Terminalization, diagnosed.Snapshot!.Terminalization);
        Assert.Equal(AgentExecutionTerminalizationDisposition.Idempotent,
            (await f.Kernel.TerminalizeAgentExecutionAsync(request)).Disposition);
        Assert.Equal(committed.Record.Version, (await f.CurrentAsync()).Record.Version);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task CrossProcessToolWriter_CannotIntroducePhantomBetweenAuthorityReadAndCommit()
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync();
        await fixture.RunToExitAsync();
        AgentExecutionSnapshot current = await fixture.CurrentAsync();
        FileSystemAgentStore store = (FileSystemAgentStore)fixture.Runtime;
        TaskCompletionSource read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.TerminalizationStageObserver = stage =>
        {
            if (stage != "AuthoritiesRead") return Task.CompletedTask;
            read.TrySetResult();
            return release.Task;
        };
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        Task<AgentExecutionTerminalizationResult> terminal = store.TryTerminalizeAsync(fixture.Request(current), timeout.Token);
        Process? writer = null;
        try
        {
            await read.Task.WaitAsync(timeout.Token);
            writer = SpawnProbe(fixture.Root, "cross-process-tool", "terminalize-tool-writer", current.Admission!.RunId);
            Assert.Equal("READY", await writer.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token));
            await writer.StandardInput.WriteLineAsync("GO");
            Assert.Equal("GUARD_ATTEMPT", await writer.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token));
            Assert.Equal("WAITING", await writer.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token));
            Assert.False(writer.HasExited);
            Assert.False(terminal.IsCompleted);
            Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Root, "tool-execution-states"), "*.json"));

            release.TrySetResult();
            AssertCommitted(await terminal.WaitAsync(timeout.Token));
            await writer.WaitForExitAsync(timeout.Token);
            Assert.True(writer.ExitCode == 0, await writer.StandardError.ReadToEndAsync());
            Assert.Equal("Created", (await writer.StandardOutput.ReadToEndAsync()).Trim());
            ToolExecutionState preparation = (await fixture.Tools.GetToolExecutionStateAsync("cross-process-tool"))!;
            Assert.Equal(ToolExecutionLifecycleState.Prepared, preparation.Lifecycle);
            Assert.Equal(ToolEffectKnowledge.KnownNotExecuted, preparation.EffectKnowledge);
            Assert.Null(preparation.StartClaimId);
            Assert.Null(preparation.Result);
            Assert.Equal(AgentExecutionLifecycleState.Completed, (await fixture.CurrentAsync()).Record.LifecycleState);
            // A raw preparation after commit is storage serialization, never Tool permission.
            Assert.Equal(0, fixture.Tool.Calls);
            Assert.Equal(1, fixture.Model.Calls);
        }
        finally
        {
            release.TrySetResult();
            if (writer is not null)
            {
                if (!writer.HasExited) writer.Kill(true);
                writer.Dispose();
            }
            await terminal.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    internal static Process SpawnProbe(string rootPath, string id, string mode, params string[] additionalArguments)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        ProcessStartInfo info = new("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { helper, rootPath, id, mode }) info.ArgumentList.Add(argument);
        foreach (string argument in additionalArguments) info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    internal static void AssertCommitted(AgentExecutionTerminalizationResult result) =>
        Assert.True(result.Disposition == AgentExecutionTerminalizationDisposition.Committed,
            result.Disposition + ": " + string.Join(",", result.Issues));

    private static void AssertRejected(AgentExecutionTerminalizationResult result) =>
        Assert.DoesNotContain(result.Disposition, new[] { AgentExecutionTerminalizationDisposition.Committed, AgentExecutionTerminalizationDisposition.Idempotent });
}
