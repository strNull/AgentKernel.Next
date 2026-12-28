using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolEffectEvidenceStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
    private const string Claim = "exact-start-claim";

    [Fact]
    public void AdditiveKnowledgeAndNullableEvidence_PreserveLegacyValuesAndJson()
    {
        Assert.Equal(0, (int)ToolEffectKnowledge.KnownNotExecuted);
        Assert.Equal(1, (int)ToolEffectKnowledge.Unknown);
        Assert.Equal(2, (int)ToolEffectKnowledge.OutcomeObserved);
        Assert.Equal(3, (int)ToolEffectKnowledge.KnownEffectNotStarted);
        ToolExecutionState state = Terminal(ToolEffectKnowledge.KnownNotExecuted);
        string legacyState = JsonSerializer.Serialize(new
        {
            state.Preparation, state.Lifecycle, state.EffectKnowledge, state.StartClaimId,
            state.StartedAtUtc, state.CompletedAtUtc, state.Result, state.ExecutionId
        });
        Assert.Equal(legacyState, JsonSerializer.Serialize(state));
        ToolExecutionState restored = Assert.IsType<ToolExecutionState>(JsonSerializer.Deserialize<ToolExecutionState>(legacyState));
        Assert.Null(restored.EffectEvidence);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(restored));

        ToolExecutionCompletion completion = new(state.ExecutionId, null, Now.AddSeconds(2),
            ToolEffectKnowledge.KnownNotExecuted, state.Result!);
        string legacyCompletion = JsonSerializer.Serialize(new
        {
            completion.ExecutionId, completion.StartClaimId, completion.CompletedAtUtc,
            completion.EffectKnowledge, completion.Result
        });
        Assert.Equal(legacyCompletion, JsonSerializer.Serialize(completion));
        Assert.Null(JsonSerializer.Deserialize<ToolExecutionCompletion>(legacyCompletion)!.EffectEvidence);
        Assert.DoesNotContain("EffectEvidence", legacyState);
        Assert.DoesNotContain("EffectEvidence", legacyCompletion);
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("in-memory")]
    [InlineData("runtime-memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ExactEvidence_CompletesAndReopensWithValueIdempotency(string backend)
    {
        using StoreFixture fixture = new(backend);
        IToolExecutionStateStore store = fixture.Open();
        await PrepareStartedAsync(store);
        ToolExecutionCompletion completion = Completion();
        ToolExecutionCompleteResult result = await store.TryCompleteAsync(completion);
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, result.Outcome);
        ToolExecutionState terminal = Assert.IsType<ToolExecutionState>(result.State);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(terminal));
        Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, terminal.EffectKnowledge);
        Assert.False(terminal.Result!.Success);
        Assert.Equal("Original failure remains visible.", terminal.Result.Error);
        Assert.Equal(Claim, terminal.StartClaimId);
        Assert.Equal(Now.AddSeconds(1), terminal.StartedAtUtc);
        Assert.Equal(completion.EffectEvidence, terminal.EffectEvidence);

        IToolExecutionStateStore reopened = fixture.ReopenOrSame(store);
        AssertStateEqual(terminal, await reopened.GetToolExecutionStateAsync(terminal.ExecutionId));
        ToolExecutionState queried = Assert.Single(await reopened.QueryToolExecutionStatesAsync(new(
            SessionId: "session", ThreadId: "thread", AgentId: "agent", RunId: "run",
            EffectKnowledge: ToolEffectKnowledge.KnownEffectNotStarted)));
        AssertStateEqual(terminal, queried);
        Assert.Empty(await reopened.QueryToolExecutionStatesAsync(new(SessionId: "different-session")));

        ToolExecutionCompletion copied = completion with
        {
            EffectEvidence = new(completion.EffectEvidence!.SourceId, completion.ExecutionId, Claim)
        };
        Assert.NotSame(completion.EffectEvidence, copied.EffectEvidence);
        Assert.Equal(ToolExecutionCompleteOutcome.Idempotent, (await reopened.TryCompleteAsync(copied)).Outcome);
        foreach (ToolExecutionCompletion changed in new[]
        {
            copied with { EffectEvidence = copied.EffectEvidence! with { SourceId = "different-producer" } },
            copied with { EffectEvidence = null },
            copied with { Result = copied.Result with { Error = "changed failure" } },
            copied with { CompletedAtUtc = copied.CompletedAtUtc.AddTicks(1) }
        })
        {
            Assert.Equal(ToolExecutionCompleteOutcome.Conflict, (await reopened.TryCompleteAsync(changed)).Outcome);
            AssertStateEqual(terminal, await reopened.GetToolExecutionStateAsync(terminal.ExecutionId));
        }
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("in-memory")]
    [InlineData("runtime-memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task MissingForeignOrMalformedEvidence_CannotCompleteStartedExecution(string backend)
    {
        using StoreFixture fixture = new(backend);
        IToolExecutionStateStore store = fixture.Open();
        ToolExecutionState started = await PrepareStartedAsync(store);
        ToolExecutionCompletion valid = Completion();
        Assert.Equal(ToolExecutionCompleteOutcome.StaleStartClaim,
            (await store.TryCompleteAsync(valid with { StartClaimId = "other-start" })).Outcome);
        ToolExecutionCompletion[] invalid =
        [
            valid with { EffectEvidence = null },
            valid with { EffectEvidence = valid.EffectEvidence! with { SourceId = "" } },
            valid with { EffectEvidence = valid.EffectEvidence! with { SourceId = " " } },
            valid with { EffectEvidence = valid.EffectEvidence! with { SourceId = null! } },
            valid with { EffectEvidence = valid.EffectEvidence! with { Schema = "future-schema" } },
            valid with { EffectEvidence = valid.EffectEvidence! with { Schema = "" } },
            valid with { EffectEvidence = valid.EffectEvidence! with { Schema = null! } },
            valid with { EffectEvidence = valid.EffectEvidence! with { ExecutionId = "other-execution" } },
            valid with { EffectEvidence = valid.EffectEvidence! with { StartClaimId = "other-start" } },
            valid with { Result = valid.Result with { Success = true } },
            valid with { Result = valid.Result with { ToolId = "other-tool" } },
            valid with { Result = valid.Result with { CallId = "other-call" } },
            valid with { Result = valid.Result with { FailureKind = ToolExecutionFailureKind.Timeout } },
            valid with { Result = valid.Result with { FailureKind = ToolExecutionFailureKind.Cancelled } },
            valid with { Result = valid.Result with { FailureKind = ToolExecutionFailureKind.Exception } },
            valid with { Result = valid.Result with { FailureKind = ToolExecutionFailureKind.ProcessFailed } },
            valid with { Result = valid.Result with { FailureKind = (ToolExecutionFailureKind)99 } },
            valid with { Result = valid.Result with { FailureKind = (ToolExecutionFailureKind)(-1) } },
            valid with { Result = null! },
            valid with { EffectKnowledge = ToolEffectKnowledge.Unknown },
            valid with { EffectKnowledge = ToolEffectKnowledge.OutcomeObserved, Result = valid.Result with { Success = true } },
            valid with { EffectKnowledge = ToolEffectKnowledge.KnownNotExecuted, EffectEvidence = null },
            valid with { EffectKnowledge = (ToolEffectKnowledge)99, EffectEvidence = null },
            valid with { EffectKnowledge = (ToolEffectKnowledge)(-1), EffectEvidence = null }
        ];
        foreach (ToolExecutionCompletion attempted in invalid)
        {
            Assert.Equal(ToolExecutionCompleteOutcome.Conflict, (await store.TryCompleteAsync(attempted)).Outcome);
            AssertStateEqual(started, await store.GetToolExecutionStateAsync(started.ExecutionId));
        }
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, (await store.TryCompleteAsync(valid)).Outcome);
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("in-memory")]
    [InlineData("runtime-memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task TerminalUnknown_IsNeverReclassifiedEvenAfterReopen(string backend)
    {
        using StoreFixture fixture = new(backend);
        IToolExecutionStateStore store = fixture.Open();
        await PrepareStartedAsync(store);
        ToolExecutionCompletion unknown = Completion() with
        {
            EffectKnowledge = ToolEffectKnowledge.Unknown, EffectEvidence = null,
            Result = Failure() with { FailureKind = ToolExecutionFailureKind.Timeout, Code = ToolExecutionResultCodes.Timeout }
        };
        ToolExecutionState terminal = Assert.IsType<ToolExecutionState>((await store.TryCompleteAsync(unknown)).State);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(terminal));
        IToolExecutionStateStore reopened = fixture.ReopenOrSame(store);
        foreach (ToolExecutionCompletion attempted in new[]
        {
            Completion(),
            unknown with { EffectEvidence = Evidence() },
            unknown with { EffectKnowledge = ToolEffectKnowledge.OutcomeObserved, Result = unknown.Result with { Success = true } }
        })
        {
            Assert.Equal(ToolExecutionCompleteOutcome.Conflict, (await reopened.TryCompleteAsync(attempted)).Outcome);
            AssertStateEqual(terminal, await reopened.GetToolExecutionStateAsync(terminal.ExecutionId));
        }
        Assert.Equal(ToolExecutionCompleteOutcome.Idempotent, (await reopened.TryCompleteAsync(unknown)).Outcome);
        Assert.Equal(ToolExecutionStartOutcome.AlreadyTerminal,
            (await reopened.TryStartAsync(new(terminal.ExecutionId, "another-claim", Now.AddSeconds(3)))).Outcome);
        Assert.Null(terminal.EffectEvidence);
        Assert.Equal(ToolEffectKnowledge.Unknown, terminal.EffectKnowledge);
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("in-memory")]
    [InlineData("runtime-memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task PreparedExecution_OnlyRetainsLegacyNoDispatchCompletion(string backend)
    {
        using StoreFixture fixture = new(backend);
        IToolExecutionStateStore store = fixture.Open();
        Assert.Equal(ToolExecutionPrepareOutcome.Created, (await store.TryPrepareAsync(Preparation())).Outcome);
        Assert.Equal(ToolExecutionCompleteOutcome.NotStarted, (await store.TryCompleteAsync(Completion())).Outcome);
        ToolExecutionCompletion legacy = Completion() with
        {
            StartClaimId = null, EffectKnowledge = ToolEffectKnowledge.KnownNotExecuted, EffectEvidence = null
        };
        Assert.Equal(ToolExecutionCompleteOutcome.NotStarted,
            (await store.TryCompleteAsync(legacy with { EffectEvidence = Evidence() })).Outcome);
        Assert.Equal(ToolExecutionCompleteOutcome.Conflict,
            (await store.TryCompleteAsync(legacy with { EffectKnowledge = (ToolEffectKnowledge)99 })).Outcome);
        ToolExecutionCompleteResult completed = await store.TryCompleteAsync(legacy);
        Assert.Equal(ToolExecutionCompleteOutcome.Completed, completed.Outcome);
        ToolExecutionState terminal = Assert.IsType<ToolExecutionState>(completed.State);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(terminal));
        Assert.Null(terminal.StartedAtUtc);
        Assert.Null(terminal.StartClaimId);
        Assert.Null(terminal.EffectEvidence);
        IToolExecutionStateStore reopened = fixture.ReopenOrSame(store);
        AssertStateEqual(terminal, await reopened.GetToolExecutionStateAsync(terminal.ExecutionId));
        Assert.Equal(ToolExecutionCompleteOutcome.Idempotent, (await reopened.TryCompleteAsync(legacy)).Outcome);
        Assert.Equal(ToolExecutionCompleteOutcome.Conflict, (await reopened.TryCompleteAsync(Completion())).Outcome);
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("in-memory")]
    [InlineData("runtime-memory")]
    [InlineData("sqlite")]
    [InlineData("file")]
    public async Task ConcurrentEvidenceCompletions_HaveExactlyOneImmutableWinner(string backend)
    {
        using StoreFixture fixture = new(backend);
        IToolExecutionStateStore first = fixture.Open();
        await PrepareStartedAsync(first);
        IToolExecutionStateStore second = fixture.ReopenOrSame(first);
        ToolExecutionCompletion a = Completion();
        ToolExecutionCompletion b = a with { EffectEvidence = a.EffectEvidence! with { SourceId = "second-producer" } };
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ToolExecutionCompleteResult> left = Task.Run(async () => { await gate.Task; return await first.TryCompleteAsync(a); });
        Task<ToolExecutionCompleteResult> right = Task.Run(async () => { await gate.Task; return await second.TryCompleteAsync(b); });
        gate.SetResult();
        ToolExecutionCompleteResult[] outcomes = await Task.WhenAll(left, right);
        Assert.Equal(new[] { ToolExecutionCompleteOutcome.Completed, ToolExecutionCompleteOutcome.Conflict },
            outcomes.Select(result => result.Outcome).Order().ToArray());
        ToolExecutionState winner = Assert.IsType<ToolExecutionState>(outcomes.Single(result => result.Outcome == ToolExecutionCompleteOutcome.Completed).State);
        AssertStateEqual(winner, await first.GetToolExecutionStateAsync(winner.ExecutionId));
        AssertStateEqual(winner, await second.GetToolExecutionStateAsync(winner.ExecutionId));
    }

    [Theory]
    [InlineData(ToolEffectKnowledge.KnownNotExecuted)]
    [InlineData(ToolEffectKnowledge.Unknown)]
    [InlineData(ToolEffectKnowledge.OutcomeObserved)]
    [InlineData(ToolEffectKnowledge.KnownEffectNotStarted)]
    public void CoherentTerminal_RecognizesOnlyExactShapeForEachKnowledge(ToolEffectKnowledge knowledge)
    {
        ToolExecutionState state = Terminal(knowledge);
        Assert.True(ToolExecutionStateRules.IsCoherentTerminal(state));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { CompletedAtUtc = null }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Lifecycle = ToolExecutionLifecycleState.Started }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Lifecycle = (ToolExecutionLifecycleState)99 }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { EffectKnowledge = (ToolEffectKnowledge)99 }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Result = null }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Result = state.Result! with { Success = !state.Result!.Success } }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Result = state.Result! with { ToolId = "other" } }));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { Result = state.Result! with { CallId = "other" } }));
        if (knowledge == ToolEffectKnowledge.KnownNotExecuted)
        {
            Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { StartClaimId = Claim }));
            Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { StartedAtUtc = Now }));
        }
        else
        {
            Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { StartClaimId = null }));
            Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { StartClaimId = " " }));
            Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { StartedAtUtc = null }));
        }
        if (knowledge == ToolEffectKnowledge.KnownEffectNotStarted)
        {
            foreach (ToolEffectNotStartedEvidence? evidence in new ToolEffectNotStartedEvidence?[]
            {
                null, Evidence() with { SourceId = " " }, Evidence() with { Schema = "future-schema" },
                Evidence() with { ExecutionId = "other-execution" }, Evidence() with { StartClaimId = "other-claim" }
            })
                Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { EffectEvidence = evidence }));
        }
        else Assert.False(ToolExecutionStateRules.IsCoherentTerminal(state with { EffectEvidence = Evidence() }));
    }

    [Fact]
    public void InvalidCurrentAggregate_CannotManufactureAValidCompletion()
    {
        ToolExecutionState started = new(Preparation(), ToolExecutionLifecycleState.Started,
            ToolEffectKnowledge.Unknown, Claim, Now.AddSeconds(1));
        foreach (ToolExecutionState malformed in new[]
        {
            started with { Lifecycle = (ToolExecutionLifecycleState)99 },
            started with { EffectKnowledge = (ToolEffectKnowledge)99 },
            started with { StartedAtUtc = null },
            started with { StartClaimId = "" },
            started with { EffectEvidence = Evidence() },
            started with { Result = Failure() },
            started with { CompletedAtUtc = Now },
            started with { Preparation = null! }
        })
            Assert.Equal(ToolExecutionCompleteOutcome.Conflict, ToolExecutionStateRules.ValidateCompletion(malformed, Completion()));
        Assert.False(ToolExecutionStateRules.IsCoherentTerminal(null!));
        Assert.Equal(ToolExecutionCompleteOutcome.Conflict, ToolExecutionStateRules.ValidateCompletion(started,
            Completion() with { ExecutionId = "other-execution" }));
    }

    [Theory]
    [InlineData(ToolExecutionFailureKind.None, true)]
    [InlineData(ToolExecutionFailureKind.InvalidArguments, true)]
    [InlineData(ToolExecutionFailureKind.PermissionDenied, true)]
    [InlineData(ToolExecutionFailureKind.NotFound, true)]
    [InlineData(ToolExecutionFailureKind.Unsupported, true)]
    [InlineData(ToolExecutionFailureKind.Timeout, false)]
    [InlineData(ToolExecutionFailureKind.Cancelled, false)]
    [InlineData(ToolExecutionFailureKind.Exception, false)]
    [InlineData(ToolExecutionFailureKind.ProcessFailed, false)]
    [InlineData((ToolExecutionFailureKind)99, false)]
    [InlineData((ToolExecutionFailureKind)(-1), false)]
    public void PreEffectFailureAllowlist_IsFailClosedAndDoesNotReclassifyLegacyKnowledge(
        ToolExecutionFailureKind failureKind, bool compatible)
    {
        ToolResult failure = Failure() with { FailureKind = failureKind };
        Assert.Equal(compatible, ToolExecutionStateRules.IsEffectNotStartedFailure(failure));
        Assert.False(ToolExecutionStateRules.IsEffectNotStartedFailure(failure with { Success = true }));
        Assert.False(ToolExecutionStateRules.IsEffectNotStartedFailure(null!));
        ToolExecutionState candidate = Terminal(ToolEffectKnowledge.KnownEffectNotStarted) with { Result = failure };
        Assert.Equal(compatible, ToolExecutionStateRules.IsCoherentTerminal(candidate));
        ToolExecutionState started = new(Preparation(), ToolExecutionLifecycleState.Started,
            ToolEffectKnowledge.Unknown, Claim, Now.AddSeconds(1));
        Assert.Equal(compatible ? ToolExecutionCompleteOutcome.Completed : ToolExecutionCompleteOutcome.Conflict,
            ToolExecutionStateRules.ValidateCompletion(started, Completion() with { Result = failure }));

        foreach (ToolEffectKnowledge legacy in new[]
            { ToolEffectKnowledge.KnownNotExecuted, ToolEffectKnowledge.Unknown, ToolEffectKnowledge.OutcomeObserved })
        {
            ToolExecutionState priorContract = Terminal(legacy);
            Assert.True(ToolExecutionStateRules.IsCoherentTerminal(priorContract with
                { Result = priorContract.Result! with { FailureKind = failureKind } }));
        }
    }

    private static ToolExecutionPreparation Preparation() => new("execution", ToolExecutionSourceKind.Direct,
        "session", "thread", "agent", "run", 1, 0, "generic.action", "call", "{}", Now);

    private static ToolResult Failure() => new("call", "generic.action", false, "", "Original failure remains visible.");

    private static ToolEffectNotStartedEvidence Evidence() => new("trusted-host-adapter", "execution", Claim);

    private static ToolExecutionCompletion Completion() => new("execution", Claim, Now.AddSeconds(2),
        ToolEffectKnowledge.KnownEffectNotStarted, Failure()) { EffectEvidence = Evidence() };

    private static ToolExecutionState Terminal(ToolEffectKnowledge knowledge)
    {
        bool started = knowledge != ToolEffectKnowledge.KnownNotExecuted;
        return new(Preparation(), ToolExecutionLifecycleState.Terminal, knowledge,
            started ? Claim : null, started ? Now.AddSeconds(1) : null, Now.AddSeconds(2),
            Failure() with { Success = knowledge == ToolEffectKnowledge.OutcomeObserved })
        {
            EffectEvidence = knowledge == ToolEffectKnowledge.KnownEffectNotStarted ? Evidence() : null
        };
    }

    private static async Task<ToolExecutionState> PrepareStartedAsync(IToolExecutionStateStore store)
    {
        Assert.Equal(ToolExecutionPrepareOutcome.Created, (await store.TryPrepareAsync(Preparation())).Outcome);
        ToolExecutionStartResult started = await store.TryStartAsync(new("execution", Claim, Now.AddSeconds(1)));
        Assert.Equal(ToolExecutionStartOutcome.Started, started.Outcome);
        return Assert.IsType<ToolExecutionState>(started.State);
    }

    private static void AssertStateEqual(ToolExecutionState expected, ToolExecutionState? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }

    private sealed class StoreFixture(string backend) : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "tool-effect-evidence-" + Guid.NewGuid().ToString("N"));

        public IToolExecutionStateStore Open() => backend switch
        {
            "in-process" => new InProcessToolExecutionStateStore(),
            "in-memory" => new InMemoryToolExecutionStateStore(),
            "runtime-memory" => new InMemoryAgentRuntimeStore(),
            "sqlite" => new SqliteAgentStore(Path.Combine(_root, "kernel.db")),
            "file" => new FileSystemAgentStore(_root),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };

        public IToolExecutionStateStore ReopenOrSame(IToolExecutionStateStore store) =>
            backend is "sqlite" or "file" ? Open() : store;

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
