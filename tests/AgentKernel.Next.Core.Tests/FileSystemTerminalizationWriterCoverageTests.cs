using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Complements FileSystemTerminalizationClosureTests: original writers must
/// participate even when the eventual authority decision is conflict or idempotency.</summary>
public sealed class FileSystemTerminalizationWriterCoverageTests
{
    [Theory]
    [InlineData("approval-save")]
    [InlineData("approval-decision")]
    [InlineData("approval-claim")]
    [InlineData("approval-applied")]
    [InlineData("job-renew")]
    [InlineData("job-recover")]
    [InlineData("job-control")]
    [InlineData("execution-update")]
    [InlineData("admission-phase")]
    [InlineData("admission-ready")]
    [InlineData("admission-activate")]
    [InlineData("admission-entry")]
    [InlineData("start-bind")]
    [InlineData("continuation-bind")]
    [InlineData("boundary-begin")]
    [InlineData("boundary-commit")]
    [InlineData("boundary-commit-with-lease")]
    [InlineData("boundary-accept")]
    [InlineData("boundary-register")]
    public async Task Remaining_authority_writers_wait_for_same_root_guard(string operation)
    {
        await using TerminalizationFixture fixture = await TerminalizationFixture.CreateAsync("file",
            [TerminalizationFixture.HighToolId, TerminalizationFixture.LowToolId]);
        await fixture.RunToExitAsync();
        await fixture.DecideAndContinueAsync(ApprovalDecisionKind.Approved);

        AgentExecutionSnapshot snapshot = await fixture.CurrentAsync();
        AgentRunJobDescriptor job = (await fixture.Jobs.GetAsync(fixture.JobId!))!;
        ApprovalRequest approval = Assert.Single(await fixture.Kernel.ApprovalStore.QueryAsync(
            new(TerminalizationFixture.Scope.SessionId, TerminalizationFixture.ThreadId, TerminalizationFixture.Scope.AgentId)));
        ApprovalResolution resolution = (await fixture.Kernel.ApprovalStore.GetResolutionAsync(approval.ApprovalId))!;
        ApprovalContinuation continuation = (await fixture.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId))!;
        FileSystemAgentStore writer = new(fixture.Root);
        TaskCompletionSource attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.ClosureGuardAcquiring = () => attempted.TrySetResult();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        FileStream? held = new(Path.Combine(fixture.Root, ".authority-closure.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Task? mutation = null;
        try
        {
            mutation = InvokeWriter(operation, writer, snapshot, job, approval, resolution, continuation, timeout.Token);
            await attempted.Task.WaitAsync(timeout.Token);
            Assert.False(mutation.IsCompleted);
            await held.DisposeAsync();
            held = null;

            if (operation == "job-renew")
            {
                // The real delivery is already terminal. A stale owner must still take
                // the guard before reading authority and rejecting its lease renewal.
                await Assert.ThrowsAsync<AgentRunJobLeaseOwnershipLostException>(
                    () => mutation.WaitAsync(timeout.Token));
            }
            else
            {
                await mutation.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            if (held is not null) await held.DisposeAsync();
            timeout.Cancel();
            if (mutation is not null)
            {
                // Observe a timed-out/failed writer after releasing the root lock so
                // fixture disposal never races an abandoned file mutation task.
                try { await mutation.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) { }
                catch (AgentRunJobLeaseOwnershipLostException) when (operation == "job-renew") { }
            }
        }
    }

    private static Task InvokeWriter(string operation, FileSystemAgentStore writer,
        AgentExecutionSnapshot snapshot, AgentRunJobDescriptor job, ApprovalRequest approval,
        ApprovalResolution resolution, ApprovalContinuation continuation, CancellationToken cancellationToken)
    {
        ExecutionAdmissionClaim admission = snapshot.Admission!;
        ExecutionActivationReceipt activation = admission.ActivationReceipt!;
        ExecutionActivationEntryReceipt entry = admission.EntryReceipt!;
        ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(snapshot);
        RunExitReceipt exit = snapshot.AcceptedExitReceipt!;
        ExecutionBoundaryCommitRequest commit = new(fence with { ExecutionVersion = exit.ExpectedExecutionVersion },
            exit.ExitReceiptId, exit.Classification, exit.CheckpointBinding, exit.AuthoritySeal, exit.ControlReference)
        { CandidateIdentity = exit.CandidateIdentity };
        ExecutionStartRecord start = snapshot.Start!;
        ExecutionContinuationRecord boundContinuation = Assert.Single(snapshot.Continuations);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        // This observation is intentionally stale relative to the durable terminal Job.
        // It satisfies control request shape, then must be rejected by original CAS.
        AgentRunJobDescriptor staleRunning = job with
        {
            Status = AgentRunJobStatus.Running,
            CompletedAtUtc = null,
            LeaseUntilUtc = now.AddMinutes(5),
            HeartbeatAtUtc = now
        };

        return operation switch
        {
            "approval-save" => writer.SaveAsync(approval, cancellationToken),
            "approval-decision" => writer.TryRecordDecisionAsync(approval, resolution, cancellationToken),
            "approval-claim" => writer.TryClaimContinuationAsync(new(continuation.ApprovalId, continuation.ClaimId,
                continuation.SessionId, continuation.ThreadId, continuation.AgentId, continuation.CheckpointId,
                continuation.SourceRunId, continuation.ToolCallId, continuation.ClaimedAtUtc), cancellationToken),
            "approval-applied" => writer.TryMarkContinuationAppliedAsync(continuation.Identity,
                continuation.AppliedAtUtc!.Value, cancellationToken),
            "job-renew" => writer.RenewLeaseAsync(AgentRunJobLeaseIdentity.FromDescriptor(job),
                TimeSpan.FromSeconds(30), now, cancellationToken),
            "job-recover" => writer.TryRecoverAsync(job, job with
            {
                Status = AgentRunJobStatus.Queued, OwnerId = null, LeaseUntilUtc = null, HeartbeatAtUtc = null
            }, now, cancellationToken),
            "job-control" => writer.TryRequestControlAsync(staleRunning,
                staleRunning with { Status = AgentRunJobStatus.CancelRequested }, cancellationToken),
            "execution-update" => writer.UpdateCasAsync(new(snapshot.Scope, snapshot.Record.AgentExecutionId,
                snapshot.Record.Version - 1, snapshot.Record.LifecycleState, snapshot.References), cancellationToken),
            "admission-phase" => writer.UpdateAdmissionPhaseAsync(new(snapshot.Scope, snapshot.Record.AgentExecutionId,
                snapshot.Record.Version, admission.AdmissionId, ExecutionAdmissionPhase.Reserved, ExecutionAdmissionPhase.Closed), cancellationToken),
            "admission-ready" => writer.TryMarkAdmissionReadyAsync(new(snapshot.Scope, snapshot.Record.AgentExecutionId,
                snapshot.Record.Version, admission.AdmissionId, admission.ExecutionVersion, admission.RunId,
                snapshot.Record.PrimaryThreadId, activation.Kind, activation.ApprovalId), cancellationToken),
            "admission-activate" => writer.TryActivateAdmissionAsync(new(snapshot.Scope, snapshot.Record.AgentExecutionId,
                snapshot.Record.Version, admission.AdmissionId, admission.ExecutionVersion, admission.RunId,
                ExecutionAdmissionPhase.Ready, activation.ActivationId, activation.PayloadIdentity,
                snapshot.Record.PrimaryThreadId, activation.Kind, activation.ApprovalId), cancellationToken),
            "admission-entry" => writer.TryEnterActivatedAdmissionAsync(new(snapshot.Scope, snapshot.Record.AgentExecutionId,
                snapshot.Record.Version, admission.AdmissionId, admission.ExecutionVersion, admission.RunId,
                entry.ActivationId, entry.PayloadIdentity, entry.DeliveryKind, entry.DeliveryId), cancellationToken),
            "start-bind" => writer.TryBindStartAsync(new(start.RequestId, start.Scope, start.AgentExecutionId,
                start.ExpectedExecutionVersion, start.Fingerprint, start.Schema, start.Plan, snapshot.StartPayload!.Payload), cancellationToken),
            "continuation-bind" => writer.TryBindContinuationAsync(new(boundContinuation.RequestId,
                boundContinuation.Scope, boundContinuation.AgentExecutionId, boundContinuation.ExpectedExecutionVersion,
                boundContinuation.PredecessorExitReceiptId, boundContinuation.Fingerprint, boundContinuation.Schema,
                boundContinuation.Intent, boundContinuation.Plan,
                Assert.Single(snapshot.ContinuationPayloads).Payload), cancellationToken),
            "boundary-begin" => writer.BeginHandoffAsync(new(fence, "new-exit"), cancellationToken),
            "boundary-commit" => writer.CommitBoundaryAsync(commit, cancellationToken),
            "boundary-commit-with-lease" => writer.CommitBoundaryWithJobLeaseAsync(commit,
                AgentRunJobLeaseIdentity.FromDescriptor(job), cancellationToken),
            "boundary-accept" => writer.AcceptHandoffAsync(new(fence, exit.ExitReceiptId,
                new(ExecutionControlReferenceKind.HostDecision, "not-a-yield")), cancellationToken),
            "boundary-register" => writer.RegisterAuthorityReferencesAsync(new(fence,
                Assert.Single(admission.Boundary!.WorkItems, w => w.Kind == ExecutionWorkKind.Runtime).WorkId,
                AgentExecutionReferences.Empty), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }
}
