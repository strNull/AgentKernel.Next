using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using static AgentKernel.Next.Core.Tests.ObservationProjectionTestFixture;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityObservationProjectionRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FortyFourLargeResultsAcrossTwoRuns_PreserveAuthority_OptInRemovesOnlyPresentationLimit(bool projected)
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch22", "report", "batch22", "report"], projected: projected, stageHandoff: true);
        AgentRunResult first = await f.StartAsync();
        Assert.NotNull(first.StageHandoff);
        AgentExecutionSnapshot firstSnapshot = await f.CurrentAsync();
        IReadOnlyList<ToolExecutionState> originalEffects = await f.EffectsAsync();
        HashSet<string> firstIds = originalEffects.Select(effect => effect.ExecutionId).ToHashSet(StringComparer.Ordinal);
        string originalStates = StableEffects(originalEffects);
        MultimodalMessage[] originalMessages = (await f.HistoryAsync()).ToArray();
        HashSet<string> firstMessageIds = originalMessages.Select(message => message.MessageId).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(22, originalEffects.Count);
        Assert.Equal(2, f.Model.Calls);

        AgentExecutionContinuationRequest request = f.Resume(firstSnapshot);
        AgentExecutionContinuationResult continuation = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(continuation.Disposition, continuation.Issues);
        AgentRunResult result = await f.WaitForResultAsync(continuation.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        IReadOnlyList<ToolExecutionState> effects = await f.EffectsAsync();
        Assert.Equal(44, f.Tool.Calls);
        Assert.Equal(44, effects.Count);
        Assert.Equal(originalStates, StableEffects(effects.Where(effect => firstIds.Contains(effect.ExecutionId))));
        Assert.Equal(JsonSerializer.Serialize(originalMessages), JsonSerializer.Serialize((await f.HistoryAsync())
            .Where(message => firstMessageIds.Contains(message.MessageId)).ToArray()));
        await AssertOriginalResultsRemainCompleteAsync(f);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single(after.Continuations);
        Assert.Equal(ExecutionContinuationIntent.NormalResume, after.Continuations[0].Intent);
        Assert.Equal(2, after.IterationBudget!.Reservations.Count);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget));
        Assert.Equal(25, after.IterationBudget.Policy.MaxTotalIterationSlots);
        Assert.Null(after.Terminalization);
        Assert.False(result.IsCompleted);
        Assert.Equal(AgentExecutionLifecycleState.Active, after.Record.LifecycleState);
        Assert.Equal(0, f.Host.Evaluations);
        if (projected)
        {
            Assert.Equal(GoalContinuityStopReason.NeedHumanInput, result.GoalContinuity!.StopReason);
            Assert.Equal("stage_handoff.awaiting_confirmation", result.GoalContinuity.ReasonCode);
            Assert.NotNull(result.StageHandoff);
            Assert.NotEqual(first.StageHandoff!.RunId, result.StageHandoff.RunId);
            Assert.Equal(4, f.Model.Calls);
            Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation,
                (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
            ProviderMessageProtocol.Validate(f.Model.Requests.Last().Messages);
        }
        else
        {
            Assert.Null(result.StageHandoff);
            Assert.Equal(GoalContinuityStopReason.SourceUnavailable, result.GoalContinuity!.StopReason);
            Assert.Equal("continuity.observations_limit", result.GoalContinuity.ReasonCode);
            Assert.Equal(3, f.Model.Calls);
        }
        string state = JsonSerializer.Serialize(after);
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(retry.Disposition, retry.Issues);
        Assert.Equal(continuation.Job.JobId, retry.Job!.JobId);
        Assert.Equal(state, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(44, f.Tool.Calls);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("filesystem")]
    public async Task BoundedAssessorInput_WithPlainFiniteBudget_PreservesEverySourceAcrossAllBackends(string backend)
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(backend);
        string? beforeEffects = null, beforeHistory = null;
        f.Model.BeforeAssessment = async () =>
        {
            beforeEffects = StableEffects(await f.EffectsAsync());
            beforeHistory = JsonSerializer.Serialize(await f.HistoryAsync());
        };
        AgentRunResult result = await f.StartAsync();
        Assert.True(result.GoalContinuity is not null,
            $"Missing goal assessment. Backend={backend}, Thread={result.Thread.Status}, " +
            $"Checkpoint={result.Checkpoint?.Kind}, Tools={f.Tool.Calls}, Model={f.Model.Calls}.");
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(44, f.Tool.Calls);
        ModelCompletionRequest assessment = Assert.Single(f.Model.Requests,
            request => request.ResponseFormat?.Name == "goal_continuity_assessment_v1");
        Assert.Empty(assessment.AvailableTools);
        using JsonDocument data = JsonDocument.Parse(Assert.Single(assessment.Messages, message => message.Role == MessageRole.User).GetPrimaryText());
        JsonElement observations = data.RootElement.GetProperty("observations");
        JsonElement projection = data.RootElement.GetProperty("observationProjection");
        Assert.Equal(JsonValueKind.Array, observations.ValueKind);
        Assert.Equal(JsonValueKind.Object, projection.ValueKind);
        Assert.Equal(44, observations.GetArrayLength());
        Assert.Equal("goal-continuity-observation-projection-v1", projection.GetProperty("schema").GetString());
        Assert.Equal(44, projection.GetProperty("observationCount").GetInt32());
        Assert.Equal(131072, projection.GetProperty("maxEnvelopeUtf8Bytes").GetInt32());
        Assert.Equal(8192, projection.GetProperty("maxResultUtf8Bytes").GetInt32());
        byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new { observations, observationProjection = projection });
        Assert.True(envelope.Length <= 131072);
        Assert.False(data.RootElement.TryGetProperty("observationProjectionDiagnostics", out _));
        OrchestrationEvent diagnostic = Assert.Single(await f.Store.QueryAsync(new OrchestrationEventQuery(
            Scope.SessionId, ThreadId, OrchestrationEventType.ModelRequested)),
            item => item.Metadata?.ContainsKey("observationProjection.sourceIdentity") == true);
        Assert.Equal(projection.GetProperty("sourceIdentity").GetString(), diagnostic.Metadata!["observationProjection.sourceIdentity"]);
        Assert.Equal(envelope.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), diagnostic.Metadata["observationProjection.envelopeUtf8Bytes"]);
        Assert.Equal("44", diagnostic.Metadata["observationProjection.observationCount"]);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Metadata["observationProjection.projectionIdentity"]));
        IReadOnlyList<ToolExecutionState> states = await f.EffectsAsync();
        Assert.Equal(states.Select(state => state.ExecutionId).Order(StringComparer.Ordinal), observations.EnumerateArray()
            .Select(observation => observation.GetProperty("toolExecutionId").GetString()!).Order(StringComparer.Ordinal));
        foreach (JsonElement observation in observations.EnumerateArray())
        {
            ToolExecutionState source = states.Single(state => state.ExecutionId == observation.GetProperty("toolExecutionId").GetString());
            Assert.Equal(source.Preparation.RunId, observation.GetProperty("runId").GetString());
            Assert.Equal(source.Preparation.CallId, observation.GetProperty("callId").GetString());
            Assert.Equal(source.Preparation.ToolId, observation.GetProperty("toolId").GetString());
            Assert.Equal("Terminal", observation.GetProperty("lifecycle").GetString());
            Assert.Equal("OutcomeObserved", observation.GetProperty("effectKnowledge").GetString());
            Assert.True(observation.GetProperty("originalSuccess").GetBoolean());
            Assert.False(observation.GetProperty("originalOutputTruncated").GetBoolean());
            Assert.True(observation.TryGetProperty("iteration", out _));
            Assert.True(observation.TryGetProperty("toolOrdinal", out _));
            Assert.True(observation.TryGetProperty("sourceResultIdentity", out _));
            Assert.True(observation.TryGetProperty("textCoverage", out _));
            Assert.True(observation.TryGetProperty("artifactReferenceIds", out _));
            Assert.True(Encoding.UTF8.GetByteCount(observation.GetProperty("result").GetString()!) <= 8192);
        }
        Assert.Equal(beforeEffects, StableEffects(await f.EffectsAsync()));
        Assert.Equal(beforeHistory, JsonSerializer.Serialize(await f.HistoryAsync()));
        await AssertOriginalResultsRemainCompleteAsync(f);
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.Null(snapshot.StartPayload!.Payload.RunRequest!.Options!.StageHandoff);
        Assert.Null(snapshot.IterationBudget!.Policy.VerificationFeedbackPolicy);
        Assert.Single(snapshot.IterationBudget.Reservations);
        Assert.Null(snapshot.Terminalization);
        Assert.Single(await f.JobsAsync());
        using JsonDocument progress = ReadProgress(result.Checkpoint!);
        Assert.Equal("goal-continuity-source-progress-v1", progress.RootElement.GetProperty("Schema").GetString());
        Assert.Equal(projection.GetProperty("sourceIdentity").GetString(), Assert.Single(progress.RootElement.GetProperty("AssessedObservations").EnumerateArray()).GetString());

        await f.ReopenAsync();
        AgentRunResult restored = Assert.IsType<AgentRunResult>(await f.Kernel.GetJobResultAsync(f.LastJobId!));
        Assert.Equal(result.Checkpoint!.Metadata!["kernel.goal-continuity.progress.v1"], restored.Checkpoint!.Metadata!["kernel.goal-continuity.progress.v1"]);
        Assert.Equal(beforeEffects, StableEffects(await f.EffectsAsync()));
        Assert.Equal(44, f.Tool.Calls);
    }

    [Fact]
    public async Task SameSourcesAfterAssessment_DoNotBecomeNewProgressOrAnotherAutomaticModelTurn()
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch44", "candidate", "candidate"]);
        f.Model.AssessmentRecommendation = "continue";
        AgentRunResult result = await f.StartAsync();
        Assert.Equal(GoalContinuityStopReason.NoProgress, result.GoalContinuity!.StopReason);
        Assert.Equal("continuity.no_new_observation", result.GoalContinuity.ReasonCode);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(4, f.Model.Calls);
        Assert.Single(f.Model.Requests, request => request.ResponseFormat?.Name == "goal_continuity_assessment_v1");
        Assert.Equal(44, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
        Assert.Empty((await f.CurrentAsync()).Continuations);
        await AssertOriginalResultsRemainCompleteAsync(f);
    }

    [Fact]
    public async Task LargeUnknownEffect_IsCheckedBeforeAnyBoundedAssessorOrReportProjection()
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch44", "report"], stageHandoff: true);
        f.Tool.UnknownAt = 44;
        AgentRunResult result = await f.StartAsync();
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.Equal("continuity.tool_effect_unsettled", result.GoalContinuity.ReasonCode);
        Assert.Null(result.StageHandoff);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(44, f.Tool.Calls);
        ToolExecutionState unknown = Assert.Single(await f.EffectsAsync(), state => state.EffectKnowledge == ToolEffectKnowledge.Unknown);
        Assert.Equal(f.Tool.Results[unknown.Preparation.CallId].Output, unknown.Result!.Output);
        Assert.False(unknown.Result.Success);
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, (await f.CurrentAsync()).Record.LifecycleState);
        Assert.Single(await f.JobsAsync());
        Assert.Null((await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Report);
    }

    [Fact]
    public async Task ProjectedProgress_ReopensAcrossApprovalAndInput_InOriginalRunWithoutRefillingAssessmentOrBudget()
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch1", "candidate", "risky", "input", "report"], stageHandoff: true, managedInput: true);
        f.Model.AssessmentRecommendation = "continue";
        AgentRunResult pending = await f.StartAsync();
        Assert.NotNull(pending.PendingApproval);
        AgentExecutionSnapshot first = await f.CurrentAsync();
        string originalRun = first.Admission!.RunId;
        string budget = JsonSerializer.Serialize(first.IterationBudget);
        using (JsonDocument progress = ReadProgress(pending.PendingApproval!.Checkpoint))
            Assert.Equal(1, progress.RootElement.GetProperty("Assessments").GetInt32());
        Assert.Null(pending.StageHandoff);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(4, f.Model.Calls);

        await f.ReopenAsync();
        AgentExecutionContinuationResult approved = await f.DecideApprovalAsync(ApprovalDecisionKind.Approved, "approve");
        AgentRunResult inputWait = await f.WaitForResultAsync(approved.Job!.JobId);
        Assert.NotNull(inputWait.PendingExternalInput);
        Assert.Null(inputWait.StageHandoff);
        Assert.Equal(originalRun, (await f.CurrentAsync()).Admission!.RunId);
        using (JsonDocument progress = ReadProgress(inputWait.PendingExternalInput!.Checkpoint))
        {
            Assert.Equal("goal-continuity-source-progress-v1", progress.RootElement.GetProperty("Schema").GetString());
            Assert.Equal(1, progress.RootElement.GetProperty("Assessments").GetInt32());
        }
        await f.ReopenAsync();
        AgentExecutionContinuationResult supplied = await f.ProvideInputAsync();
        AgentRunResult returned = await f.WaitForResultAsync(supplied.Job!.JobId);
        Assert.NotNull(returned.StageHandoff);
        Assert.Equal(originalRun, returned.StageHandoff.RunId);
        Assert.Equal(1, returned.GoalContinuity!.AssessmentsPerformed);
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Single(final.References.RunIds);
        Assert.Single(final.IterationBudget!.Reservations);
        Assert.Equal(budget, JsonSerializer.Serialize(final.IterationBudget));
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget));
        Assert.Equal(2, f.Tool.Calls);
        Assert.Equal(6, f.Model.Calls);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        Assert.Null(final.Terminalization);
        ProviderMessageProtocol.Validate(f.Model.Requests.Last().Messages);
        await AssertOriginalResultsRemainCompleteAsync(f);
    }

    [Fact]
    public async Task ProjectionPolicy_DoesNotExecuteRejectedApprovalOrTreatItsDenialAsNewProgress()
    {
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch1", "candidate", "risky", "report"], stageHandoff: true);
        f.Model.AssessmentRecommendation = "continue";
        AgentRunResult pending = await f.StartAsync();
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        int calls = f.Model.Calls;
        await f.ReopenAsync();
        AgentExecutionContinuationResult rejected = await f.DecideApprovalAsync(ApprovalDecisionKind.Rejected, "reject");
        AgentRunResult stopped = await f.WaitForResultAsync(rejected.Job!.JobId);
        Assert.Null(stopped.StageHandoff);
        Assert.Equal(GoalContinuityStopReason.NeedHumanInput, stopped.GoalContinuity!.StopReason);
        Assert.Equal("continuity.approval_denied", stopped.GoalContinuity.ReasonCode);
        Assert.Equal(calls, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.EffectsAsync());
        Assert.DoesNotContain(await f.EffectsAsync(), effect => effect.Preparation.CallId == approval.ToolCall!.CallId);
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.Role == MessageRole.Tool && message.ToolCallId == approval.ToolCall!.CallId);
        Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
        Assert.Single((await f.CurrentAsync()).IterationBudget!.Reservations);
    }

    [Theory]
    [InlineData(false, "missing-count")]
    [InlineData(false, "missing-context")]
    [InlineData(false, "duplicate")]
    [InlineData(false, "wrong-case")]
    [InlineData(false, "wrong-type")]
    [InlineData(false, "unknown")]
    [InlineData(false, "legacy-schema")]
    [InlineData(false, "zero-with-observations")]
    [InlineData(true, "missing-count")]
    [InlineData(true, "missing-context")]
    [InlineData(true, "duplicate")]
    [InlineData(true, "wrong-case")]
    [InlineData(true, "wrong-type")]
    [InlineData(true, "unknown")]
    [InlineData(true, "legacy-schema")]
    [InlineData(true, "zero-with-observations")]
    public async Task MalformedDurableSourceProgress_AfterReopenDoesNotResetCountersOrExecute(bool input, string change)
    {
        ProgressFaultState fault = new(change);
        await using ObservationProjectionTestFixture f = await ObservationProjectionTestFixture.CreateAsync(
            script: ["batch1", "candidate", input ? "input" : "risky"], managedInput: input,
            wrapStore: store =>
            {
                IProgressFaultStore view = DispatchProxy.Create<IProgressFaultStore, ProgressFaultProxy>();
                ProgressFaultProxy proxy = (ProgressFaultProxy)(object)view;
                proxy.Inner = store;
                proxy.Fault = fault;
                return view;
            });
        f.Model.AssessmentRecommendation = "continue";
        AgentRunResult wait = await f.StartAsync();
        Assert.True(fault.Injected);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.NotNull(before.AcceptedExitReceipt);
        WorkflowCheckpoint source = input ? wait.PendingExternalInput!.Checkpoint : wait.PendingApproval!.Checkpoint;
        Assert.Equal(ExecutionCheckpointIdentity.Compute(source), before.AcceptedExitReceipt!.CheckpointBinding!.CanonicalDigest);
        string budget = JsonSerializer.Serialize(before.IterationBudget);
        string effects = StableEffects(await f.EffectsAsync());
        int modelCalls = f.Model.Calls, toolCalls = f.Tool.Calls;

        await f.ReopenAsync();
        AgentExecutionContinuationResult continuation = input
            ? await f.ProvideInputAsync("malformed-input-resume")
            : await f.DecideApprovalAsync(ApprovalDecisionKind.Approved, "malformed-approval-resume");
        AgentRunResult result = await f.WaitForResultAsync(continuation.Job!.JobId);
        Assert.Equal(GoalContinuityStopReason.SourceConflict, result.GoalContinuity!.StopReason);
        Assert.Equal("continuity.source_invalid", result.GoalContinuity.ReasonCode);
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(toolCalls, f.Tool.Calls);
        Assert.Equal(effects, StableEffects(await f.EffectsAsync()));
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Single(after.IterationBudget!.Reservations);
        Assert.Equal(budget, JsonSerializer.Serialize(after.IterationBudget));
        Assert.Equal(before.Admission!.RunId, after.Admission!.RunId);
        Assert.Null(after.Terminalization);
        if (!input) Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(wait.PendingApproval!.ApprovalId));
    }

    public interface IProgressFaultStore : IAgentRuntimeStore, IToolExecutionStateStore,
        IAgentExecutionIterationBudgetStore, IAgentExecutionJobBoundaryStore, IAgentExecutionExternalInputStore { }

    internal sealed class ProgressFaultState(string change)
    {
        internal string Change { get; } = change;
        internal bool Injected { get; set; }
    }

    // Deliberately corrupt the synthetic producer's checkpoint before its normal durable binding.
    // This tests progress parsing on a valid accepted checkpoint, rather than failing an unrelated digest check.
    public class ProgressFaultProxy : DispatchProxy
    {
        internal IAgentRuntimeStore Inner { get; set; } = null!;
        private ProgressFaultState _fault = null!;
        internal ProgressFaultState Fault { set => _fault = value; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (!_fault.Injected && args is { Length: > 0 })
            {
                if (targetMethod!.Name == nameof(IThreadStateStore.SaveCheckpointAsync) &&
                    args[0] is WorkflowCheckpoint { Kind: WorkflowCheckpointKind.AwaitingApproval } checkpoint)
                    Corrupt(checkpoint);
                else if (targetMethod!.Name == nameof(IAgentExecutionExternalInputStore.SaveManagedExternalInputRequestAsync) &&
                    args[0] is ManagedExternalInputWaitRequest wait)
                {
                    Corrupt(wait.Request.Checkpoint);
                    args[0] = wait with { CheckpointDigest = ExecutionCheckpointIdentity.Compute(wait.Request.Checkpoint) };
                }
            }
            try { return targetMethod!.Invoke(Inner, args); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            { ExceptionDispatchInfo.Capture(exception.InnerException).Throw(); throw; }
        }

        private void Corrupt(WorkflowCheckpoint checkpoint)
        {
            var metadata = Assert.IsAssignableFrom<IDictionary<string, string>>(checkpoint.Metadata);
            const string key = "kernel.goal-continuity.progress.v1";
            JsonObject progress = JsonNode.Parse(metadata[key])!.AsObject();
            Assert.Equal(1, progress["Assessments"]!.GetValue<int>());
            Assert.Single(progress["AssessedObservations"]!.AsArray());
            switch (_fault.Change)
            {
                case "missing-count": progress.Remove("Assessments"); break;
                case "missing-context": progress.Remove("ContextIdentity"); break;
                case "wrong-case": progress["assessments"] = progress["Assessments"]!.DeepClone(); progress.Remove("Assessments"); break;
                case "wrong-type": progress["Assessments"] = "1"; break;
                case "unknown": progress["Unrecognized"] = true; break;
                case "legacy-schema": progress["Schema"] = "goal-continuity-progress-v1"; break;
                case "zero-with-observations": progress["Assessments"] = 0; break;
            }
            string encoded = progress.ToJsonString();
            metadata[key] = _fault.Change == "duplicate" ? encoded[..^1] + ",\"Assessments\":1}" : encoded;
            _fault.Injected = true;
        }
    }

    private static JsonDocument ReadProgress(WorkflowCheckpoint checkpoint) =>
        JsonDocument.Parse(checkpoint.Metadata!["kernel.goal-continuity.progress.v1"]);

    private static string StableEffects(IEnumerable<ToolExecutionState> effects) =>
        JsonSerializer.Serialize(effects.OrderBy(effect => effect.ExecutionId, StringComparer.Ordinal));

    private static async Task AssertOriginalResultsRemainCompleteAsync(ObservationProjectionTestFixture fixture)
    {
        IReadOnlyList<MultimodalMessage> history = await fixture.HistoryAsync();
        IReadOnlyList<ToolExecutionState> states = await fixture.EffectsAsync();
        foreach (ToolExecutionState effect in states)
        {
            ToolResult original = fixture.Tool.Results[effect.Preparation.CallId];
            Assert.Equal(original.Output, effect.Result!.Output);
            Assert.Equal(original.Success, effect.Result.Success);
            Assert.False(effect.Result.OutputTruncated);
            Assert.True(effect.Result.Output.Length >= fixture.Tool.OutputLength);
            if (effect.Result.Success)
            {
                MultimodalMessage message = Assert.Single(history, item => item.Role == MessageRole.Tool && item.ToolCallId == original.CallId);
                Assert.Contains(original.Output, message.GetPrimaryText(), StringComparison.Ordinal);
            }
        }
    }
}
