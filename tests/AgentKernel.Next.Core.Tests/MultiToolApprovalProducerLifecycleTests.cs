using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class MultiToolApprovalProducerLifecycleTests
{
    [Fact]
    public async Task ApprovalThenLowRiskSibling_ResumesWholeOrderedBatchExactlyOnce()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: false);
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
        Assert.Equal(ApprovalContinuationState.Applied,
            (await scenario.Approvals.GetContinuationAsync(pending.PendingApproval!.ApprovalId))?.State);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, await ReadRawToolCallIdsAsync(scenario));
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, ReadProviderToolCallIds(scenario.Model.Requests[1]));
    }

    [Fact]
    public async Task LowRiskThenApprovalSibling_PreservesOrdinalAcrossPauseAndResume()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: false, requiresApprovalB: true);
        AgentRunResult pending = await StartAsync(scenario);

        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
        ToolExecutionState executionB = Assert.Single(
            await scenario.Executions.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(CallId: "call_01_jUFOKrIlqd4BSLo4QUAV6214")));
        Assert.Equal(1, executionB.Preparation.ToolOrdinal);
    }

    [Fact]
    public async Task TwoApprovalSiblings_HaveDistinctClaimsAndEachExecutesOnce()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: true);
        AgentRunResult pendingA = await StartAsync(scenario);
        AgentRunResult pendingB = await ResumeAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.NotNull(pendingB.PendingApproval);
        Assert.NotEqual(pendingA.PendingApproval!.ApprovalId, pendingB.PendingApproval!.ApprovalId);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.False(pendingB.PendingApproval!.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationClaimId) ?? false);
        Assert.False(pendingB.PendingApproval.Checkpoint.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationClaimId) ?? false);
        Assert.False(pendingB.PendingApproval.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationState) ?? false);
        Assert.False(pendingB.PendingApproval.Checkpoint.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationState) ?? false);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pendingB.PendingApproval,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        ApprovalContinuation continuationA = Assert.IsType<ApprovalContinuation>(
            await scenario.Approvals.GetContinuationAsync(pendingA.PendingApproval.ApprovalId));
        ApprovalContinuation continuationB = Assert.IsType<ApprovalContinuation>(
            await scenario.Approvals.GetContinuationAsync(pendingB.PendingApproval.ApprovalId));
        Assert.NotEqual(continuationA.ClaimId, continuationB.ClaimId);
        Assert.Equal(ApprovalContinuationState.Applied, continuationA.State);
        Assert.Equal(ApprovalContinuationState.Applied, continuationB.State);
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
    }

    [Fact]
    public async Task ApprovedBatch_DoesNotLeakClaimMetadataIntoNextModelTurnApproval()
    {
        ToolCall nextTurnCall = new(
            "call-next-turn-approval",
            "windows.screen.capture",
            "{}");
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: false,
            modelResponses:
            [
                new ModelCompletionResponse(
                    new MultimodalMessage(
                        "3899b96a174e4f1588907f97a2e0b364",
                        MessageRole.Assistant,
                        new MessagePart[] { new TextMessagePart(string.Empty) },
                        DateTimeOffset.UnixEpoch,
                        ToolCalls: Calls),
                    Calls),
                new ModelCompletionResponse(
                    new MultimodalMessage(
                        "assistant-next-turn",
                        MessageRole.Assistant,
                        new MessagePart[] { new TextMessagePart(string.Empty) },
                        DateTimeOffset.UnixEpoch,
                        ToolCalls: new[] { nextTurnCall }),
                    new[] { nextTurnCall })
            ]);
        AgentRunResult pendingA = await StartAsync(scenario);

        AgentRunResult pendingNextTurn = await ResumeAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Approved);

        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pendingNextTurn.PendingApproval);
        Assert.Equal(nextTurnCall.CallId, approval.ToolCall?.CallId);
        Assert.False(approval.Metadata?.ContainsKey(ApprovalMetadataKeys.ContinuationClaimId) ?? false);
        Assert.False(approval.Checkpoint.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationClaimId) ?? false);
        Assert.False(approval.Metadata?.ContainsKey(ApprovalMetadataKeys.ContinuationState) ?? false);
        Assert.False(approval.Checkpoint.Metadata?.ContainsKey(
            ApprovalMetadataKeys.ContinuationState) ?? false);
    }

    [Fact]
    public async Task RejectedFirstSibling_StillAccountsLowRiskSibling_WithoutFakeExecution()
    {
        ToolCall[] acceptanceCalls =
        [
            new ToolCall("call_00_k0Rh3CDPp3yLcZxjwJwz3097", "windows.screen.capture", "{}"),
            new ToolCall("call_01_GE6zvWe7nmh7NLpvZHJY9532", "windows.ui.inspect_tree", "{}")
        ];
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: false,
            toolCalls: acceptanceCalls,
            assistantMessageId: "5464a5ffba6546b88d719bea61739235");
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Rejected);

        Assert.True(completed.IsCompleted);
        Assert.NotEqual(WorkflowCheckpointKind.ApprovalRejected, completed.Checkpoint?.Kind);
        Assert.Equal(2, scenario.Model.Requests.Count);
        Assert.Equal(new[] { "call_01_GE6zvWe7nmh7NLpvZHJY9532" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pending.PendingApproval!.ApprovalId));
        Assert.Empty(await scenario.Executions.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: "call_00_k0Rh3CDPp3yLcZxjwJwz3097")));
        ToolExecutionState executionB = Assert.Single(
            await scenario.Executions.QueryToolExecutionStatesAsync(
                new ToolExecutionStateQuery(CallId: "call_01_GE6zvWe7nmh7NLpvZHJY9532")));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, executionB.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, executionB.EffectKnowledge);
        Assert.Equal(new[] { "call_01_GE6zvWe7nmh7NLpvZHJY9532" }, await ReadRawToolCallIdsAsync(scenario));
        Assert.Equal(acceptanceCalls.Select(call => call.CallId), ReadProviderToolCallIds(scenario.Model.Requests[1]));
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], acceptanceCalls);
        await AssertConversationOnlyDispositionAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Rejected);
        await AssertPerCallDispositionProseAsync(
            scenario,
            "The pending tool call was not approved and was not executed.");
    }

    [Fact]
    public async Task CancelledFirstSibling_IsPerCallDispositionAndStillAccountsLowRiskSibling()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: false);
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Cancelled);

        Assert.True(completed.IsCompleted);
        Assert.NotEqual(WorkflowCheckpointKind.ApprovalRejected, completed.Checkpoint?.Kind);
        Assert.Equal(2, scenario.Model.Requests.Count);
        Assert.Equal(new[] { "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pending.PendingApproval!.ApprovalId));
        Assert.Empty(await scenario.Executions.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: "call_00_jXnN5q2JiXPdAd5pno7o6219")));
        Assert.Equal(new[] { "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, await ReadRawToolCallIdsAsync(scenario));

        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, ReadProviderToolCallIds(scenario.Model.Requests[1]));
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
        await AssertConversationOnlyDispositionAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Cancelled);
        await AssertPerCallDispositionProseAsync(
            scenario,
            "The pending tool call was cancelled and was not executed.");
    }

    [Fact]
    public async Task ApprovedFirstRejectedSecond_LeavesOnlyFirstRawExecutionAndCompletesProviderGroup()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: true);
        AgentRunResult pendingA = await StartAsync(scenario);
        AgentRunResult pendingB = await ResumeAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Approved);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pendingB.PendingApproval!,
            ApprovalDecisionKind.Rejected);

        Assert.True(completed.IsCompleted);
        Assert.NotEqual(WorkflowCheckpointKind.ApprovalRejected, completed.Checkpoint?.Kind);
        Assert.Equal(2, scenario.Model.Requests.Count);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pendingB.PendingApproval!.ApprovalId));
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, await ReadRawToolCallIdsAsync(scenario));
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, ReadProviderToolCallIds(scenario.Model.Requests[1]));
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await scenario.Approvals.GetContinuationAsync(pendingA.PendingApproval!.ApprovalId))?.State);
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
        await AssertConversationOnlyDispositionAsync(
            scenario,
            pendingB.PendingApproval!,
            ApprovalDecisionKind.Rejected);
        await AssertPerCallDispositionProseAsync(
            scenario,
            "The pending tool call was not approved and was not executed.");
    }

    [Fact]
    public async Task SingleRejectedCall_CompletesBatchAndContinuesProviderWithoutExecution()
    {
        ToolCall onlyCall = Calls[0];
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: false,
            toolCalls: new[] { onlyCall });
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Rejected);

        Assert.True(completed.IsCompleted);
        Assert.NotEqual(WorkflowCheckpointKind.ApprovalRejected, completed.Checkpoint?.Kind);
        Assert.Equal(2, scenario.Model.Requests.Count);
        Assert.Empty(scenario.Executor.Calls);
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pending.PendingApproval!.ApprovalId));
        Assert.Empty(await scenario.Executions.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: onlyCall.CallId)));
        Assert.Empty(await ReadRawToolCallIdsAsync(scenario));
        Assert.Equal(new[] { onlyCall.CallId }, ReadProviderToolCallIds(scenario.Model.Requests[1]));
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], new[] { onlyCall });
        await AssertConversationOnlyDispositionAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Rejected);
    }

    [Fact]
    public async Task RejectedFirstApprovalSecond_PreservesSecondCursorAndDoesNotReplayEitherCall()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: true);
        AgentRunResult pendingA = await StartAsync(scenario);
        AgentRunResult pendingB = await ResumeAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Rejected);

        Assert.NotNull(pendingB.PendingApproval);
        Assert.Equal("call_01_jUFOKrIlqd4BSLo4QUAV6214", pendingB.PendingApproval!.ToolCall?.CallId);
        Assert.Empty(scenario.Executor.Calls);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pendingB.PendingApproval,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(2, scenario.Model.Requests.Count);
        Assert.Equal(new[] { "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pendingA.PendingApproval!.ApprovalId));
        Assert.Equal(ApprovalContinuationState.Applied,
            (await scenario.Approvals.GetContinuationAsync(pendingB.PendingApproval.ApprovalId))?.State);
        AssertProviderToolGroupIsTerminal(scenario.Model.Requests[1], Calls);
        await AssertConversationOnlyDispositionAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Rejected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResumeAsync(
            scenario,
            pendingB.PendingApproval,
            ApprovalDecisionKind.Approved));
        Assert.Equal(new[] { "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
    }

    [Fact]
    public async Task RuntimeRecreationAtApprovalCursor_RecoversRemainingSiblingFromDurableFacts()
    {
        Scenario scenario = CreateScenario(requiresApprovalA: true, requiresApprovalB: false);
        AgentRunResult pending = await StartAsync(scenario);
        scenario = scenario with { Runtime = CreateRuntime(scenario) };

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, await ReadRawToolCallIdsAsync(scenario));
    }

    [Fact]
    public async Task TerminalFailureResult_ContinuesIndependentSiblingWithoutReplay()
    {
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: false,
            failedCallId: "call_00_jXnN5q2JiXPdAd5pno7o6219");
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        ToolExecutionState failed = Assert.Single(await scenario.Executions.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: "call_00_jXnN5q2JiXPdAd5pno7o6219")));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, failed.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, failed.EffectKnowledge);
    }

    [Fact]
    public async Task TimeoutOutcome_IsTerminalAndContinuesIndependentSiblingWithoutReplay()
    {
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: false,
            throwingCallId: "call_00_jXnN5q2JiXPdAd5pno7o6219");
        AgentRunResult pending = await StartAsync(scenario);

        AgentRunResult completed = await ResumeAsync(
            scenario,
            pending.PendingApproval!,
            ApprovalDecisionKind.Approved);

        Assert.True(completed.IsCompleted);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
        ToolExecutionState unknown = Assert.Single(await scenario.Executions.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: "call_00_jXnN5q2JiXPdAd5pno7o6219")));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, unknown.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, unknown.EffectKnowledge);
        Assert.Equal(
            ApprovalContinuationState.Applied,
            (await scenario.Approvals.GetContinuationAsync(pending.PendingApproval!.ApprovalId))?.State);

        InvalidOperationException duplicate = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ResumeAsync(scenario, pending.PendingApproval, ApprovalDecisionKind.Approved));
        Assert.Contains("AlreadyClaimed", duplicate.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219", "call_01_jUFOKrIlqd4BSLo4QUAV6214" }, scenario.Executor.Calls.Select(x => x.CallId));
    }

    [Fact]
    public async Task StartedUnknownPriorSibling_FailsClosedWithoutReplayOrAdvancing()
    {
        OverrideReadToolExecutionStore executions = new(new InMemoryToolExecutionStateStore());
        Scenario scenario = CreateScenario(
            requiresApprovalA: false,
            requiresApprovalB: true,
            executions: executions);
        AgentRunResult pendingB = await StartAsync(scenario);
        ToolExecutionState terminalA = Assert.Single(await executions.Inner.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: "call_00_jXnN5q2JiXPdAd5pno7o6219")));
        executions.Override = terminalA with
        {
            Lifecycle = ToolExecutionLifecycleState.Started,
            EffectKnowledge = ToolEffectKnowledge.Unknown,
            CompletedAtUtc = null,
            Result = null
        };

        InvalidOperationException failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            ResumeAsync(scenario, pendingB.PendingApproval!, ApprovalDecisionKind.Approved));

        Assert.Contains("tool.batch.authorityInconsistent", failure.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pendingB.PendingApproval!.ApprovalId));
    }

    [Fact]
    public async Task TamperedAppliedContinuation_FailsClosedBeforeNextApprovalClaimOrExecution()
    {
        OverrideReadApprovalStore approvals = new(new InMemoryApprovalStore());
        Scenario scenario = CreateScenario(
            requiresApprovalA: true,
            requiresApprovalB: true,
            approvals: approvals);
        AgentRunResult pendingA = await StartAsync(scenario);
        AgentRunResult pendingB = await ResumeAsync(
            scenario,
            pendingA.PendingApproval!,
            ApprovalDecisionKind.Approved);
        ApprovalContinuation continuationA = Assert.IsType<ApprovalContinuation>(
            await approvals.Inner.GetContinuationAsync(pendingA.PendingApproval!.ApprovalId));
        approvals.Override = continuationA with { SourceRunId = "tampered-run" };

        InvalidOperationException failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            ResumeAsync(scenario, pendingB.PendingApproval!, ApprovalDecisionKind.Approved));

        Assert.Contains("tool.batch.authorityInconsistent", failure.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await approvals.Inner.GetContinuationAsync(pendingB.PendingApproval!.ApprovalId));
    }

    [Fact]
    public async Task TamperedRawToolResultPayload_FailsClosedBeforeApprovalClaimOrSiblingExecution()
    {
        OverrideReadConversationStore conversations = new(new InMemoryConversationStore());
        Scenario scenario = CreateScenario(
            requiresApprovalA: false,
            requiresApprovalB: true,
            conversations: conversations);
        AgentRunResult pendingB = await StartAsync(scenario);
        conversations.Override = message =>
            message.Role == MessageRole.Tool &&
            string.Equals(
                message.ToolCallId,
                "call_00_jXnN5q2JiXPdAd5pno7o6219",
                StringComparison.Ordinal)
                ? message with
                {
                    Parts = new MessagePart[] { new TextMessagePart("tampered model-visible payload") }
                }
                : message;

        InvalidOperationException failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            ResumeAsync(scenario, pendingB.PendingApproval!, ApprovalDecisionKind.Approved));

        Assert.Contains("tool.batch.authorityInconsistent", failure.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "call_00_jXnN5q2JiXPdAd5pno7o6219" }, scenario.Executor.Calls.Select(x => x.CallId));
        Assert.Null(await scenario.Approvals.GetContinuationAsync(pendingB.PendingApproval!.ApprovalId));
    }

    private static Scenario CreateScenario(
        bool requiresApprovalA,
        bool requiresApprovalB,
        string? failedCallId = null,
        string? throwingCallId = null,
        IToolExecutionStateStore? executions = null,
        IApprovalStore? approvals = null,
        IConversationStore? conversations = null,
        IEnumerable<ModelCompletionResponse>? modelResponses = null,
        IReadOnlyList<ToolCall>? toolCalls = null,
        string assistantMessageId = "3899b96a174e4f1588907f97a2e0b364")
    {
        conversations ??= new InMemoryConversationStore();
        InMemoryThreadStateStore threads = new();
        approvals ??= new InMemoryApprovalStore();
        executions ??= new InMemoryToolExecutionStateStore();
        toolCalls ??= Calls;
        modelResponses ??=
        [
            new ModelCompletionResponse(
                new MultimodalMessage(
                    assistantMessageId,
                    MessageRole.Assistant,
                    new MessagePart[] { new TextMessagePart(string.Empty) },
                    DateTimeOffset.UnixEpoch,
                    ToolCalls: toolCalls),
                toolCalls),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>())
        ];
        CapturingModelClient model = new(modelResponses);
        RecordingExecutor executor = new(failedCallId, throwingCallId);
        StaticToolCatalog catalog = new(new[]
        {
            Tool("windows.screen.capture", "A", requiresApprovalA),
            Tool("windows.ui.find_elements", "B", requiresApprovalB),
            Tool("windows.ui.inspect_tree", "B", requiresApprovalB)
        });
        AuthorityDerivedToolCallProtocolCompletionComposer composer = new(approvals, executions);
        DefaultMemoryContextPipeline memory = new(
            conversations,
            embeddingGenerator: null,
            vectorMemoryStore: null,
            memoryAccessPolicy: null,
            memoryAccessRecorder: null,
            composer,
            logger: null);
        DefaultAgentWorkflowRuntime runtime = CreateRuntime(
            conversations, threads, approvals, executions, model, executor, catalog, memory);
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-toolcall-batch",
            "ToolCall Batch Agent",
            "Exercises ordered approval batches.");
        return new Scenario(
            runtime,
            conversations,
            threads,
            approvals,
            executions,
            model,
            executor,
            catalog,
            agent,
            $"session-{Guid.NewGuid():N}",
            $"thread-{Guid.NewGuid():N}");
    }

    private static DefaultAgentWorkflowRuntime CreateRuntime(Scenario scenario)
    {
        AuthorityDerivedToolCallProtocolCompletionComposer composer = new(
            scenario.Approvals,
            scenario.Executions);
        DefaultMemoryContextPipeline memory = new(
            scenario.Conversations,
            embeddingGenerator: null,
            vectorMemoryStore: null,
            memoryAccessPolicy: null,
            memoryAccessRecorder: null,
            composer,
            logger: null);
        return CreateRuntime(
            scenario.Conversations,
            scenario.Threads,
            scenario.Approvals,
            scenario.Executions,
            scenario.Model,
            scenario.Executor,
            scenario.Catalog,
            memory);
    }

    private static DefaultAgentWorkflowRuntime CreateRuntime(
        IConversationStore conversations,
        InMemoryThreadStateStore threads,
        IApprovalStore approvals,
        IToolExecutionStateStore executions,
        CapturingModelClient model,
        RecordingExecutor executor,
        StaticToolCatalog catalog,
        DefaultMemoryContextPipeline memory) =>
        new(
            conversations,
            threads,
            model,
            new EmptySkillRegistry(),
            catalog,
            executor,
            approvals,
            memory,
            logger: null,
            executions);

    private static ToolDefinition Tool(string toolId, string name, bool requiresApproval) =>
        new(
            toolId,
            name,
            $"Tool {name}.",
            requiresApproval ? ToolRiskLevel.High : ToolRiskLevel.Low,
            RequiresConfirmation: requiresApproval);

    private static async Task<AgentRunResult> StartAsync(Scenario scenario)
    {
        AgentRunResult result = await scenario.Runtime.RunAsync(
            scenario.Agent,
            new AgentRunRequest(
                scenario.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "run the ordered batch"),
                scenario.ThreadId));
        Assert.NotNull(result.PendingApproval);
        return result;
    }

    private static Task<AgentRunResult> ResumeAsync(
        Scenario scenario,
        ApprovalRequest approval,
        ApprovalDecisionKind decision) =>
        scenario.Runtime.ResumeApprovalAsync(
            scenario.Agent,
            new ApprovalResumeRequest(
                scenario.SessionId,
                scenario.ThreadId,
                approval.ApprovalId,
                decision));

    private static async Task<string?[]> ReadRawToolCallIdsAsync(Scenario scenario) =>
        (await scenario.Conversations.GetMessagesAsync(scenario.ThreadId, int.MaxValue))
            .Where(message => message.Role == MessageRole.Tool)
            .Select(message => message.ToolCallId)
            .ToArray();

    private static string?[] ReadProviderToolCallIds(ModelCompletionRequest request) =>
        request.Messages
            .Where(message => message.Role == MessageRole.Tool)
            .Select(message => message.ToolCallId)
            .ToArray();

    private static void AssertProviderToolGroupIsTerminal(
        ModelCompletionRequest request,
        IReadOnlyList<ToolCall> expectedCalls)
    {
        string[] expectedCallIds = expectedCalls.Select(call => call.CallId).ToArray();
        int assistantIndex = request.Messages.ToList().FindIndex(message =>
            message.Role == MessageRole.Assistant &&
            (message.ToolCalls?.Select(call => call.CallId).SequenceEqual(expectedCallIds) ?? false));
        Assert.True(assistantIndex >= 0);

        MultimodalMessage[] tail = request.Messages.Skip(assistantIndex + 1).ToArray();
        Assert.Equal(expectedCalls.Count, tail.Length);
        Assert.All(tail, message => Assert.Equal(MessageRole.Tool, message.Role));
        Assert.Equal(expectedCallIds, tail.Select(message => message.ToolCallId));
    }

    private static async Task AssertConversationOnlyDispositionAsync(
        Scenario scenario,
        ApprovalRequest approval,
        ApprovalDecisionKind decision)
    {
        IReadOnlyList<MultimodalMessage> raw = await scenario.Conversations.GetMessagesAsync(
            scenario.ThreadId,
            int.MaxValue);
        MultimodalMessage assistant = Assert.Single(raw, message =>
            message.Role == MessageRole.Assistant &&
            message.ToolCalls?.Any(call => string.Equals(
                call.CallId,
                approval.ToolCall?.CallId,
                StringComparison.Ordinal)) == true);
        ApprovalDispositionMessageProvenance provenance = new(
            assistant.MessageId,
            assistant.ToolCalls!.Select(call => call.CallId).ToArray(),
            approval.ApprovalId,
            decision);
        string dispositionMessageId = provenance.CreateMessageId();

        Assert.Contains(raw, message => string.Equals(
            message.MessageId,
            dispositionMessageId,
            StringComparison.Ordinal));
        Assert.DoesNotContain(
            scenario.Model.Requests[^1].Messages,
            message => string.Equals(message.MessageId, dispositionMessageId, StringComparison.Ordinal));
    }

    private static async Task AssertPerCallDispositionProseAsync(
        Scenario scenario,
        string expectedText)
    {
        IReadOnlyList<MultimodalMessage> messages = await scenario.Conversations.GetMessagesAsync(
            scenario.ThreadId,
            int.MaxValue);
        Assert.Contains(messages, message =>
            message.Role == MessageRole.Assistant &&
            string.Equals(message.GetPrimaryText(), expectedText, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message =>
            message.GetPrimaryText().Contains("workflow was stopped", StringComparison.OrdinalIgnoreCase));
    }

    private static ToolCall[] Calls =>
    [
        new ToolCall("call_00_jXnN5q2JiXPdAd5pno7o6219", "windows.screen.capture", "{}"),
        new ToolCall("call_01_jUFOKrIlqd4BSLo4QUAV6214", "windows.ui.find_elements", "{}")
    ];

    private sealed record Scenario(
        DefaultAgentWorkflowRuntime Runtime,
        IConversationStore Conversations,
        InMemoryThreadStateStore Threads,
        IApprovalStore Approvals,
        IToolExecutionStateStore Executions,
        CapturingModelClient Model,
        RecordingExecutor Executor,
        StaticToolCatalog Catalog,
        AgentProfile Agent,
        string SessionId,
        string ThreadId);

    private sealed class CapturingModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public CapturingModelClient(IEnumerable<ModelCompletionResponse> responses) =>
            _responses = new Queue<ModelCompletionResponse>(responses);

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class RecordingExecutor : IToolExecutor
    {
        private readonly string? _failedCallId;
        private readonly string? _throwingCallId;

        public RecordingExecutor(string? failedCallId, string? throwingCallId)
        {
            _failedCallId = failedCallId;
            _throwingCallId = throwingCallId;
        }

        public List<ToolCall> Calls { get; } = new();

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(toolCall);
            if (string.Equals(toolCall.CallId, _throwingCallId, StringComparison.Ordinal))
            {
                throw new TimeoutException("simulated unknown tool outcome");
            }

            if (string.Equals(toolCall.CallId, _failedCallId, StringComparison.Ordinal))
            {
                return Task.FromResult(new ToolResult(
                    toolCall.CallId,
                    toolCall.ToolId,
                    false,
                    string.Empty,
                    "simulated terminal failure",
                    FailureKind: ToolExecutionFailureKind.ProcessFailed));
            }

            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                $"{toolCall.ToolId} completed"));
        }
    }

    private sealed class OverrideReadToolExecutionStore : IToolExecutionStateStore
    {
        public OverrideReadToolExecutionStore(InMemoryToolExecutionStateStore inner) => Inner = inner;

        public InMemoryToolExecutionStateStore Inner { get; }

        public ToolExecutionState? Override { get; set; }

        public Task<ToolExecutionPrepareResult> TryPrepareAsync(
            ToolExecutionPreparation preparation,
            CancellationToken cancellationToken = default) =>
            Inner.TryPrepareAsync(preparation, cancellationToken);

        public Task<ToolExecutionStartResult> TryStartAsync(
            ToolExecutionStartRequest request,
            CancellationToken cancellationToken = default) =>
            Inner.TryStartAsync(request, cancellationToken);

        public Task<ToolExecutionCompleteResult> TryCompleteAsync(
            ToolExecutionCompletion completion,
            CancellationToken cancellationToken = default) =>
            Inner.TryCompleteAsync(completion, cancellationToken);

        public async Task<ToolExecutionState?> GetToolExecutionStateAsync(
            string executionId,
            CancellationToken cancellationToken = default)
        {
            ToolExecutionState? state = await Inner.GetToolExecutionStateAsync(executionId, cancellationToken);
            return Override is not null &&
                   string.Equals(Override.ExecutionId, executionId, StringComparison.Ordinal)
                ? Override
                : state;
        }

        public async Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
            ToolExecutionStateQuery query,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ToolExecutionState> states =
                await Inner.QueryToolExecutionStatesAsync(query, cancellationToken);
            if (Override is null || !states.Any(state =>
                    string.Equals(state.ExecutionId, Override.ExecutionId, StringComparison.Ordinal)))
            {
                return states;
            }

            return states
                .Select(state => string.Equals(
                        state.ExecutionId,
                        Override.ExecutionId,
                        StringComparison.Ordinal)
                    ? Override
                    : state)
                .ToArray();
        }
    }

    private sealed class OverrideReadApprovalStore : IApprovalStore
    {
        public OverrideReadApprovalStore(InMemoryApprovalStore inner) => Inner = inner;

        public InMemoryApprovalStore Inner { get; }

        public ApprovalContinuation? Override { get; set; }

        public Task SaveAsync(
            ApprovalRequest request,
            CancellationToken cancellationToken = default) =>
            Inner.SaveAsync(request, cancellationToken);

        public Task<ApprovalRequest?> GetAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Inner.GetAsync(approvalId, cancellationToken);

        public Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default) =>
            Inner.QueryAsync(query, cancellationToken);

        public Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
            ApprovalRequest expectedApproval,
            ApprovalResolution resolution,
            CancellationToken cancellationToken = default) =>
            Inner.TryRecordDecisionAsync(expectedApproval, resolution, cancellationToken);

        public Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
            ApprovalContinuationClaimRequest claim,
            CancellationToken cancellationToken = default) =>
            Inner.TryClaimContinuationAsync(claim, cancellationToken);

        public Task<ApprovalResolution?> GetResolutionAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Inner.GetResolutionAsync(approvalId, cancellationToken);

        public async Task<ApprovalContinuation?> GetContinuationAsync(
            string approvalId,
            CancellationToken cancellationToken = default)
        {
            ApprovalContinuation? continuation = await Inner.GetContinuationAsync(
                approvalId,
                cancellationToken);
            return Override is not null &&
                   string.Equals(Override.ApprovalId, approvalId, StringComparison.Ordinal)
                ? Override
                : continuation;
        }

        public Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
            ApprovalContinuationClaimIdentity claim,
            DateTimeOffset appliedAtUtc,
            CancellationToken cancellationToken = default) =>
            Inner.TryMarkContinuationAppliedAsync(claim, appliedAtUtc, cancellationToken);
    }

    private sealed class OverrideReadConversationStore : IConversationStore
    {
        public OverrideReadConversationStore(IConversationStore inner) => Inner = inner;

        public IConversationStore Inner { get; }

        public Func<MultimodalMessage, MultimodalMessage>? Override { get; set; }

        public Task<SessionDescriptor> GetOrCreateSessionAsync(
            string sessionId,
            AgentProfile agent,
            CancellationToken cancellationToken = default) =>
            Inner.GetOrCreateSessionAsync(sessionId, agent, cancellationToken);

        public Task<SessionDescriptor?> GetSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Inner.GetSessionAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
            SessionQuery query,
            CancellationToken cancellationToken = default) =>
            Inner.QuerySessionsAsync(query, cancellationToken);

        public Task AppendMessageAsync(
            string threadId,
            MultimodalMessage message,
            CancellationToken cancellationToken = default) =>
            Inner.AppendMessageAsync(threadId, message, cancellationToken);

        public async Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
            string threadId,
            int take,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MultimodalMessage> messages = await Inner.GetMessagesAsync(
                threadId,
                take,
                cancellationToken);
            return Override is null ? messages : messages.Select(Override).ToArray();
        }
    }
}
