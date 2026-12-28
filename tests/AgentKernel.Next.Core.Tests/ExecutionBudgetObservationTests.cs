using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ExecutionBudgetObservationTests
{
    private const string RunId = "observed-run";
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void GeneratedIdentitiesTimestampsAndBookkeeping_DoNotCreateNovelObservation()
    {
        ToolExecutionState first = Terminal("first");
        ToolExecutionState later = Terminal("new-execution", at: Now.AddDays(1), iteration: 7, ordinal: 4);

        string expected = Assert.Single(ExecutionBudgetObservation.Fingerprints([first], RunId));
        Assert.Matches("^[0-9a-f]{64}$", expected);
        Assert.Equal(expected, Assert.Single(ExecutionBudgetObservation.Fingerprints([later], RunId)));
        Assert.Equal(expected, Assert.Single(ExecutionBudgetObservation.Fingerprints([first, later], RunId)));
    }

    [Fact]
    public void ArgumentObjectPropertyOrder_IsCanonicalAtEveryDepth()
    {
        ToolExecutionState first = Terminal("first", arguments: """{"z":1,"nested":{"b":2,"a":1},"items":[{"y":2,"x":1},3]}""");
        ToolExecutionState reordered = Terminal("second", arguments: """{"items":[{"x":1,"y":2},3],"nested":{"a":1,"b":2},"z":1}""");

        Assert.Equal(ExecutionBudgetObservation.Fingerprints([first], RunId),
            ExecutionBudgetObservation.Fingerprints([reordered], RunId));
    }

    [Theory]
    [InlineData("output")]
    [InlineData("stdout")]
    [InlineData("stderr")]
    [InlineData("exit-code")]
    [InlineData("arguments")]
    [InlineData("tool")]
    public void ChangedObservedContent_ProducesADifferentFingerprint(string change)
    {
        ToolExecutionState original = Terminal("original");
        ToolExecutionState changed = Terminal("changed",
            output: change == "output" ? "changed world observation" : "observed value",
            stdout: change == "stdout" ? "changed stdout" : "stdout",
            stderr: change == "stderr" ? "changed stderr" : "",
            exitCode: change == "exit-code" ? 1 : 0,
            arguments: change == "arguments" ? "{\"path\":\"different\"}" : "{\"path\":\"synthetic\"}",
            toolId: change == "tool" ? "test.other_observe" : "test.observe");

        Assert.NotEqual(Assert.Single(ExecutionBudgetObservation.Fingerprints([original], RunId)),
            Assert.Single(ExecutionBudgetObservation.Fingerprints([changed], RunId)));
    }

    [Fact]
    public void ArgumentArrayOrder_RemainsSemanticallySignificant()
    {
        ToolExecutionState first = Terminal("first", arguments: "{\"values\":[1,2]}");
        ToolExecutionState reordered = Terminal("second", arguments: "{\"values\":[2,1]}");
        Assert.NotEqual(Assert.Single(ExecutionBudgetObservation.Fingerprints([first], RunId)),
            Assert.Single(ExecutionBudgetObservation.Fingerprints([reordered], RunId)));
    }

    [Fact]
    public void CoherentTerminalUnknownEffect_IsRejectedEvenWhenAnotherObservationIsReliable()
    {
        ToolExecutionState unknown = Terminal("unknown", knowledge: ToolEffectKnowledge.Unknown,
            failure: ToolExecutionFailureKind.Timeout);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(unknown));
        Assert.Throws<InvalidOperationException>(() => ExecutionBudgetObservation.Fingerprints([Terminal("good"), unknown], RunId));
    }

    [Theory]
    [InlineData(ToolExecutionLifecycleState.Prepared)]
    [InlineData(ToolExecutionLifecycleState.Started)]
    public void NonterminalAuthority_IsRejected(ToolExecutionLifecycleState lifecycle)
    {
        ToolExecutionPreparation preparation = Preparation("pending", RunId, "test.observe", "{}", Now, 0, 0);
        ToolExecutionState pending = new(preparation, lifecycle,
            lifecycle == ToolExecutionLifecycleState.Prepared ? ToolEffectKnowledge.KnownNotExecuted : ToolEffectKnowledge.Unknown,
            lifecycle == ToolExecutionLifecycleState.Started ? "pending-claim" : null,
            lifecycle == ToolExecutionLifecycleState.Started ? Now.AddSeconds(1) : null);
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(pending));
        Assert.Throws<InvalidOperationException>(() => ExecutionBudgetObservation.Fingerprints([pending], RunId));
    }

    [Fact]
    public void TruncatedFailedAndKnownNotExecutedResults_AreNotProgress()
    {
        ToolExecutionState truncated = Terminal("truncated", truncated: true);
        ToolExecutionState rejected = Terminal("rejected", knowledge: ToolEffectKnowledge.KnownNotExecuted,
            failure: ToolExecutionFailureKind.PermissionDenied);
        ToolExecutionState failedBeforeEffect = Terminal("failed-before-effect", knowledge: ToolEffectKnowledge.KnownEffectNotStarted,
            failure: ToolExecutionFailureKind.InvalidArguments);
        ToolExecutionState contradictoryFailureCode = Terminal("failure-code", failure: ToolExecutionFailureKind.Exception);

        Assert.False(rejected.Result!.Success);
        Assert.False(failedBeforeEffect.Result!.Success);
        Assert.Empty(ExecutionBudgetObservation.Fingerprints([truncated, rejected, failedBeforeEffect, contradictoryFailureCode], RunId));
        string known = Assert.Single(ExecutionBudgetObservation.Fingerprints([Terminal("known")], RunId));
        Assert.Equal(known, Assert.Single(ExecutionBudgetObservation.Fingerprints(
            [truncated, rejected, failedBeforeEffect, Terminal("same-known-observation")], RunId)));
    }

    [Fact]
    public void DifferentRunObservations_DoNotSupplyProgressOrPoisonTheRequestedRun()
    {
        ToolExecutionState selected = Terminal("selected");
        ToolExecutionState foreign = Terminal("foreign", runId: "other-run", output: "different observation");
        ToolExecutionState foreignUnknown = Terminal("foreign-unknown", runId: "unsettled-run",
            knowledge: ToolEffectKnowledge.Unknown, failure: ToolExecutionFailureKind.Timeout);

        Assert.Equal(ExecutionBudgetObservation.Fingerprints([selected], RunId),
            ExecutionBudgetObservation.Fingerprints([foreign, foreignUnknown, selected], RunId));
        Assert.Equal(ExecutionBudgetObservation.Fingerprints([foreign], "other-run"),
            ExecutionBudgetObservation.Fingerprints([selected, foreignUnknown, foreign], "other-run"));
        Assert.Empty(ExecutionBudgetObservation.Fingerprints([selected, foreign, foreignUnknown], "missing-run"));
    }

    [Fact]
    public void ReliableResults_AreDeduplicatedAndSortedRegardlessOfInputOrder()
    {
        ToolExecutionState first = Terminal("first", output: "one");
        ToolExecutionState second = Terminal("second", output: "two");
        ToolExecutionState duplicate = Terminal("duplicate", output: "one");
        IReadOnlyList<string> actual = ExecutionBudgetObservation.Fingerprints([second, duplicate, first], RunId);
        Assert.Equal(2, actual.Count);
        Assert.Equal(actual.Order(StringComparer.Ordinal), actual);
        Assert.Equal(ExecutionBudgetObservation.Fingerprints([first, second], RunId), actual);
    }

    private static ToolExecutionState Terminal(string identity, string runId = RunId,
        string toolId = "test.observe", string arguments = "{\"path\":\"synthetic\"}",
        string output = "observed value", string stdout = "stdout", string stderr = "", int exitCode = 0,
        ToolEffectKnowledge knowledge = ToolEffectKnowledge.OutcomeObserved,
        ToolExecutionFailureKind failure = ToolExecutionFailureKind.None, bool truncated = false,
        DateTimeOffset? at = null, int iteration = 0, int ordinal = 0)
    {
        DateTimeOffset time = at ?? Now;
        ToolExecutionPreparation preparation = Preparation(identity, runId, toolId, arguments, time, iteration, ordinal);
        bool started = knowledge != ToolEffectKnowledge.KnownNotExecuted;
        string? claim = started ? "claim-" + identity : null;
        ToolExecutionState current = new(preparation,
            started ? ToolExecutionLifecycleState.Started : ToolExecutionLifecycleState.Prepared,
            started ? ToolEffectKnowledge.Unknown : ToolEffectKnowledge.KnownNotExecuted,
            claim, started ? time.AddSeconds(1) : null);
        ToolResult result = new(preparation.CallId, toolId, knowledge == ToolEffectKnowledge.OutcomeObserved, output,
            Metadata: new Dictionary<string, string> { ["trace-id"] = identity },
            StartedAtUtc: started ? time.AddSeconds(1) : null, CompletedAtUtc: time.AddSeconds(2),
            ExitCode: exitCode, StandardOutput: stdout, StandardError: stderr, OutputTruncated: truncated, FailureKind: failure);
        ToolExecutionCompletion completion = new(preparation.ExecutionId, claim, time.AddSeconds(2), knowledge, result)
        {
            EffectEvidence = knowledge == ToolEffectKnowledge.KnownEffectNotStarted
                ? new("test.trusted-executor", preparation.ExecutionId, claim!) : null
        };
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, ToolExecutionStateRules.ValidateCompletion(current, completion));
        ToolExecutionState terminal = current with
        {
            Lifecycle = ToolExecutionLifecycleState.Terminal, EffectKnowledge = completion.EffectKnowledge,
            CompletedAtUtc = completion.CompletedAtUtc, Result = completion.Result, EffectEvidence = completion.EffectEvidence
        };
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(terminal));
        return terminal;
    }

    private static ToolExecutionPreparation Preparation(string identity, string runId, string toolId,
        string arguments, DateTimeOffset time, int iteration, int ordinal)
    {
        ToolExecutionPreparation preparation = new("effect-" + identity, ToolExecutionSourceKind.Direct,
            "session-" + identity, "thread-" + identity, "test-agent", runId, iteration, ordinal, toolId,
            "call-" + identity, arguments, time, Metadata: new Dictionary<string, string> { ["invocation"] = identity });
        ToolExecutionStateRules.ValidatePreparation(preparation);
        return preparation;
    }
}
