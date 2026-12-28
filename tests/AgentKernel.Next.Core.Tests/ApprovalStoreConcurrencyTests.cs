using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ApprovalStoreConcurrencyTests
{
    [Fact]
    public Task InMemoryStore_ProvidesAtomicDecisionAndContinuationClaimSemantics()
    {
        InMemoryApprovalStore store = new();
        return AssertAtomicSemanticsAsync(store, store);
    }

    [Fact]
    public async Task FileSystemStore_TwoInstancesProvideAtomicDecisionAndContinuationClaimSemantics()
    {
        string root = CreateTempDirectory();
        try
        {
            await AssertAtomicSemanticsAsync(
                new FileSystemAgentStore(root),
                new FileSystemAgentStore(root));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task SqliteStore_TwoInstancesProvideAtomicDecisionAndContinuationClaimSemantics()
    {
        string root = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(root, "approval-claims.db");
            await AssertAtomicSemanticsAsync(
                new SqliteAgentStore(databasePath),
                new SqliteAgentStore(databasePath));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static async Task AssertAtomicSemanticsAsync(
        IApprovalStore firstStore,
        IApprovalStore secondStore)
    {
        ApprovalRequest requestConflict = CreateApproval("decision-conflict");
        await firstStore.SaveAsync(requestConflict);
        await secondStore.SaveAsync(requestConflict);
        ApprovalRequest substitutedPending = requestConflict with
        {
            ToolCall = requestConflict.ToolCall! with { ArgumentsJson = "{\"substituted\":true}" }
        };
        InvalidOperationException pendingSubstitution = await Assert.ThrowsAsync<InvalidOperationException>(
            () => secondStore.SaveAsync(substitutedPending));
        Assert.Contains("is immutable", pendingSubstitution.Message, StringComparison.Ordinal);
        Assert.Equal(
            requestConflict.ToolCall?.ArgumentsJson,
            (await firstStore.GetAsync(requestConflict.ApprovalId))?.ToolCall?.ArgumentsJson);
        Assert.Null(await firstStore.GetResolutionAsync(requestConflict.ApprovalId));

        ApprovalDecisionCommitResult staleDecision = await firstStore.TryRecordDecisionAsync(
            substitutedPending,
            CreateResolution(requestConflict.ApprovalId, ApprovalDecisionKind.Approved));
        Assert.Equal(ApprovalDecisionCommitOutcome.ApprovalChanged, staleDecision.Outcome);
        Assert.Null(await firstStore.GetResolutionAsync(requestConflict.ApprovalId));

        ApprovalRequest legacyPlaceholder = CreateApproval("legacy-placeholder") with
        {
            ToolDefinition = null,
            ToolCall = null
        };
        await firstStore.SaveAsync(legacyPlaceholder);
        ApprovalRequest migratedLegacyPlaceholder = legacyPlaceholder with
        {
            Checkpoint = legacyPlaceholder.Checkpoint with { Iteration = 2 }
        };
        await secondStore.SaveAsync(migratedLegacyPlaceholder);
        Assert.Equal(2, (await firstStore.GetAsync(legacyPlaceholder.ApprovalId))?.Checkpoint.Iteration);

        (ApprovalDecisionCommitResult approved, ApprovalDecisionCommitResult rejected) = await RaceAsync(
            () => firstStore.TryRecordDecisionAsync(requestConflict, CreateResolution(
                requestConflict.ApprovalId,
                ApprovalDecisionKind.Approved)),
            () => secondStore.TryRecordDecisionAsync(requestConflict, CreateResolution(
                requestConflict.ApprovalId,
                ApprovalDecisionKind.Rejected)));
        Assert.Equal(
            new[] { ApprovalDecisionCommitOutcome.Recorded, ApprovalDecisionCommitOutcome.Conflict },
            new[] { approved.Outcome, rejected.Outcome }.Order().ToArray());

        ApprovalResolution? authoritativeConflict =
            await secondStore.GetResolutionAsync(requestConflict.ApprovalId);
        Assert.NotNull(authoritativeConflict);
        ApprovalDecisionKind recordedDecision = approved.Outcome == ApprovalDecisionCommitOutcome.Recorded
            ? ApprovalDecisionKind.Approved
            : ApprovalDecisionKind.Rejected;
        Assert.Equal(recordedDecision, authoritativeConflict.Decision);
        InvalidOperationException payloadConflict = await Assert.ThrowsAsync<InvalidOperationException>(
            () => secondStore.SaveAsync(requestConflict with
            {
                ToolCall = requestConflict.ToolCall! with { ArgumentsJson = "{\"value\":2}" }
            }));
        Assert.Contains("is immutable", payloadConflict.Message, StringComparison.Ordinal);

        ApprovalRequest requestDuplicate = CreateApproval("decision-duplicate");
        await firstStore.SaveAsync(requestDuplicate);
        (ApprovalDecisionCommitResult duplicateA, ApprovalDecisionCommitResult duplicateB) = await RaceAsync(
            () => firstStore.TryRecordDecisionAsync(requestDuplicate, CreateResolution(
                requestDuplicate.ApprovalId,
                ApprovalDecisionKind.Approved,
                comment: "first")),
            () => secondStore.TryRecordDecisionAsync(requestDuplicate, CreateResolution(
                requestDuplicate.ApprovalId,
                ApprovalDecisionKind.Approved,
                comment: "second")));
        Assert.Equal(
            new[] { ApprovalDecisionCommitOutcome.Recorded, ApprovalDecisionCommitOutcome.Idempotent },
            new[] { duplicateA.Outcome, duplicateB.Outcome }.Order().ToArray());
        Assert.Equal(
            ApprovalDecisionKind.Approved,
            (await secondStore.GetResolutionAsync(requestDuplicate.ApprovalId))?.Decision);

        // Simulates restart after the decision commit and before the continuation claim:
        // the reopened/second store can still acquire the one claim.
        ApprovalContinuationClaimRequest claimA = CreateClaim(requestDuplicate, "claim-a");
        ApprovalContinuationClaimRequest claimB = CreateClaim(requestDuplicate, "claim-b");
        (ApprovalContinuationClaimResult claimResultA, ApprovalContinuationClaimResult claimResultB) =
            await RaceAsync(
                () => firstStore.TryClaimContinuationAsync(claimA),
                () => secondStore.TryClaimContinuationAsync(claimB));
        Assert.Equal(
            new[] { ApprovalContinuationClaimOutcome.Claimed, ApprovalContinuationClaimOutcome.AlreadyClaimed },
            new[] { claimResultA.Outcome, claimResultB.Outcome }.Order().ToArray());

        ApprovalContinuation? winner =
            claimResultA.Outcome == ApprovalContinuationClaimOutcome.Claimed
                ? claimResultA.Continuation
                : claimResultB.Continuation;
        Assert.NotNull(winner);
        ApprovalContinuation? persistedClaim =
            await secondStore.GetContinuationAsync(requestDuplicate.ApprovalId);
        Assert.NotNull(persistedClaim);
        Assert.Equal(winner, persistedClaim);
        Assert.Equal(ApprovalContinuationState.Claimed, persistedClaim.State);

        // A restart after claim cannot silently take ownership. Claimed means completion is unknown.
        ApprovalContinuationClaimResult restartedClaim = await secondStore.TryClaimContinuationAsync(
            CreateClaim(requestDuplicate, "claim-after-restart"));
        Assert.Equal(ApprovalContinuationClaimOutcome.AlreadyClaimed, restartedClaim.Outcome);
        Assert.Equal(winner.ClaimId, restartedClaim.Continuation?.ClaimId);

        Assert.Equal(
            ApprovalContinuationCompletionOutcome.StaleClaim,
            await firstStore.TryMarkContinuationAppliedAsync(
                new ApprovalContinuationClaimIdentity(requestDuplicate.ApprovalId, "stale-claim"),
                FixedNow.AddMinutes(1)));
        Assert.Equal(
            ApprovalContinuationCompletionOutcome.Applied,
            await secondStore.TryMarkContinuationAppliedAsync(winner.Identity, FixedNow.AddMinutes(2)));
        Assert.Equal(
            ApprovalContinuationCompletionOutcome.Idempotent,
            await firstStore.TryMarkContinuationAppliedAsync(winner.Identity, FixedNow.AddMinutes(3)));
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await secondStore.GetContinuationAsync(requestDuplicate.ApprovalId))?.State);

        ApprovalRequest rejectedRequest = CreateApproval("rejected");
        await firstStore.SaveAsync(rejectedRequest);
        Assert.Equal(
            ApprovalDecisionCommitOutcome.Recorded,
            (await firstStore.TryRecordDecisionAsync(rejectedRequest, CreateResolution(
                rejectedRequest.ApprovalId,
                ApprovalDecisionKind.Rejected))).Outcome);
        Assert.Equal(
            ApprovalContinuationClaimOutcome.DecisionNotApproved,
            (await secondStore.TryClaimContinuationAsync(
                CreateClaim(rejectedRequest, "rejected-claim"))).Outcome);

        ApprovalRequest legacyRequest = CreateApproval("legacy");
        await firstStore.SaveAsync(legacyRequest);
        Assert.Equal(
            ApprovalDecisionCommitOutcome.Recorded,
            (await firstStore.TryRecordDecisionAsync(legacyRequest, new ApprovalResolution(
                legacyRequest.ApprovalId,
                ApprovalDecisionKind.Approved,
                FixedNow))).Outcome);
        Assert.Equal(
            ApprovalContinuationClaimOutcome.DecisionProtocolUnknown,
            (await secondStore.TryClaimContinuationAsync(
                CreateClaim(legacyRequest, "legacy-claim"))).Outcome);

        ApprovalRequest identityRequest = CreateApproval("identity");
        await firstStore.SaveAsync(identityRequest);
        await firstStore.TryRecordDecisionAsync(identityRequest, CreateResolution(
            identityRequest.ApprovalId,
            ApprovalDecisionKind.Approved));
        Assert.Equal(
            ApprovalContinuationClaimOutcome.IdentityMismatch,
            (await secondStore.TryClaimContinuationAsync(
                CreateClaim(identityRequest, "wrong-tool") with { ToolCallId = "other-call" })).Outcome);
        Assert.Equal(
            ApprovalContinuationClaimOutcome.IdentityMismatch,
            (await secondStore.TryClaimContinuationAsync(
                CreateClaim(identityRequest, "wrong-run") with { SourceRunId = "other-run" })).Outcome);
        Assert.Equal(
            ApprovalContinuationClaimOutcome.IdentityMismatch,
            (await secondStore.TryClaimContinuationAsync(
                CreateClaim(identityRequest, "wrong-thread") with { ThreadId = "other-thread" })).Outcome);

        Assert.Equal(
            ApprovalContinuationCompletionOutcome.NotFound,
            await secondStore.TryMarkContinuationAppliedAsync(
                new ApprovalContinuationClaimIdentity("unrelated-approval", winner.ClaimId),
                FixedNow.AddMinutes(4)));
    }

    private static readonly DateTimeOffset FixedNow =
        new(2026, 9, 9, 0, 0, 0, TimeSpan.Zero);

    private static ApprovalRequest CreateApproval(string suffix)
    {
        string approvalId = $"approval-{suffix}";
        string sessionId = $"session-{suffix}";
        string threadId = $"thread-{suffix}";
        string agentId = "agent-approval-claims";
        string runId = $"run-{suffix}";
        string callId = $"call-{suffix}";
        SessionDescriptor session = new(sessionId, agentId, FixedNow);
        ConversationThread thread = new(
            threadId,
            sessionId,
            agentId,
            ConversationThreadStatus.WaitingForApproval,
            FixedNow,
            FixedNow);
        WorkflowCheckpoint checkpoint = new(
            $"checkpoint-{suffix}",
            threadId,
            sessionId,
            agentId,
            1,
            WorkflowCheckpointKind.AwaitingApproval,
            FixedNow,
            ApprovalId: approvalId,
            Metadata: new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.RunId] = runId
            });

        return new ApprovalRequest(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Approve action",
            "Approve the test action.",
            FixedNow,
            checkpoint,
            new ToolDefinition(
                "test.tool",
                "Test Tool",
                "A deterministic test tool.",
                ToolRiskLevel.High,
                RequiresConfirmation: true,
                Metadata: new Dictionary<string, string> { ["provider"] = "test" },
                RequiredScopes: new[]
                {
                    new CapabilityScope(
                        "resource",
                        suffix,
                        Metadata: new Dictionary<string, string> { ["scope"] = "exact" })
                }),
            new ToolCall(callId, "test.tool", "{\"value\":1}"));
    }

    private static ApprovalResolution CreateResolution(
        string approvalId,
        ApprovalDecisionKind decision,
        string? comment = null) =>
        new(
            approvalId,
            decision,
            FixedNow,
            comment,
            Code: ApprovalResolutionCodes.FromDecision(decision),
            Metadata: new Dictionary<string, string>
            {
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            });

    private static ApprovalContinuationClaimRequest CreateClaim(
        ApprovalRequest approval,
        string claimId) =>
        new(
            approval.ApprovalId,
            claimId,
            approval.Session.SessionId,
            approval.Thread.ThreadId,
            approval.Thread.AgentId,
            approval.Checkpoint.CheckpointId,
            approval.Checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId],
            approval.ToolCall?.CallId,
            FixedNow);

    private static async Task<(T First, T Second)> RaceAsync<T>(
        Func<Task<T>> first,
        Func<Task<T>> second)
    {
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int ready = 0;

        async Task<T> StartAsync(Func<Task<T>> operation)
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                start.SetResult();
            }

            await start.Task;
            return await operation();
        }

        Task<T> firstTask = StartAsync(first);
        Task<T> secondTask = StartAsync(second);
        await Task.WhenAll(firstTask, secondTask);
        return (await firstTask, await secondTask);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "agentkernel-next-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
