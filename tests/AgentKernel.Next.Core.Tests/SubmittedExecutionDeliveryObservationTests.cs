using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class SubmittedExecutionDeliveryObservationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatedStart_RequiresItsOwnDurableStartBinding(bool matching)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        f.Current = f.Current with
        {
            Record = f.Current.Record with { LifecycleState = AgentExecutionLifecycleState.Created },
            Start = new("start-request", f.Current.Scope, f.Current.Record.AgentExecutionId, 1,
                "fingerprint", "schema", new(matching ? "admission" : "another-admission", "activation", f.Job.JobId), 2, f.Now)
        };

        ExecutionDeliveryResult result = await f.ReadAsync();

        if (matching) Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        else AssertNotSubmitted(result);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("resume")]
    [InlineData("approval")]
    public async Task EarlyStageWithCompleteAbsenceProof_MayUseTheNotSubmittedPath(string flow)
    {
        EarlyFixture f = await EarlyFixture.CreateAsync(flow);

        Assert.True(await f.ProvesAbsenceAsync());
        Assert.Equal(0, f.Jobs.WriteAttempts);
        if (flow == "approval")
        {
            Assert.Equal(f.Current.Scope.SessionId, f.Jobs.LastQuery!.SessionId);
            Assert.Equal(f.Current.Scope.AgentId, f.Jobs.LastQuery.AgentId);
            Assert.Equal(f.Current.Record.PrimaryThreadId, f.Jobs.LastQuery.ThreadId);
            Assert.Null(f.Jobs.LastQuery.Status);
            Assert.Equal(1000, f.Jobs.LastQuery.Take);
        }
    }

    [Theory]
    [InlineData("start", "descriptor")]
    [InlineData("start", "payload")]
    [InlineData("resume", "descriptor")]
    [InlineData("resume", "payload")]
    public async Task MissingGeneration_ExistingStableRunJobOrPayloadPreventsResubmission(string flow, string existing)
    {
        EarlyFixture f = await EarlyFixture.CreateAsync(flow);
        if (existing == "descriptor") f.Jobs.Rows = [f.Delivery];
        else f.Jobs.Payloads[f.Delivery.JobId] = f.Payload;

        Assert.False(await f.ProvesAbsenceAsync());
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("execution-request")]
    [InlineData("admission")]
    [InlineData("activation")]
    public async Task MissingApprovalGeneration_AnyMatchingDurableDeliveryIdentityPreventsResubmission(string match)
    {
        EarlyFixture f = await EarlyFixture.CreateAsync("approval");
        AgentExecutionActivationFence original = f.Payload.ApprovalResumeRequest!.ExecutionAdmission!;
        AgentExecutionActivationFence other = original with
        {
            AgentExecutionId = "another-execution", ContinuationRequestId = "another-request",
            AdmissionId = "another-admission", ActivationId = "another-activation"
        };
        AgentExecutionActivationFence fence = match switch
        {
            "exact" => original,
            "execution-request" => other with { AgentExecutionId = original.AgentExecutionId, ContinuationRequestId = original.ContinuationRequestId },
            "admission" => other with { AdmissionId = original.AdmissionId },
            "activation" => other with { ActivationId = original.ActivationId },
            _ => throw new ArgumentOutOfRangeException(nameof(match))
        };
        f.Jobs.Rows = [f.Delivery];
        f.Jobs.Payloads[f.Delivery.JobId] = f.Payload with
        { ApprovalResumeRequest = f.Payload.ApprovalResumeRequest with { ExecutionAdmission = fence } };

        Assert.False(await f.ProvesAbsenceAsync());
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("missing-payload")]
    [InlineData("payload-job-id")]
    [InlineData("payload-kind")]
    [InlineData("payload-agent")]
    [InlineData("payload-session")]
    [InlineData("payload-thread")]
    [InlineData("payload-dual-request")]
    [InlineData("payload-unknown-kind")]
    [InlineData("payload-kind-shape")]
    [InlineData("descriptor-scope")]
    [InlineData("duplicate")]
    [InlineData("truncated")]
    [InlineData("query-throws")]
    [InlineData("payload-throws")]
    [InlineData("query-null")]
    public async Task MissingApprovalGeneration_RequiresCompleteAndCoherentScopedDeliveryObservation(string defect)
    {
        EarlyFixture f = await EarlyFixture.CreateAsync("approval");
        AgentExecutionActivationFence unrelated = f.Payload.ApprovalResumeRequest!.ExecutionAdmission! with
        {
            AgentExecutionId = "another-execution", ContinuationRequestId = "another-request",
            AdmissionId = "another-admission", ActivationId = "another-activation"
        };
        AgentRunJobPayload payload = f.Payload with
        { ApprovalResumeRequest = f.Payload.ApprovalResumeRequest with { ExecutionAdmission = unrelated } };
        f.Jobs.Rows = [f.Delivery];
        f.Jobs.Payloads[f.Delivery.JobId] = payload;
        switch (defect)
        {
            case "missing-payload": f.Jobs.Payloads.Clear(); break;
            case "payload-job-id": payload = payload with { JobId = "another-job" }; break;
            case "payload-kind": payload = payload with { Kind = AgentRunJobKind.Run }; break;
            case "payload-agent": payload = payload with { Agent = AgentProfile.CreateBasic("another-agent", "Synthetic", "Synthetic") }; break;
            case "payload-session": payload = payload with { ApprovalResumeRequest = payload.ApprovalResumeRequest! with { SessionId = "another-session" } }; break;
            case "payload-thread": payload = payload with { ApprovalResumeRequest = payload.ApprovalResumeRequest! with { ThreadId = "another-thread" } }; break;
            case "payload-dual-request":
                // A Run-first null-coalescing probe must not hide the matching Approval fence.
                payload = payload with
                {
                    RunRequest = new(f.Current.Scope.SessionId,
                        MultimodalMessageFactory.Text(MessageRole.User, "synthetic input"), f.Current.Record.PrimaryThreadId,
                        Options: new AgentRunOptions("unrelated-run") { ExecutionAdmission = unrelated with { Kind = ExecutionActivationKind.Run } }),
                    ApprovalResumeRequest = f.Payload.ApprovalResumeRequest
                };
                break;
            case "payload-unknown-kind":
                f.Jobs.Rows = [f.Delivery with { Kind = (AgentRunJobKind)99 }];
                payload = payload with { Kind = (AgentRunJobKind)99 };
                break;
            case "payload-kind-shape":
                f.Jobs.Rows = [f.Delivery with { Kind = AgentRunJobKind.Run }];
                payload = payload with { Kind = AgentRunJobKind.Run }; // Only ApprovalResumeRequest is populated.
                break;
            case "descriptor-scope": f.Jobs.Rows = [f.Delivery with { SessionId = "another-session" }]; break;
            case "duplicate": f.Jobs.Rows = [f.Delivery, f.Delivery]; break;
            case "truncated": f.Jobs.Rows = Enumerable.Range(0, 1000).Select(i => f.Delivery with { JobId = "job-" + i }).ToArray(); break;
            case "query-throws": f.Jobs.ThrowOnRead = "query"; break;
            case "payload-throws": f.Jobs.ThrowOnRead = "payload"; break;
            case "query-null": f.Jobs.NullQuery = true; break;
        }
        if (defect.StartsWith("payload-", StringComparison.Ordinal)) f.Jobs.Payloads[f.Delivery.JobId] = payload;

        Assert.Equal(defect == "unrelated", await f.ProvesAbsenceAsync());
    }

    [Theory]
    [InlineData("start", "get-throws")]
    [InlineData("resume", "payload-throws")]
    [InlineData("start", "snapshot-null")]
    [InlineData("resume", "snapshot-throws")]
    [InlineData("approval", "snapshot-drift")]
    [InlineData("start", "version-drift")]
    [InlineData("resume", "late-stage")]
    [InlineData("approval", "unknown-kind")]
    public async Task IncompleteEarlyObservation_CannotMeanNoDelivery(string flow, string defect)
    {
        EarlyFixture f = await EarlyFixture.CreateAsync(flow);
        if (defect == "get-throws") f.Jobs.ThrowOnRead = "get";
        if (defect == "payload-throws") f.Jobs.ThrowOnRead = "payload";
        if (defect == "late-stage") f.Current = f.Current with { Record = f.Current.Record with { Version = f.BoundVersion + 2 } };
        if (defect == "unknown-kind") f.Kind = (ExecutionActivationKind)99;
        Func<CancellationToken, Task<AgentExecutionSnapshot?>> reread = defect switch
        {
            "snapshot-null" => _ => Task.FromResult<AgentExecutionSnapshot?>(null),
            "snapshot-throws" => _ => throw new IOException("synthetic unavailable"),
            "snapshot-drift" => _ => Task.FromResult<AgentExecutionSnapshot?>(f.Current with
                { References = f.Current.References with { EvidenceIds = ["new-evidence"] } }),
            "version-drift" => _ => Task.FromResult<AgentExecutionSnapshot?>(f.Current with
                { Record = f.Current.Record with { Version = f.Current.Record.Version + 1 } }),
            _ => _ => Task.FromResult<AgentExecutionSnapshot?>(f.Current)
        };

        Assert.False(await f.ProvesAbsenceAsync(reread));
    }

    [Theory]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("resume", false)]
    [InlineData("resume", true)]
    [InlineData("approval", false)]
    [InlineData("approval", true)]
    public async Task ExactLiveDelivery_ObservesPreparedOrStartedWithoutChangingAuthority(string flow, bool started)
    {
        Fixture f = await Fixture.CreateAsync(flow, started);
        string toolsBefore = JsonSerializer.Serialize(await f.Inner.QueryToolExecutionStatesAsync(new(Take: 1000)));

        ExecutionDeliveryResult result = await f.ReadAsync();

        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(f.Job, result.Job);
        Assert.Empty(result.Issues);
        Assert.DoesNotContain(f.Tool.ExecutionId, f.Current.References.ToolExecutionIds);
        Assert.Contains(f.Tool.ExecutionId, f.Current.Admission!.Boundary!.RuntimeReferences.ToolExecutionIds);
        Assert.Equal(toolsBefore, JsonSerializer.Serialize(await f.Inner.QueryToolExecutionStatesAsync(new(Take: 1000))));
        ToolExecutionStateQuery query = Assert.IsType<ToolExecutionStateQuery>(f.Tools.LastQuery);
        Assert.Equal(f.Current.Scope.SessionId, query.SessionId);
        Assert.Equal(f.Current.Scope.AgentId, query.AgentId);
        Assert.Equal(f.Current.Record.PrimaryThreadId, query.ThreadId);
        Assert.Null(query.RunId); // Old effects in the same scope must not be filtered away.
        Assert.Equal(1000, query.Take);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoherentKnownTerminalState_PreservesExistingSubmittedMeaning(bool dispatched)
    {
        Fixture f = await Fixture.CreateAsync("start", dispatched);
        ToolExecutionCompleteResult completed = await f.Inner.TryCompleteAsync(new(f.Tool.ExecutionId,
            f.Tool.StartClaimId, f.Now, dispatched ? ToolEffectKnowledge.OutcomeObserved : ToolEffectKnowledge.KnownNotExecuted,
            new(f.Tool.Preparation.CallId, f.Tool.Preparation.ToolId, dispatched, "synthetic result")));
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        f.Job = f.Job with { Status = AgentRunJobStatus.Completed, CompletedAtUtc = f.Now, OwnerId = null, LeaseUntilUtc = null };

        ExecutionDeliveryResult result = await f.ReadAsync();

        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(AgentRunJobStatus.Completed, result.Job!.Status);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("resume")]
    [InlineData("approval")]
    public async Task LaterAttempt_CannotInheritTheOldRuntimeRegistration(string flow)
    {
        Fixture f = await Fixture.CreateAsync(flow, true);
        f.Job = f.Job with { Attempt = 2 };

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("owner-empty")]
    [InlineData("lease-missing")]
    [InlineData("lease-expired")]
    [InlineData("attempt-zero")]
    [InlineData("not-started")]
    [InlineData("completion-present")]
    [InlineData("retry-scheduled")]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("suspended")]
    public async Task PendingEffect_RequiresAStillLiveOriginalWorker(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        f.Job = defect switch
        {
            "owner-empty" => f.Job with { OwnerId = " " },
            "lease-missing" => f.Job with { LeaseUntilUtc = null },
            "lease-expired" => f.Job with { LeaseUntilUtc = f.Now.AddMinutes(-1) },
            "attempt-zero" => f.Job with { Attempt = 0 },
            "not-started" => f.Job with { StartedAtUtc = null },
            "completion-present" => f.Job with { CompletedAtUtc = f.Now },
            "retry-scheduled" => f.Job with { NextAttemptAtUtc = f.Now.AddMinutes(1) },
            "completed" => f.Job with { Status = AgentRunJobStatus.Completed },
            "failed" => f.Job with { Status = AgentRunJobStatus.Failed },
            "suspended" => f.Job with { Status = AgentRunJobStatus.Suspended },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("execution-inactive")]
    [InlineData("admission-not-activated")]
    [InlineData("claim-scope")]
    [InlineData("activation-generation")]
    [InlineData("activation-thread")]
    [InlineData("entry-activation")]
    [InlineData("entry-run")]
    [InlineData("entry-payload")]
    [InlineData("entry-delivery")]
    [InlineData("runtime-missing")]
    [InlineData("runtime-duplicate")]
    [InlineData("runtime-wrong-entry")]
    [InlineData("runtime-settled")]
    [InlineData("work-unknown")]
    [InlineData("handoff-started")]
    [InlineData("job-reference-missing")]
    [InlineData("run-reference-missing")]
    [InlineData("tool-reference-missing")]
    [InlineData("tool-already-historical")]
    public async Task LiveObservation_RequiresTheExactCurrentBoundaryAndNewReferences(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        ExecutionAdmissionClaim claim = f.Current.Admission!;
        ExecutionBoundaryState boundary = claim.Boundary!;
        switch (defect)
        {
            case "execution-inactive": f.Current = f.Current with { Record = f.Current.Record with { LifecycleState = AgentExecutionLifecycleState.Paused } }; break;
            case "admission-not-activated": claim = claim with { Phase = ExecutionAdmissionPhase.Closed }; break;
            case "claim-scope": claim = claim with { Scope = new("foreign-session", f.Current.Scope.AgentId) }; break;
            case "activation-generation": claim = claim with { ActivationReceipt = claim.ActivationReceipt! with { AdmissionGeneration = 99 } }; break;
            case "activation-thread": claim = claim with { ActivationReceipt = claim.ActivationReceipt! with { PrimaryThreadId = "foreign-thread" } }; break;
            case "entry-activation": claim = claim with { EntryReceipt = claim.EntryReceipt! with { ActivationId = "old-activation" } }; break;
            case "entry-run": claim = claim with { EntryReceipt = claim.EntryReceipt! with { RunId = "old-run" } }; break;
            case "entry-payload": claim = claim with { EntryReceipt = claim.EntryReceipt! with { PayloadIdentity = "different-payload" } }; break;
            case "entry-delivery": claim = claim with { EntryReceipt = claim.EntryReceipt! with { DeliveryId = "different-job" } }; break;
            case "runtime-missing": boundary = boundary with { WorkItems = boundary.WorkItems.Where(x => x.Kind != ExecutionWorkKind.Runtime).ToArray() }; break;
            case "runtime-duplicate": boundary = boundary with { WorkItems = [.. boundary.WorkItems, new("other-runtime", ExecutionWorkKind.Runtime, ExecutionWorkOutcome.InFlight)] }; break;
            case "runtime-wrong-entry": boundary = boundary with { WorkItems = [new("runtime:old-entry", ExecutionWorkKind.Runtime, ExecutionWorkOutcome.InFlight)] }; break;
            case "runtime-settled": boundary = boundary with { WorkItems = boundary.WorkItems.Select(x => x.Kind == ExecutionWorkKind.Runtime ? x with { Outcome = ExecutionWorkOutcome.Settled } : x).ToArray() }; break;
            case "work-unknown": boundary = boundary with { WorkItems = [.. boundary.WorkItems, new("unknown-work", ExecutionWorkKind.Tool, ExecutionWorkOutcome.Unknown)] }; break;
            case "handoff-started": boundary = boundary with { HandoffIntent = new("next-exit", f.Current.Record.Version, f.Now) }; break;
            case "job-reference-missing": boundary = boundary with { RuntimeReferences = boundary.RuntimeReferences with { JobIds = [] } }; break;
            case "run-reference-missing": boundary = boundary with { RuntimeReferences = boundary.RuntimeReferences with { RunIds = [] } }; break;
            case "tool-reference-missing": boundary = boundary with { RuntimeReferences = boundary.RuntimeReferences with { ToolExecutionIds = [] } }; break;
            case "tool-already-historical": f.Current = f.Current with { References = f.Current.References with { ToolExecutionIds = [f.Tool.ExecutionId] } }; break;
        }
        f.Current = f.Current with { Admission = claim with { Boundary = boundary } };

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("current-operation-is-history")]
    [InlineData("tool-in-any-historical-seal")]
    [InlineData("old-run")]
    public async Task SameScopeOrSameRun_DoesNotMakeAnOldUnknownEffectCurrent(string defect)
    {
        Fixture f = await Fixture.CreateAsync("approval", true);
        RunExitReceipt predecessor = f.Current.AcceptedExitReceipt!;
        if (defect == "current-operation-is-history")
            f.Current = f.Current with { Admission = f.Current.Admission! with { AdmissionId = predecessor.AdmissionId } };
        else if (defect == "tool-in-any-historical-seal")
        {
            RunExitReceipt older = predecessor with
            {
                ExitReceiptId = "older-same-run-exit", AdmissionId = "older-admission", ActivationId = "older-activation",
                AuthoritySeal = predecessor.AuthoritySeal with
                { References = predecessor.AuthoritySeal.References with { ToolExecutionIds = [f.Tool.ExecutionId] } }
            };
            f.Current = f.Current with { ExitReceipts = [older, predecessor] };
        }
        else
            f.Tools.States = [f.Tool with { Preparation = f.Tool.Preparation with { RunId = "older-run" } }];

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("prepared-unknown")]
    [InlineData("prepared-claim")]
    [InlineData("prepared-start-time")]
    [InlineData("started-known-not-executed")]
    [InlineData("started-no-claim")]
    [InlineData("started-no-time")]
    [InlineData("completion-present")]
    [InlineData("result-present")]
    [InlineData("direct-with-approval-claim")]
    [InlineData("unknown-source-kind")]
    [InlineData("empty-call-id")]
    public async Task InconsistentPendingFields_AreNotNormalInFlight(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", !defect.StartsWith("prepared", StringComparison.Ordinal));
        f.Tools.States = [defect switch
        {
            "prepared-unknown" => f.Tool with { EffectKnowledge = ToolEffectKnowledge.Unknown },
            "prepared-claim" => f.Tool with { StartClaimId = "unexpected-claim" },
            "prepared-start-time" => f.Tool with { StartedAtUtc = f.Now },
            "started-known-not-executed" => f.Tool with { EffectKnowledge = ToolEffectKnowledge.KnownNotExecuted },
            "started-no-claim" => f.Tool with { StartClaimId = null },
            "started-no-time" => f.Tool with { StartedAtUtc = null },
            "completion-present" => f.Tool with { CompletedAtUtc = f.Now },
            "result-present" => f.Tool with { Result = new(f.Tool.Preparation.CallId, f.Tool.Preparation.ToolId, true, "synthetic") },
            "direct-with-approval-claim" => f.Tool with { Preparation = f.Tool.Preparation with { ApprovalClaim = new("approval", "claim") } },
            "unknown-source-kind" => f.Tool with { Preparation = f.Tool.Preparation with { SourceKind = (ToolExecutionSourceKind)99 } },
            "empty-call-id" => f.Tool with { Preparation = f.Tool.Preparation with { CallId = "" } },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        }];

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("terminal-unknown")]
    [InlineData("terminal-missing-result")]
    [InlineData("terminal-result-mismatch")]
    public async Task TerminalUnknownOrIncoherentTerminal_RemainsUnsettled(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        ToolResult result = new(f.Tool.Preparation.CallId, f.Tool.Preparation.ToolId, false, "synthetic failure");
        ToolExecutionCompleteResult completed = await f.Inner.TryCompleteAsync(new(f.Tool.ExecutionId, f.Tool.StartClaimId,
            f.Now, ToolEffectKnowledge.Unknown, result));
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        f.Tools.States = [defect switch
        {
            "terminal-missing-result" => completed.State! with { Result = null },
            "terminal-result-mismatch" => completed.State! with { EffectKnowledge = ToolEffectKnowledge.OutcomeObserved,
                Result = result with { Success = true, CallId = "different-call" } },
            _ => completed.State!
        }];

        ExecutionDeliveryResult observation = await f.ReadAsync();

        Assert.Equal(AgentExecutionContinuationDisposition.NeedReconciliation, observation.Disposition);
    }

    [Theory]
    [InlineData("missing-accepted")]
    [InlineData("wrong-predecessor-id")]
    [InlineData("history-missing")]
    [InlineData("history-duplicate")]
    [InlineData("history-not-exact")]
    [InlineData("checkpoint-missing")]
    [InlineData("checkpoint-thread")]
    [InlineData("checkpoint-run")]
    [InlineData("seal-incomplete")]
    [InlineData("seal-blocked")]
    [InlineData("commit-version")]
    [InlineData("unsafe-classification")]
    [InlineData("different-approval")]
    [InlineData("tool-approval-claim")]
    public async Task Continuation_RequiresAnExactSafeAcceptedPredecessor(string defect)
    {
        Fixture f = await Fixture.CreateAsync("approval", true);
        RunExitReceipt predecessor = f.Current.AcceptedExitReceipt!;
        switch (defect)
        {
            case "missing-accepted": f.Current = f.Current with { AcceptedExitReceipt = null }; break;
            case "wrong-predecessor-id": f.PredecessorExitId = "another-exit"; break;
            case "history-missing": f.Current = f.Current with { ExitReceipts = [] }; break;
            case "history-duplicate": f.Current = f.Current with { ExitReceipts = [predecessor, predecessor] }; break;
            case "history-not-exact": f.Current = f.Current with { ExitReceipts = [predecessor with { CommittedAtUtc = f.Now.AddSeconds(1) }] }; break;
            case "checkpoint-missing": predecessor = predecessor with { CheckpointBinding = null }; break;
            case "checkpoint-thread": predecessor = predecessor with { CheckpointBinding = predecessor.CheckpointBinding! with { PrimaryThreadId = "other-thread" } }; break;
            case "checkpoint-run": predecessor = predecessor with { CheckpointBinding = predecessor.CheckpointBinding! with { SourceRunId = "other-run" } }; break;
            case "seal-incomplete": predecessor = predecessor with { AuthoritySeal = predecessor.AuthoritySeal with { References = predecessor.AuthoritySeal.References with { AssociationsComplete = false } } }; break;
            case "seal-blocked": predecessor = predecessor with { AuthoritySeal = predecessor.AuthoritySeal with { BlockingReferenceIds = ["unsettled"] } }; break;
            case "commit-version": predecessor = predecessor with { CommittedExecutionVersion = predecessor.ExpectedExecutionVersion }; break;
            case "unsafe-classification": predecessor = predecessor with { Classification = ExecutionExitClassification.UnsettledEffect }; break;
            case "different-approval": predecessor = predecessor with { ControlReference = new(ExecutionControlReferenceKind.Approval, "foreign-approval") }; break;
            case "tool-approval-claim": f.Tools.States = [f.Tool with { Preparation = f.Tool.Preparation with { ApprovalClaim = new("foreign-approval", "claim") } }]; break;
        }
        if (defect is "checkpoint-missing" or "checkpoint-thread" or "checkpoint-run" or "seal-incomplete" or "seal-blocked" or
            "commit-version" or "unsafe-classification" or "different-approval")
            f.Current = f.Current with { AcceptedExitReceipt = predecessor, ExitReceipts = [predecessor] };

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Fact]
    public async Task Start_CannotBorrowHistoricalContinuationAuthority()
    {
        Fixture f = await Fixture.CreateAsync("resume", true);
        f.PredecessorExitId = null;

        AssertNotSubmitted(await f.ReadAsync());
    }

    [Theory]
    [InlineData("version")]
    [InlineData("same-version-content")]
    [InlineData("owner")]
    [InlineData("attempt")]
    [InlineData("status")]
    [InlineData("scope")]
    [InlineData("job-id")]
    [InlineData("job-kind")]
    [InlineData("agent")]
    [InlineData("thread")]
    [InlineData("shorter-lease")]
    [InlineData("expired-lease")]
    public async Task ReadDrift_CannotPromoteAMixedObservation(string defect)
    {
        Fixture f = await Fixture.CreateAsync("resume", true);
        AgentExecutionSnapshot next = f.Current;
        AgentRunJobDescriptor nextJob = f.Job;
        switch (defect)
        {
            case "version": next = next with { Record = next.Record with { Version = next.Record.Version + 1 } }; break;
            case "same-version-content": next = next with { References = next.References with { EvidenceIds = ["changed-reference"] } }; break;
            case "owner": nextJob = nextJob with { OwnerId = "replacement-owner" }; break;
            case "attempt": nextJob = nextJob with { Attempt = 2 }; break;
            case "status": nextJob = nextJob with { Status = AgentRunJobStatus.Completed }; break;
            case "scope": nextJob = nextJob with { SessionId = "another-session" }; break;
            case "job-id": nextJob = nextJob with { JobId = "another-job" }; break;
            case "job-kind": nextJob = nextJob with { Kind = AgentRunJobKind.ResumeApproval }; break;
            case "agent": nextJob = nextJob with { AgentId = "another-agent" }; break;
            case "thread": nextJob = nextJob with { ThreadId = "another-thread" }; break;
            case "shorter-lease": nextJob = nextJob with { LeaseUntilUtc = f.Job.LeaseUntilUtc!.Value.AddMinutes(-1) }; break;
            case "expired-lease": nextJob = nextJob with { LeaseUntilUtc = f.Now.AddMinutes(-1) }; break;
        }

        ExecutionDeliveryResult result = await f.ReadAsync(_ => Task.FromResult<AgentExecutionSnapshot?>(next),
            _ => Task.FromResult<AgentRunJobDescriptor?>(nextJob));

        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
    }

    [Fact]
    public async Task SameOwnerHeartbeatMayExtendLease_WithoutChangingSubmissionIdentity()
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        AgentRunJobDescriptor renewed = f.Job with { LeaseUntilUtc = f.Job.LeaseUntilUtc!.Value.AddMinutes(1), HeartbeatAtUtc = f.Now };

        ExecutionDeliveryResult result = await f.ReadAsync(readJob: _ => Task.FromResult<AgentRunJobDescriptor?>(renewed));

        Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(renewed, result.Job);
    }

    [Theory]
    [InlineData("execution-null")]
    [InlineData("job-null")]
    [InlineData("execution-throws")]
    [InlineData("job-throws")]
    [InlineData("tool-query-throws")]
    [InlineData("tool-query-null")]
    public async Task UnreadableAuthority_ReturnsUnknownNotTheNotSubmittedSentinel(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        if (defect == "tool-query-throws") f.Tools.ThrowOnQuery = true;
        if (defect == "tool-query-null") f.Tools.ReturnNull = true;
        Func<CancellationToken, Task<AgentExecutionSnapshot?>> execution = defect switch
        {
            "execution-null" => _ => Task.FromResult<AgentExecutionSnapshot?>(null),
            "execution-throws" => _ => throw new IOException("synthetic unavailable"),
            _ => _ => Task.FromResult<AgentExecutionSnapshot?>(f.Current)
        };
        Func<CancellationToken, Task<AgentRunJobDescriptor?>> job = defect switch
        {
            "job-null" => _ => Task.FromResult<AgentRunJobDescriptor?>(null),
            "job-throws" => _ => throw new IOException("synthetic unavailable"),
            _ => _ => Task.FromResult<AgentRunJobDescriptor?>(f.Job)
        };

        ExecutionDeliveryResult result = await f.ReadAsync(execution, job);

        Assert.NotNull(result);
        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
    }

    [Fact]
    public async Task MissingToolAuthority_ReturnsUnknownWithoutChangingAnything()
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        string snapshot = JsonSerializer.Serialize(f.Current);

        ExecutionDeliveryResult result = await SubmittedExecutionDeliveryObservation.ReadAsync(f.Current, "admission", null,
            f.Job, null, _ => Task.FromResult<AgentExecutionSnapshot?>(f.Current),
            _ => Task.FromResult<AgentRunJobDescriptor?>(f.Job), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
        Assert.Equal(snapshot, JsonSerializer.Serialize(f.Current));
        Assert.Equal(0, f.Tools.WriteAttempts);
    }

    [Theory]
    [InlineData(999, AgentExecutionContinuationDisposition.JobSubmitted)]
    [InlineData(1000, AgentExecutionContinuationDisposition.Unknown)]
    public async Task QueryCap_IsUnknownEvenWhenEveryReturnedRowLooksSettled(int count, AgentExecutionContinuationDisposition expected)
    {
        Fixture f = await Fixture.CreateAsync("start", false);
        ToolExecutionState terminal = new(f.Tool.Preparation, ToolExecutionLifecycleState.Terminal,
            ToolEffectKnowledge.KnownNotExecuted, CompletedAtUtc: f.Now,
            Result: new(f.Tool.Preparation.CallId, f.Tool.Preparation.ToolId, false, "synthetic non-execution"));
        f.Tools.States = Enumerable.Range(0, count).Select(i => terminal with
            { Preparation = terminal.Preparation with { ExecutionId = "terminal-" + i } }).ToArray();

        ExecutionDeliveryResult result = await f.ReadAsync();

        Assert.Equal(expected, result.Disposition);
        Assert.Equal(1000, f.Tools.LastQuery!.Take);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("thread")]
    public async Task UntrustworthyQueryRows_AreUnknown(string defect)
    {
        Fixture f = await Fixture.CreateAsync("start", true);
        f.Tools.States = defect switch
        {
            "duplicate" => [f.Tool, f.Tool],
            "session" => [f.Tool with { Preparation = f.Tool.Preparation with { SessionId = "foreign" } }],
            "agent" => [f.Tool with { Preparation = f.Tool.Preparation with { AgentId = "foreign" } }],
            "thread" => [f.Tool with { Preparation = f.Tool.Preparation with { ThreadId = "foreign" } }],
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, (await f.ReadAsync()).Disposition);
    }

    private static void AssertNotSubmitted(ExecutionDeliveryResult result)
    {
        Assert.NotNull(result);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Contains(result.Disposition, new[] { AgentExecutionContinuationDisposition.NeedReconciliation, AgentExecutionContinuationDisposition.Unknown });
    }

    private sealed class EarlyFixture
    {
        public AgentExecutionSnapshot Current { get; set; } = null!;
        public ExecutionContinuationPlan Plan { get; private set; } = null!;
        public string? PredecessorExitId { get; private set; }
        public long BoundVersion { get; private set; }
        public ExecutionActivationKind Kind { get; set; }
        public AgentRunJobDescriptor Delivery { get; private set; } = null!;
        public AgentRunJobPayload Payload { get; private set; } = null!;
        public ReadOnlyJobStore Jobs { get; } = new();

        public static async Task<EarlyFixture> CreateAsync(string flow)
        {
            Fixture live = await Fixture.CreateAsync(flow, true);
            ExecutionActivationReceipt activation = live.Current.Admission!.ActivationReceipt!;
            AgentExecutionActivationFence fence = AgentExecutionActivationFence.FromReceipt(activation) with
            { ContinuationRequestId = flow == "start" ? null : "request", StartRequestId = flow == "start" ? "request" : null };
            AgentProfile agent = AgentProfile.CreateBasic(live.Current.Scope.AgentId, "Synthetic", "Synthetic");
            EarlyFixture f = new()
            {
                Current = live.Current, PredecessorExitId = live.PredecessorExitId, Kind = activation.Kind,
                Plan = new(activation.AdmissionId, activation.ActivationId, activation.RunId)
                    { ActivationPayloadIdentity = activation.PayloadIdentity },
                Delivery = live.Job
            };
            f.Payload = flow == "approval"
                ? new(live.Job.JobId, AgentRunJobKind.ResumeApproval, agent,
                    ApprovalResumeRequest: new(live.Current.Scope.SessionId, live.Current.Record.PrimaryThreadId,
                        "approval", ApprovalDecisionKind.Approved) { ExecutionAdmission = fence })
                : new(live.Job.JobId, AgentRunJobKind.Run, agent,
                    RunRequest: new(live.Current.Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "synthetic input"),
                        live.Current.Record.PrimaryThreadId, Options: new AgentRunOptions(activation.RunId) { ExecutionAdmission = fence }));
            if (flow == "start")
            {
                f.BoundVersion = 2;
                f.Current = f.Current with
                {
                    Record = f.Current.Record with { Version = f.BoundVersion, LifecycleState = AgentExecutionLifecycleState.Created },
                    Admission = null,
                    Start = new("request", f.Current.Scope, f.Current.Record.AgentExecutionId, 1,
                        "fingerprint", "schema", f.Plan, f.BoundVersion, live.Now)
                };
            }
            else
            {
                RunExitReceipt predecessor = f.Current.AcceptedExitReceipt!;
                f.BoundVersion = predecessor.CommittedExecutionVersion + 1;
                ExecutionActivationReceipt previousActivation = new(predecessor.AgentExecutionId, predecessor.AdmissionId,
                    predecessor.AdmissionGeneration, 3, predecessor.RunId, predecessor.ActivationId, "previous-payload",
                    f.Current.Record.PrimaryThreadId, ExecutionActivationKind.Run, null, live.Now.AddMinutes(-3));
                ExecutionActivationEntryReceipt previousEntry = new(predecessor.AgentExecutionId, predecessor.AdmissionId,
                    predecessor.AdmissionGeneration, predecessor.EntryVersion, predecessor.RunId, predecessor.ActivationId,
                    "previous-payload", ExecutionActivationDeliveryKind.Job, "previous-job", live.Now.AddMinutes(-3));
                predecessor = predecessor with { EntryFingerprint = ExecutionBoundaryRules.EntryFingerprint(previousEntry) };
                f.Current = f.Current with
                {
                    Record = f.Current.Record with { Version = f.BoundVersion },
                    AcceptedExitReceipt = predecessor, ExitReceipts = [predecessor],
                    Admission = new(predecessor.AdmissionId, predecessor.AgentExecutionId, predecessor.AdmissionGeneration,
                        predecessor.RunId, f.Current.Scope, flow == "approval" ? ExecutionAdmissionPhase.Yielded : ExecutionAdmissionPhase.Closed,
                        live.Now.AddMinutes(-3), live.Now)
                    {
                        ActivationReceipt = previousActivation, EntryReceipt = previousEntry,
                        Boundary = new()
                        {
                            ExitReceipt = predecessor, ObservedCheckpoint = predecessor.CheckpointBinding,
                            RuntimeReferences = f.Current.References,
                            WorkItems = [new("runtime:" + ExecutionBoundaryRules.EntryFingerprint(previousEntry), ExecutionWorkKind.Runtime, ExecutionWorkOutcome.Settled)]
                        }
                    }
                };
            }
            return f;
        }

        public async Task<bool> ProvesAbsenceAsync(Func<CancellationToken, Task<AgentExecutionSnapshot?>>? reread = null)
        {
            string before = JsonSerializer.Serialize(Current);
            bool absent = await SubmittedExecutionDeliveryObservation.ProvesNoEarlyDeliveryAsync(Current, Plan, "request",
                BoundVersion, PredecessorExitId, Kind, Jobs,
                reread ?? (_ => Task.FromResult<AgentExecutionSnapshot?>(Current)), CancellationToken.None);
            Assert.Equal(before, JsonSerializer.Serialize(Current));
            Assert.Equal(0, Jobs.WriteAttempts);
            return absent;
        }
    }

    private sealed class ReadOnlyJobStore : IAgentRunJobStore
    {
        public IReadOnlyList<AgentRunJobDescriptor> Rows { get; set; } = [];
        public Dictionary<string, AgentRunJobPayload> Payloads { get; } = new(StringComparer.Ordinal);
        public AgentRunJobQuery? LastQuery { get; private set; }
        public string? ThrowOnRead { get; set; }
        public bool NullQuery { get; set; }
        public int WriteAttempts { get; private set; }
        public Task<AgentRunJobDescriptor?> GetAsync(string jobId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnRead == "get") throw new IOException("synthetic unavailable");
            return Task.FromResult(Rows.SingleOrDefault(x => x.JobId == jobId));
        }
        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(AgentRunJobQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            if (ThrowOnRead == "query") throw new IOException("synthetic unavailable");
            return Task.FromResult(NullQuery ? null! : Rows);
        }
        public Task<AgentRunJobPayload?> GetPayloadAsync(string jobId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnRead == "payload") throw new IOException("synthetic unavailable");
            return Task.FromResult(Payloads.GetValueOrDefault(jobId));
        }
        public Task<AgentRunResult?> GetResultAsync(string jobId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Observation must not infer authority from a run result.");
        public Task<bool> CreateAsync(AgentRunJobDescriptor job, AgentRunJobPayload payload, CancellationToken cancellationToken = default) => throw WriteDenied();
        public Task<AgentRunJobDescriptor?> TryAcquireAsync(string jobId, string ownerId, TimeSpan leaseDuration, DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default) => throw WriteDenied();
        public Task<AgentRunJobDescriptor> RenewLeaseAsync(AgentRunJobLeaseIdentity lease, TimeSpan leaseDuration, DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default) => throw WriteDenied();
        public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor finalJob,
            AgentRunResult? result, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw WriteDenied();
        public Task<AgentRunJobDescriptor?> TryRecoverAsync(AgentRunJobDescriptor observedExpiredJob, AgentRunJobDescriptor recoveredJob,
            DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw WriteDenied();
        public Task<AgentRunJobDescriptor?> TryRequestControlAsync(AgentRunJobDescriptor observedJob, AgentRunJobDescriptor requestedJob,
            CancellationToken cancellationToken = default) => throw WriteDenied();
        private InvalidOperationException WriteDenied()
        {
            WriteAttempts++;
            return new("Observation must not mutate Job authority.");
        }
    }

    private sealed class Fixture
    {
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public InMemoryToolExecutionStateStore Inner { get; } = new();
        public ReadOnlyToolStore Tools { get; private set; } = null!;
        public AgentExecutionSnapshot Current { get; set; } = null!;
        public AgentRunJobDescriptor Job { get; set; } = null!;
        public ToolExecutionState Tool { get; private set; } = null!;
        public string? PredecessorExitId { get; set; }

        public static async Task<Fixture> CreateAsync(string flow, bool started)
        {
            Fixture f = new();
            bool approval = flow == "approval";
            AgentExecutionScope scope = new("synthetic-session", "synthetic-agent");
            const string runId = "current-run", threadId = "synthetic-thread", executionId = "execution";
            ExecutionActivationKind kind = approval ? ExecutionActivationKind.ApprovalResume : ExecutionActivationKind.Run;
            ExecutionActivationReceipt activation = new(executionId, "admission", 10, 12, runId,
                "activation", "payload-identity", threadId, kind, approval ? "approval" : null, f.Now.AddMinutes(-2));
            string jobId = approval ? ExecutionContinuationRules.CreateApprovalResumeJobId(
                AgentExecutionActivationFence.FromReceipt(activation), scope.SessionId, scope.AgentId, threadId) : runId;
            ExecutionActivationEntryReceipt entry = new(executionId, "admission", 10, 13, runId,
                activation.ActivationId, activation.PayloadIdentity, ExecutionActivationDeliveryKind.Job, jobId, f.Now.AddMinutes(-2));
            AgentExecutionReferences references = AgentExecutionReferences.Empty;
            RunExitReceipt? predecessor = null;
            if (flow != "start")
            {
                string previousRun = approval ? runId : "previous-run";
                ExecutionCheckpointBinding checkpoint = new("checkpoint", "digest", "schema", previousRun, "previous-activation", threadId);
                references = new([previousRun], checkpoint.CheckpointId, ["previous-job"], approval ? ["approval"] : [],
                    ["previous-tool"], [], true);
                predecessor = new("previous-exit", executionId, "previous-admission", 2, "previous-activation", previousRun,
                    "previous-entry-fingerprint", 7, 8, approval ? ExecutionExitClassification.WaitingForApproval : ExecutionExitClassification.Returned,
                    checkpoint, new(references, []), approval ? new(ExecutionControlReferenceKind.Approval, "approval") : null,
                    f.Now.AddMinutes(-3)) { EntryVersion = 4 };
                f.PredecessorExitId = predecessor.ExitReceiptId;
            }
            ToolExecutionPreparation preparation = new("current-tool", approval ? ToolExecutionSourceKind.ApprovedContinuation : ToolExecutionSourceKind.Direct,
                scope.SessionId, threadId, scope.AgentId, runId, 1, 0, "synthetic.write", "current-call", "{}", f.Now.AddSeconds(-20),
                approval ? new("approval", "approval-claim") : null);
            Assert.Equal(ToolExecutionPrepareOutcome.Created, (await f.Inner.TryPrepareAsync(preparation)).Outcome);
            if (started) Assert.Equal(ToolExecutionStartOutcome.Started,
                (await f.Inner.TryStartAsync(new(preparation.ExecutionId, "tool-start-claim", f.Now.AddSeconds(-10)))).Outcome);
            f.Tool = (await f.Inner.GetToolExecutionStateAsync(preparation.ExecutionId))!;
            AgentExecutionReferences runtime = references with
            {
                RunIds = references.RunIds.Append(runId).Distinct(StringComparer.Ordinal).ToArray(),
                JobIds = references.JobIds.Append(jobId).ToArray(), ToolExecutionIds = references.ToolExecutionIds.Append(preparation.ExecutionId).ToArray()
            };
            f.Current = new(new(executionId, 20, "goal", threadId, null, AgentExecutionLifecycleState.Active,
                f.Now.AddMinutes(-4), f.Now), scope, references)
            {
                AcceptedExitReceipt = predecessor, ExitReceipts = predecessor is null ? [] : [predecessor],
                AcceptedHandoffReference = approval ? new(ExecutionControlReferenceKind.Approval, "approval") : null,
                Admission = new("admission", executionId, 10, runId, scope, ExecutionAdmissionPhase.Activated,
                    f.Now.AddMinutes(-2), f.Now)
                {
                    ReadyReceipt = new(executionId, "admission", 10, 11, runId, threadId, kind, activation.ApprovalId, f.Now.AddMinutes(-2)),
                    ActivationReceipt = activation, EntryReceipt = entry,
                    Boundary = new()
                    {
                        WorkItems = [new("runtime:" + ExecutionBoundaryRules.EntryFingerprint(entry), ExecutionWorkKind.Runtime, ExecutionWorkOutcome.InFlight),
                            new("tool-work", ExecutionWorkKind.Tool, ExecutionWorkOutcome.InFlight)],
                        RuntimeReferences = runtime
                    }
                }
            };
            f.Job = new(jobId, approval ? AgentRunJobKind.ResumeApproval : AgentRunJobKind.Run,
                AgentRunJobStatus.Running, scope.AgentId, scope.SessionId, threadId, f.Now.AddMinutes(-2),
                StartedAtUtc: f.Now.AddMinutes(-1), OwnerId: "original-owner", LeaseUntilUtc: f.Now.AddMinutes(30),
                HeartbeatAtUtc: f.Now.AddSeconds(-5), Attempt: 1);
            f.Tools = new(f.Inner);
            return f;
        }

        public async Task<ExecutionDeliveryResult> ReadAsync(
            Func<CancellationToken, Task<AgentExecutionSnapshot?>>? readExecution = null,
            Func<CancellationToken, Task<AgentRunJobDescriptor?>>? readJob = null)
        {
            string snapshotBefore = JsonSerializer.Serialize(Current);
            string jobBefore = JsonSerializer.Serialize(Job);
            ExecutionDeliveryResult result = await SubmittedExecutionDeliveryObservation.ReadAsync(Current, "admission", PredecessorExitId,
                Job, Tools, readExecution ?? (_ => Task.FromResult<AgentExecutionSnapshot?>(Current)),
                readJob ?? (_ => Task.FromResult<AgentRunJobDescriptor?>(Job)), CancellationToken.None);
            Assert.NotNull(result);
            Assert.Equal(snapshotBefore, JsonSerializer.Serialize(Current));
            Assert.Equal(jobBefore, JsonSerializer.Serialize(Job));
            Assert.Equal(0, Tools.WriteAttempts);
            return result;
        }
    }

    private sealed class ReadOnlyToolStore(InMemoryToolExecutionStateStore inner) : IToolExecutionStateStore
    {
        public ToolExecutionStateQuery? LastQuery { get; private set; }
        public IReadOnlyList<ToolExecutionState>? States { get; set; }
        public bool ThrowOnQuery { get; set; }
        public bool ReturnNull { get; set; }
        public int WriteAttempts { get; private set; }
        public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(ToolExecutionStateQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            if (ThrowOnQuery) throw new IOException("synthetic query failure");
            if (ReturnNull) return Task.FromResult<IReadOnlyList<ToolExecutionState>>(null!);
            return States is not null ? Task.FromResult(States) : inner.QueryToolExecutionStatesAsync(query, cancellationToken);
        }
        public Task<ToolExecutionState?> GetToolExecutionStateAsync(string executionId, CancellationToken cancellationToken = default) =>
            inner.GetToolExecutionStateAsync(executionId, cancellationToken);
        public Task<ToolExecutionPrepareResult> TryPrepareAsync(ToolExecutionPreparation preparation, CancellationToken cancellationToken = default) =>
            throw WriteDenied();
        public Task<ToolExecutionStartResult> TryStartAsync(ToolExecutionStartRequest request, CancellationToken cancellationToken = default) =>
            throw WriteDenied();
        public Task<ToolExecutionCompleteResult> TryCompleteAsync(ToolExecutionCompletion completion, CancellationToken cancellationToken = default) =>
            throw WriteDenied();
        private InvalidOperationException WriteDenied()
        {
            WriteAttempts++;
            return new("Observation must not mutate tool authority.");
        }
    }
}
