using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolEffectConsumerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
    private static readonly AgentExecutionScope Scope = new("effect-session", "effect-agent");
    private const string ThreadId = "effect-thread";
    private const string RunId = "effect-run";
    private const string ExecutionId = "agent-execution";

    public static TheoryData<string, bool> EffectCases => new()
    {
        { "valid", false },
        { "legacy-unknown", true },
        { "legacy-unknown-with-proof", true },
        { "unknown-enum", true },
        { "missing-proof", true },
        { "wrong-execution", true },
        { "wrong-claim", true },
        { "wrong-schema", true },
        { "missing-source", true },
        { "missing-start", true },
        { "missing-start-time", true },
        { "success", true }
    };

    [Theory]
    [MemberData(nameof(EffectCases))]
    public async Task Boundary_RequiresCoherentKnownEffectWithoutReplaying(string fault, bool blocked)
    {
        ToolExecutionState tool = Fault(KnownEffect(), fault);
        AgentExecutionReferences references = References(tool);
        AgentExecutionSnapshot snapshot = new(
            new(ExecutionId, 1, "goal", ThreadId, null, AgentExecutionLifecycleState.Active, Now, Now),
            Scope, references);
        ReadOnlyToolStore tools = new(tool);
        ExecutionBoundaryAuthorityReader reader = new(null, new InMemoryApprovalStore(), tools);

        ExecutionBoundaryAuthorityInspection result = await reader.InspectAsync(
            snapshot, references, null, false, default);

        Assert.Equal(blocked, result.Issues.Contains("tool.effect_unsettled"));
        Assert.Equal(!blocked, result.IsSafe);
        Assert.Equal(blocked, result.UnsettledTools.Contains(tool.ExecutionId));
        Assert.Same(tool, await tools.GetToolExecutionStateAsync(tool.ExecutionId));
        Assert.Null(snapshot.Terminalization);
        if (!blocked)
        {
            Assert.False(tool.Result!.Success);
            Assert.Equal("start-claim", tool.StartClaimId);
            Assert.Equal(tool.StartClaimId, tool.EffectEvidence!.StartClaimId);
        }
    }

    [Theory]
    [MemberData(nameof(EffectCases))]
    public async Task Preflight_DoesNotPromoteUnknownOrMalformedEvidence(string fault, bool blocked)
    {
        ToolExecutionState tool = Fault(KnownEffect(), fault);
        InMemoryAgentExecutionStore executions = new();
        InMemoryThreadStateStore threads = new();
        await threads.GetOrCreateAsync(new SessionDescriptor(Scope.SessionId, Scope.AgentId, Now), ThreadId);
        WorkflowCheckpoint checkpoint = new("effect-checkpoint", ThreadId, Scope.SessionId, Scope.AgentId,
            1, WorkflowCheckpointKind.ToolExecuted, Now);
        await threads.SaveCheckpointAsync(checkpoint);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await executions.CreateAsync(new(Scope, ExecutionId, "goal", ThreadId))).Outcome);
        AgentExecutionWriteResult updated = await executions.UpdateCasAsync(new(
            Scope, ExecutionId, 1, AgentExecutionLifecycleState.Active,
            References(tool) with { WorkflowCheckpointId = checkpoint.CheckpointId }));
        Assert.Equal(AgentExecutionWriteOutcome.Updated, updated.Outcome);
        ReadOnlyToolStore tools = new(tool);
        AgentExecutionPreflight preflight = new(executions, threads, null, new InMemoryApprovalStore(), tools);

        AgentExecutionResumePreflightResult result = await preflight.InspectAsync(new(ExecutionId, 2, Scope));

        Assert.Equal(blocked, result.Issues.Any(issue => issue.Code == "tool.effect_unknown"));
        if (blocked) Assert.Equal(AgentExecutionResumeDisposition.NeedReconciliation, result.Disposition);
        Assert.Same(tool, await tools.GetToolExecutionStateAsync(tool.ExecutionId));
        AgentExecutionSnapshot current = Assert.IsType<AgentExecutionSnapshot>(await executions.GetAsync(Scope, ExecutionId));
        Assert.Equal(updated.Snapshot!.Record, current.Record);
        Assert.Null(current.Terminalization);
    }

    [Theory]
    [MemberData(nameof(EffectCases))]
    public async Task Approval_OffersOnlyCanonicalResultAndPreservesItsClaim(string fault, bool blocked)
    {
        var (approval, resolution, continuation, original) = ApprovalScenario();
        ToolExecutionState tool = Fault(original, fault);
        ReadOnlyToolStore tools = new(tool);

        ApprovalContinuationReconciliationResult result = await ApprovalContinuationReconciliationClassifier.ClassifyAsync(
            approval, resolution, continuation, tools);

        ApprovalContinuationReconciliationDisposition expected = fault == "legacy-unknown"
            ? ApprovalContinuationReconciliationDisposition.ExternalReconciliationRequired
            : blocked ? ApprovalContinuationReconciliationDisposition.InconsistentEvidence
            : ApprovalContinuationReconciliationDisposition.TerminalResultAvailable;
        Assert.Equal(expected, result.Disposition);
        Assert.Same(tool, await tools.GetToolExecutionStateAsync(tool.ExecutionId));
        Assert.Equal(ApprovalContinuationState.Claimed, continuation.State);
        if (!blocked)
        {
            Assert.Same(tool, result.ToolExecution);
            Assert.False(result.ToolExecution!.Result!.Success);
            Assert.Equal(original.StartClaimId, result.ToolExecution.StartClaimId);
            Assert.Equal(continuation.Identity, result.ToolExecution.Preparation.ApprovalClaim);
        }
    }

    [Fact]
    public async Task Approval_KnownEffectDoesNotOverrideOriginalApprovalClaim()
    {
        var (approval, resolution, continuation, tool) = ApprovalScenario();
        ApprovalContinuation otherClaim = continuation with { ClaimId = "another-approval-claim" };

        ApprovalContinuationReconciliationResult result = await ApprovalContinuationReconciliationClassifier.ClassifyAsync(
            approval, resolution, otherClaim, new ReadOnlyToolStore(tool));

        Assert.Equal(ApprovalContinuationReconciliationDisposition.InconsistentEvidence, result.Disposition);
        Assert.Equal(continuation.Identity, tool.Preparation.ApprovalClaim);
    }

    [Fact]
    public async Task Boundary_KnownEffectDoesNotOverrideOriginalScope()
    {
        ToolExecutionState tool = KnownEffect();
        AgentExecutionReferences references = References(tool);
        AgentExecutionSnapshot snapshot = new(
            new(ExecutionId, 1, "goal", ThreadId, null, AgentExecutionLifecycleState.Active, Now, Now),
            Scope with { AgentId = "another-agent" }, references);
        ExecutionBoundaryAuthorityReader reader = new(null, new InMemoryApprovalStore(), new ReadOnlyToolStore(tool));

        ExecutionBoundaryAuthorityInspection result = await reader.InspectAsync(snapshot, references, null, false, default);

        Assert.False(result.IsSafe);
        Assert.Contains("tool.scope_mismatch", result.Issues);
        Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, tool.EffectKnowledge);
    }

    private static ToolExecutionState KnownEffect() => new(
        new("tool-execution", ToolExecutionSourceKind.Direct, Scope.SessionId, ThreadId, Scope.AgentId,
            RunId, 1, 0, "test.tool", "call", "{}", Now),
        ToolExecutionLifecycleState.Terminal, ToolEffectKnowledge.KnownEffectNotStarted,
        "start-claim", Now.AddSeconds(1), Now.AddSeconds(2),
        new ToolResult("call", "test.tool", false, "", "Target validation failed"))
    {
        EffectEvidence = new("trusted-target-validator", "tool-execution", "start-claim")
    };

    private static ToolExecutionState Fault(ToolExecutionState tool, string fault) => fault switch
    {
        "valid" => tool,
        "legacy-unknown" => tool with { EffectKnowledge = ToolEffectKnowledge.Unknown, EffectEvidence = null },
        "legacy-unknown-with-proof" => tool with { EffectKnowledge = ToolEffectKnowledge.Unknown },
        "unknown-enum" => tool with { EffectKnowledge = (ToolEffectKnowledge)999 },
        "missing-proof" => tool with { EffectEvidence = null },
        "wrong-execution" => tool with { EffectEvidence = tool.EffectEvidence! with { ExecutionId = "another-execution" } },
        "wrong-claim" => tool with { EffectEvidence = tool.EffectEvidence! with { StartClaimId = "another-start" } },
        "wrong-schema" => tool with { EffectEvidence = tool.EffectEvidence! with { Schema = "unsupported-schema" } },
        "missing-source" => tool with { EffectEvidence = tool.EffectEvidence! with { SourceId = "" } },
        "missing-start" => tool with { StartClaimId = null },
        "missing-start-time" => tool with { StartedAtUtc = null },
        "success" => tool with { Result = tool.Result! with { Success = true } },
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    private static AgentExecutionReferences References(ToolExecutionState tool) =>
        new([RunId], null, [], [], [tool.ExecutionId], [], true);

    private static (ApprovalRequest, ApprovalResolution, ApprovalContinuation, ToolExecutionState) ApprovalScenario()
    {
        SessionDescriptor session = new(Scope.SessionId, Scope.AgentId, Now);
        ConversationThread thread = new(ThreadId, Scope.SessionId, Scope.AgentId,
            ConversationThreadStatus.WaitingForApproval, Now, Now);
        WorkflowCheckpoint checkpoint = new("approval-checkpoint", ThreadId, Scope.SessionId, Scope.AgentId,
            1, WorkflowCheckpointKind.AwaitingApproval, Now, ApprovalId: "approval",
            Metadata: new Dictionary<string, string> { [OrchestrationEventMetadataKeys.RunId] = RunId });
        ApprovalRequest approval = new("approval", session, thread, ApprovalSubjectKind.ToolCall,
            "Approve", "Approve test tool", Now, checkpoint,
            new ToolDefinition("test.tool", "Test", "Test tool", ToolRiskLevel.High, RequiresConfirmation: true),
            new ToolCall("call", "test.tool", "{}"));
        ApprovalResolution resolution = new("approval", ApprovalDecisionKind.Approved, Now,
            Code: ApprovalResolutionCodes.Approved,
            Metadata: new Dictionary<string, string>
            { [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1 });
        ApprovalContinuation continuation = new("approval", "approval-claim", Scope.SessionId, ThreadId,
            Scope.AgentId, checkpoint.CheckpointId, RunId, "call", Now, ApprovalContinuationState.Claimed);
        string executionId = ToolExecutionIdentity.Create(ThreadId, RunId, 1, 0, continuation.Identity);
        ToolExecutionState tool = KnownEffect();
        return (approval, resolution, continuation, tool with
        {
            Preparation = tool.Preparation with
            { ExecutionId = executionId, SourceKind = ToolExecutionSourceKind.ApprovedContinuation, ApprovalClaim = continuation.Identity },
            EffectEvidence = tool.EffectEvidence! with { ExecutionId = executionId }
        });
    }

    private sealed class ReadOnlyToolStore(ToolExecutionState state) : IToolExecutionStateStore
    {
        public Task<ToolExecutionPrepareResult> TryPrepareAsync(ToolExecutionPreparation preparation,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Consumer cannot prepare a tool.");
        public Task<ToolExecutionStartResult> TryStartAsync(ToolExecutionStartRequest request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Consumer cannot replay a tool.");
        public Task<ToolExecutionCompleteResult> TryCompleteAsync(ToolExecutionCompletion completion,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Consumer cannot rewrite effect authority.");
        public Task<ToolExecutionState?> GetToolExecutionStateAsync(string executionId,
            CancellationToken cancellationToken = default) => Task.FromResult<ToolExecutionState?>(executionId == state.ExecutionId ? state : null);
        public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(ToolExecutionStateQuery query,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolExecutionState>>(
                ToolExecutionStateRules.Matches(state, query) ? [state] : []);
    }
}
