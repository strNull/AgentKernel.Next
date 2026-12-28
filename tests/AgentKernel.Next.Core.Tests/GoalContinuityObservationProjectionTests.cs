using System.Text;
using System.Text.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityObservationProjectionTests
{
    internal static readonly AgentExecutionScope Scope = new("projection-session", "projection-agent");
    internal const string ExecutionId = "projection-execution", ThreadId = "projection-thread";
    private static readonly DateTimeOffset Timestamp = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("ascii text ")]
    [InlineData("中文🙂\"\\\n\t<>&+")]
    public void FortyFourLargeResults_BoundTheActualEnvelopeWithoutDroppingCausalReferences(string unit)
    {
        ToolExecutionState[] states = Enumerable.Range(0, 44).Select(i => State(i, string.Concat(Enumerable.Repeat(unit, 6000)))).ToArray();
        string originals = JsonSerializer.Serialize(states);
        GoalContinuityObservationProjection projection = Project(states);
        JsonElement[] observations = projection.Envelope.GetProperty("observations").EnumerateArray().ToArray();
        Assert.Equal(44, observations.Length);
        Assert.Equal(44, projection.Observations.Count);
        Assert.Equal(states.Select(s => s.ExecutionId).Order(StringComparer.Ordinal),
            observations.Select(e => e.GetProperty("toolExecutionId").GetString()!).Order(StringComparer.Ordinal));
        Assert.InRange(Encoding.UTF8.GetByteCount(projection.Envelope.GetRawText()), 1, 128 * 1024);
        Assert.Equal(Encoding.UTF8.GetByteCount(projection.Envelope.GetRawText()), projection.EnvelopeUtf8Bytes);
        Assert.Matches("^[0-9A-F]{64}$", projection.SourceIdentity);
        Assert.Matches("^[0-9A-F]{64}$", projection.ProjectionIdentity);
        foreach (JsonElement observation in observations)
        {
            ToolExecutionState source = states.Single(s => s.ExecutionId == observation.GetProperty("toolExecutionId").GetString());
            Assert.Equal(source.Preparation.RunId, observation.GetProperty("runId").GetString());
            Assert.Equal(source.Preparation.Iteration, observation.GetProperty("iteration").GetInt32());
            Assert.Equal(source.Preparation.ToolOrdinal, observation.GetProperty("toolOrdinal").GetInt32());
            Assert.Equal(source.Preparation.ToolId, observation.GetProperty("toolId").GetString());
            Assert.Equal(source.Preparation.CallId, observation.GetProperty("callId").GetString());
            Assert.Equal("Terminal", observation.GetProperty("lifecycle").GetString());
            Assert.Equal("OutcomeObserved", observation.GetProperty("effectKnowledge").GetString());
            Assert.True(observation.GetProperty("originalSuccess").GetBoolean());
            Assert.False(observation.GetProperty("originalOutputTruncated").GetBoolean());
            Assert.Contains(observation.GetProperty("textCoverage").GetString(), new[] { "Excerpt", "ReferenceOnly" });
            string visible = observation.GetProperty("result").GetString()!;
            Assert.InRange(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(visible)), 2, 8 * 1024);
            Assert.DoesNotContain('\uFFFD', visible);
            Assert.Equal(source.ExecutionId, projection.Observations.Single(o => o.ToolExecutionId == source.ExecutionId).ToolExecutionId);
        }
        Assert.Equal(originals, JsonSerializer.Serialize(states));
        Assert.All(states, state => Assert.False(state.Result!.OutputTruncated));
    }

    [Fact]
    public void FullExcerptAndSourceTruncation_AreDifferentFacts()
    {
        ToolExecutionState full = State(0, "Complete short observation.");
        ToolExecutionState originalTruncated = State(1, "Producer already truncated this short body.") with
        { Result = State(1, "Producer already truncated this short body.").Result! with { OutputTruncated = true } };
        ToolExecutionState large = State(2, new string('x', 40000));
        GoalContinuityObservationProjection projection = Project([full, originalTruncated, large]);
        JsonElement[] observations = projection.Envelope.GetProperty("observations").EnumerateArray().ToArray();
        JsonElement fullItem = observations.Single(o => o.GetProperty("toolExecutionId").GetString() == full.ExecutionId);
        JsonElement producerItem = observations.Single(o => o.GetProperty("toolExecutionId").GetString() == originalTruncated.ExecutionId);
        JsonElement excerpt = observations.Single(o => o.GetProperty("toolExecutionId").GetString() == large.ExecutionId);
        Assert.Equal("Full", fullItem.GetProperty("textCoverage").GetString());
        Assert.Equal("Full", producerItem.GetProperty("textCoverage").GetString());
        Assert.True(producerItem.GetProperty("originalOutputTruncated").GetBoolean());
        Assert.Equal("Excerpt", excerpt.GetProperty("textCoverage").GetString());
        Assert.False(excerpt.GetProperty("originalOutputTruncated").GetBoolean());
        Assert.True(excerpt.GetProperty("originalTextLength").GetInt32() > excerpt.GetProperty("result").GetString()!.Length);
    }

    [Fact]
    public void StatusFailureArtifactsAndUnknown_AreNeverHiddenByBodyExcerpt()
    {
        ToolExecutionState state = State(0, new string('x', 70000));
        ToolResult result = state.Result! with
        {
            Success = false, FailureKind = ToolExecutionFailureKind.NotFound, Code = "tool.execution.notFound", ExitCode = 9,
            Error = new string('误', 30000), StandardError = "diagnostic", OutputTruncated = true,
            Artifacts = [new("primary-artifact", "text", "synthetic://result", ArtifactRef: new("referenced-artifact", "synthetic://ref"))]
        };
        state = state with { EffectKnowledge = ToolEffectKnowledge.Unknown, Result = result };
        string before = JsonSerializer.Serialize(state);
        JsonElement item = Assert.Single(Project([state]).Envelope.GetProperty("observations").EnumerateArray());
        Assert.Equal("Unknown", item.GetProperty("effectKnowledge").GetString());
        Assert.Equal("Terminal", item.GetProperty("lifecycle").GetString());
        Assert.False(item.GetProperty("originalSuccess").GetBoolean());
        Assert.Equal("NotFound", item.GetProperty("originalFailureKind").GetString());
        Assert.Equal("tool.execution.notFound", item.GetProperty("originalCode").GetString());
        Assert.Equal(9, item.GetProperty("originalExitCode").GetInt32());
        Assert.True(item.GetProperty("originalOutputTruncated").GetBoolean());
        string[] artifacts = item.GetProperty("artifactReferenceIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains("primary-artifact", artifacts);
        Assert.Contains("referenced-artifact", artifacts);
        Assert.Equal(before, JsonSerializer.Serialize(state));
    }

    [Fact]
    public void MissingRawResult_RemainsReferenceOnlyAndUnknownRatherThanEmptySuccess()
    {
        ToolExecutionState source = State(0, "unused") with
        {
            Lifecycle = ToolExecutionLifecycleState.Started,
            EffectKnowledge = ToolEffectKnowledge.Unknown,
            CompletedAtUtc = null,
            Result = null
        };
        JsonElement item = Assert.Single(Project([source]).Envelope.GetProperty("observations").EnumerateArray());
        Assert.Equal(source.ExecutionId, item.GetProperty("toolExecutionId").GetString());
        Assert.Equal("Started", item.GetProperty("lifecycle").GetString());
        Assert.Equal("Unknown", item.GetProperty("effectKnowledge").GetString());
        Assert.Equal("ReferenceOnly", item.GetProperty("textCoverage").GetString());
        Assert.Equal(string.Empty, item.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("originalSuccess").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("originalFailureKind").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("originalOutputTruncated").ValueKind);
        Assert.Null(source.Result);
    }

    [Fact]
    public void ReferencesAloneBeyondEnvelopeLimit_FailClosedRatherThanDiscardingThem()
    {
        ToolExecutionState state = State(0, "short");
        state = state with { Result = state.Result! with { Artifacts = [new(new string('r', 140000), "text", "synthetic://artifact")] } };
        string before = JsonSerializer.Serialize(state);
        Assert.False(GoalContinuityObservationProjector.TryCreate(Scope, ExecutionId, ThreadId, [state], out var projection, out string issue));
        Assert.Null(projection);
        Assert.Equal("continuity.observation_references_limit", issue);
        Assert.Equal(before, JsonSerializer.Serialize(state));
    }

    [Fact]
    public void MalformedUtf16Sources_CannotCollapseToReplacementCharacterIdentities()
    {
        ToolExecutionState original = State(0, "valid");
        foreach (string malformed in new[] { "\uD800", "\uDC00" })
        {
            ToolExecutionState[] cases =
            [
                original with { Result = original.Result! with { Output = malformed } },
                original with { Preparation = original.Preparation with { ArgumentsJson = malformed } },
                original with { Result = original.Result! with { Metadata = new Dictionary<string, string> { [malformed] = "value" } } }
            ];
            foreach (ToolExecutionState source in cases)
            {
                Assert.False(GoalContinuityObservationProjector.TryCreate(Scope, ExecutionId, ThreadId, [source],
                    out GoalContinuityObservationProjection? projection, out string issue));
                Assert.Null(projection);
                Assert.Equal("continuity.observation_projection_unavailable", issue);
            }
        }
        Assert.Equal("valid", original.Result!.Output);
    }

    [Fact]
    public void ChangesHiddenInsideIdenticalExcerpt_StillChangeCompleteSourceIdentity()
    {
        string head = new('h', 30000), tail = new('t', 30000);
        ToolExecutionState first = State(0, head + "FIRST" + tail);
        ToolExecutionState second = State(0, head + "OTHER" + tail);
        GoalContinuityObservationProjection a = Project([first]), b = Project([second]);
        Assert.Equal(Assert.Single(a.Observations).ModelVisibleResult, Assert.Single(b.Observations).ModelVisibleResult);
        Assert.NotEqual(a.SourceIdentity, b.SourceIdentity);
        Assert.NotEqual(a.ProjectionIdentity, b.ProjectionIdentity);
        Assert.NotEqual(Assert.Single(a.Envelope.GetProperty("observations").EnumerateArray()).GetProperty("sourceResultIdentity").GetString(),
            Assert.Single(b.Envelope.GetProperty("observations").EnumerateArray()).GetProperty("sourceResultIdentity").GetString());
    }

    [Fact]
    public void InputAndDictionaryOrder_ArePresentationOnly_ButArtifactArrayOrderIsSourceSemantics()
    {
        ToolExecutionState first = State(0, "short") with
        {
            Preparation = State(0, "short").Preparation with { Metadata = new Dictionary<string, string> { ["z"] = "last", ["a"] = "first" } },
            Result = State(0, "short").Result! with
            {
                Metadata = new Dictionary<string, string> { ["y"] = "second", ["b"] = "first" },
                Artifacts = [new("artifact-a", "text", "synthetic://a"), new("artifact-b", "text", "synthetic://b")]
            }
        };
        ToolExecutionState second = State(1, "other");
        GoalContinuityObservationProjection original = Project([first, second]);
        ToolExecutionState reorderedDictionaries = first with
        {
            Preparation = first.Preparation with { Metadata = new Dictionary<string, string> { ["a"] = "first", ["z"] = "last" } },
            Result = first.Result! with { Metadata = new Dictionary<string, string> { ["b"] = "first", ["y"] = "second" } }
        };
        GoalContinuityObservationProjection reordered = Project([second, reorderedDictionaries]);
        Assert.Equal(original.SourceIdentity, reordered.SourceIdentity);
        Assert.Equal(original.ProjectionIdentity, reordered.ProjectionIdentity);
        Assert.Equal(original.Envelope.GetRawText(), reordered.Envelope.GetRawText());
        ToolExecutionState reversedArtifacts = first with { Result = first.Result! with { Artifacts = first.Result.Artifacts!.Reverse().ToArray() } };
        Assert.NotEqual(original.SourceIdentity, Project([reversedArtifacts, second]).SourceIdentity);
    }

    [Theory]
    [InlineData("arguments")]
    [InlineData("metadata")]
    [InlineData("standard-error")]
    [InlineData("effect")]
    [InlineData("scope")]
    [InlineData("execution")]
    public void CompleteSourceIdentity_CoversFactsOutsideDisplayedOutput(string field)
    {
        ToolExecutionState source = State(0, "identical output");
        ToolExecutionState changed = field switch
        {
            "arguments" => source with { Preparation = source.Preparation with { ArgumentsJson = "{\"value\":2}" } },
            "metadata" => source with { Result = source.Result! with { Metadata = new Dictionary<string, string> { ["receipt"] = "different" } } },
            "standard-error" => source with { Result = source.Result! with { StandardError = "different" } },
            "effect" => source with { EffectKnowledge = ToolEffectKnowledge.Unknown },
            _ => source
        };
        GoalContinuityObservationProjection original = Project([source]);
        if (field == "scope")
        {
            AgentExecutionScope other = Scope with { SessionId = "other" };
            changed = source with { Preparation = source.Preparation with { SessionId = other.SessionId } };
            Assert.True(GoalContinuityObservationProjector.TryCreate(other, ExecutionId, ThreadId, [changed], out var projection, out _));
            Assert.NotEqual(original.SourceIdentity, projection!.SourceIdentity);
        }
        else if (field == "execution")
        {
            Assert.True(GoalContinuityObservationProjector.TryCreate(Scope, "other", ThreadId, [source], out var projection, out _));
            Assert.NotEqual(original.SourceIdentity, projection!.SourceIdentity);
        }
        else Assert.NotEqual(original.SourceIdentity, Project([changed]).SourceIdentity);
    }

    [Theory]
    [InlineData("query-limit")]
    [InlineData("missing-reference")]
    [InlineData("wrong-scope")]
    public async Task CompleteAuthorityChecks_PrecedeBodyProjectionAndAssessorDispatch(string faultKind)
    {
        ObservationAuthorityView? fault = null;
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch1", "candidate"], wrapStore: store =>
            {
                IObservationAuthorityStore view = DispatchProxy.Create<IObservationAuthorityStore, ObservationAuthorityView>();
                fault = (ObservationAuthorityView)(object)view;
                fault.Inner = store;
                fault.FaultKind = faultKind;
                return view;
            });
        AgentRunResult result = await f.StartAsync();
        Assert.Equal(GoalContinuityStopReason.SourceConflict, result.GoalContinuity?.StopReason);
        Assert.Equal("continuity.tool_references_invalid", result.GoalContinuity?.ReasonCode);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.DoesNotContain(f.Model.Requests, request => request.ResponseFormat?.Name == GoalContinuityModelAssessor.FormatName);
        Assert.NotNull(fault!.SourceJson);
        IReadOnlyList<ToolExecutionState> actual = await ((IToolExecutionStateStore)fault.Inner).QueryToolExecutionStatesAsync(
            new(Scope.SessionId, ThreadId, Scope.AgentId, Take: 1000));
        Assert.Single(actual);
        Assert.Equal(fault.SourceJson, JsonSerializer.Serialize(actual));
        Assert.Single(await f.JobsAsync());
        Assert.False(result.IsCompleted);
        if (faultKind == "query-limit")
        {
            IReadOnlyList<ToolExecutionState> view = Assert.IsAssignableFrom<IReadOnlyList<ToolExecutionState>>(fault.ProjectedStates);
            Assert.Equal(256, view.Count);
            Assert.Equal(256, view.Select(state => state.ExecutionId).Distinct(StringComparer.Ordinal).Count());
            Assert.All(view, state =>
            {
                Assert.Equal(Scope.SessionId, state.Preparation.SessionId);
                Assert.Equal(Scope.AgentId, state.Preparation.AgentId);
                Assert.Equal(ThreadId, state.Preparation.ThreadId);
                Assert.True(ToolExecutionStateRules.IsCoherentTerminal(state));
                Assert.Contains(state.ExecutionId, fault.ProjectedSnapshot!.References.ToolExecutionIds);
                Assert.Contains(state.Preparation.RunId, fault.ProjectedSnapshot.References.RunIds);
            });
        }
    }

    public interface IObservationAuthorityStore : IAgentRuntimeStore, IToolExecutionStateStore,
        IAgentExecutionIterationBudgetStore, IAgentExecutionJobBoundaryStore { }

    // This view corrupts only synthetic read responses; it never writes forged authority to the store.
    public class ObservationAuthorityView : DispatchProxy
    {
        internal IAgentRuntimeStore Inner { get; set; } = null!;
        internal string FaultKind { get; set; } = string.Empty;
        internal string? SourceJson { get; private set; }
        internal IReadOnlyList<ToolExecutionState>? ProjectedStates { get; private set; }
        internal AgentExecutionSnapshot? ProjectedSnapshot { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IToolExecutionStateStore.QueryToolExecutionStatesAsync))
                return ReadToolsAsync((ToolExecutionStateQuery)args![0]!, (CancellationToken)args[1]!);
            if (targetMethod.Name == nameof(IAgentExecutionStore.GetAsync) && args?[0] is AgentExecutionScope scope)
                return ReadExecutionAsync(scope, (string)args[1]!, (CancellationToken)args[2]!);
            try { return targetMethod.Invoke(Inner, args); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private async Task<AgentExecutionSnapshot?> ReadExecutionAsync(AgentExecutionScope scope, string id, CancellationToken cancellationToken)
        {
            AgentExecutionSnapshot? snapshot = await ((IAgentExecutionStore)Inner).GetAsync(scope, id, cancellationToken);
            if (FaultKind != "query-limit" || snapshot is null) return snapshot;
            IReadOnlyList<ToolExecutionState> actual = await ((IToolExecutionStateStore)Inner).QueryToolExecutionStatesAsync(
                new(scope.SessionId, snapshot.Record.PrimaryThreadId, scope.AgentId, Take: 1000), cancellationToken);
            IReadOnlyList<ToolExecutionState> view = Project(actual);
            if (view.Count != 256) return snapshot;
            ProjectedSnapshot = snapshot with
            {
                References = snapshot.References with { ToolExecutionIds = view.Select(state => state.ExecutionId).ToArray() }
            };
            return ProjectedSnapshot;
        }

        private async Task<IReadOnlyList<ToolExecutionState>> ReadToolsAsync(ToolExecutionStateQuery query, CancellationToken cancellationToken)
        {
            IReadOnlyList<ToolExecutionState> actual = await ((IToolExecutionStateStore)Inner).QueryToolExecutionStatesAsync(query, cancellationToken);
            return Project(actual);
        }

        private IReadOnlyList<ToolExecutionState> Project(IReadOnlyList<ToolExecutionState> actual)
        {
            if (actual.Count != 1 || !ToolExecutionStateRules.IsCoherentTerminal(actual[0])) return actual;
            SourceJson ??= JsonSerializer.Serialize(actual);
            ToolExecutionState original = actual[0];
            ProjectedStates = FaultKind switch
            {
                "missing-reference" => [],
                "wrong-scope" => [original with { Preparation = original.Preparation with { SessionId = "foreign-session" } }],
                "query-limit" => Enumerable.Range(0, 256).Select(index => index == 0 ? original : original with
                {
                    Preparation = original.Preparation with { ExecutionId = "synthetic-" + index, CallId = "synthetic-call-" + index,
                        Iteration = index / 8, ToolOrdinal = index % 8 },
                    Result = original.Result! with { CallId = "synthetic-call-" + index }
                }).ToArray(),
                _ => throw new InvalidOperationException("Unknown synthetic fault.")
            };
            return ProjectedStates;
        }
    }

    internal static GoalContinuityObservationProjection Project(IReadOnlyList<ToolExecutionState> states)
    {
        Assert.True(GoalContinuityObservationProjector.TryCreate(Scope, ExecutionId, ThreadId, states,
            out GoalContinuityObservationProjection? projection, out string issue), issue);
        return Assert.IsType<GoalContinuityObservationProjection>(projection);
    }

    internal static ToolExecutionState State(int index, string output)
    {
        string id = "effect-" + index.ToString("D3"), call = "call-" + index.ToString("D3");
        ToolExecutionPreparation preparation = new(id, ToolExecutionSourceKind.Direct, Scope.SessionId, ThreadId, Scope.AgentId,
            "run-" + index / 24, index / 3, index % 3, "generic.observe", call, "{}", Timestamp.AddSeconds(index));
        ToolResult result = new(call, preparation.ToolId, true, output, StartedAtUtc: Timestamp.AddSeconds(index),
            CompletedAtUtc: Timestamp.AddSeconds(index + 1), Artifacts: [new("artifact-" + index, "text", "synthetic://" + index)]);
        return new(preparation, ToolExecutionLifecycleState.Terminal, ToolEffectKnowledge.OutcomeObserved,
            "claim-" + index, Timestamp.AddSeconds(index), Timestamp.AddSeconds(index + 1), result);
    }
}
