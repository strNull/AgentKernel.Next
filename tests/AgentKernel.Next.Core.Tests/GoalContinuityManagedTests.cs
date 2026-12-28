using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

/// <summary>
/// Exercises the production continuity assessor and managed dispatch path. Only the
/// provider and external tools are scripted; no assessment or gate verdict is mocked.
/// </summary>
public sealed class GoalContinuityManagedTests
{
    [Theory]
    [InlineData("numbers")]
    [InlineData("sources")]
    public async Task DifferentGoals_UseSameProductionAssessor_AndContinueInsideOriginalRun(string goalKind)
    {
        await using Fixture f = await Fixture.CreateAsync(goalKind);
        AgentRunResult result = await f.RunAsync();

        GoalContinuityResult outcome = Assert.IsType<GoalContinuityResult>(result.GoalContinuity);
        Assert.Equal(GoalContinuityStopReason.NeedVerification, outcome.StopReason);
        Assert.Equal(2, outcome.AssessmentsPerformed);
        Assert.Equal(GoalContinuityRecommendation.ReturnCandidate, outcome.LastAssessment!.Recommendation);
        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Active, result.Thread.Status);
        Assert.Equal(6, f.Model.Requests.Count);
        Assert.Equal(Enumerable.Range(0, 6), f.Model.Requests.Select(r => r.Iteration));
        Assert.Equal(2, f.Tool.Calls);

        ModelCompletionRequest[] assessments = f.Model.Requests.Where(IsAssessment).ToArray();
        Assert.Equal(2, assessments.Length);
        foreach (ModelCompletionRequest request in assessments)
        {
            Assert.Empty(request.AvailableTools);
            Assert.Equal(0, request.ResponseFormat!.MaxRepairAttempts);
            Assert.Contains(f.Goal, string.Join("\n", request.Messages.Select(m => m.GetPrimaryText())));
        }
        Assert.All(f.Context.Requests, request =>
        {
            Assert.Equal(f.OriginalMessage.MessageId, request.OriginalGoalMessage.MessageId);
            Assert.Equal(f.Goal, request.OriginalGoalMessage.GetPrimaryText());
            Assert.Equal(Fixture.ExecutionId, request.AgentExecutionId);
            Assert.Equal(Fixture.Scope, request.Scope);
        });
        Assert.NotEmpty(f.Context.Requests);
        Assert.All(f.Context.ResolvedFingerprints, value => Assert.Equal(f.StartFingerprint, value));

        ToolExecutionState[] effects = (await f.ToolStatesAsync()).ToArray();
        Assert.Equal(2, effects.Length);
        Assert.All(effects, effect => Assert.Equal(ToolEffectKnowledge.OutcomeObserved, effect.EffectKnowledge));
        Assert.Equal(effects.Select(e => e.ExecutionId).Order(), outcome.LastAssessment.ToolExecutionIds.Order());
        Assert.Equal(goalKind == "numbers" ? new[] { "5", "10" } : new[] { "source-alpha: 17", "source-beta: 23" },
            f.Tool.Outputs.ToArray());

        await f.AssertSafeReturnedAsync(expectedModelCalls: 6);
        string before = JsonSerializer.Serialize(await f.SnapshotAsync());
        Assert.Equal(f.JobId, (await f.Kernel.StartAgentExecutionAsync(f.Start)).Job!.JobId);
        Assert.Equal(before, JsonSerializer.Serialize(await f.SnapshotAsync()));
        Assert.Equal(6, f.Model.Requests.Count);
        Assert.Equal(2, f.Tool.Calls);
    }

    [Fact]
    public async Task DefaultOff_PreservesLegacyCompletion_WithoutReadingContinuitySources()
    {
        await using Fixture f = await Fixture.CreateAsync("numbers", enabled: false);
        AgentRunResult result = await f.RunAsync();

        Assert.True(result.IsCompleted);
        Assert.Null(result.GoalContinuity);
        Assert.Equal(ConversationThreadStatus.Completed, result.Thread.Status);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.Kernel.GetJobAsync(f.JobId!))!.Status);
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.DoesNotContain(f.Model.Requests, IsAssessment);
        Assert.Empty(f.Context.Requests);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Null((await f.SnapshotAsync()).Terminalization);
    }

    [Theory]
    [InlineData(GoalContinuityControl.WaitForHuman, GoalContinuityStopReason.NeedHumanInput)]
    [InlineData(GoalContinuityControl.Cancel, GoalContinuityStopReason.CancelRequested)]
    public async Task InitialHumanControl_ComesFromPersistedSource_AndDispatchesNothing(
        GoalContinuityControl control, GoalContinuityStopReason reason)
    {
        await using Fixture f = await Fixture.CreateAsync("sources", control: control);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(reason, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Equal(0, result.GoalContinuity.AssessmentsPerformed);
        Assert.Empty(f.Model.Requests);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.NotEmpty(f.Context.Requests);
        await f.AssertSafeReturnedAsync(expectedModelCalls: 0);
    }

    [Theory]
    [InlineData(GoalContinuityControl.WaitForHuman, GoalContinuityStopReason.NeedHumanInput)]
    [InlineData(GoalContinuityControl.Cancel, GoalContinuityStopReason.CancelRequested)]
    public async Task HumanControlChangingDuringActionModelCall_BlocksUndeclaredToolResponse(
        GoalContinuityControl control, GoalContinuityStopReason reason)
    {
        await using Fixture f = await Fixture.CreateAsync("sources");
        f.Model.BeforeActionResponse = () =>
        {
            Assert.NotEmpty(f.Context.ResolvedControls);
            Assert.All(f.Context.ResolvedControls, observed => Assert.Equal(GoalContinuityControl.Continue, observed));
            // The external user-control observation changes while this provider call
            // is in flight; no task/store or assessment verdict is changed.
            f.Context.LiveControl = control;
        };

        AgentRunResult result = await f.RunAsync();

        Assert.Equal(reason, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Single(f.Model.Requests);
        Assert.Equal(0, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Contains(control, f.Context.ResolvedControls);
        IReadOnlyList<MultimodalMessage> history = await f.Kernel.ConversationStore.GetMessagesAsync(Fixture.ThreadId, 100);
        Assert.DoesNotContain(history, message => message.ToolCalls is { Count: > 0 });
        Assert.DoesNotContain(history, message => message.Role == MessageRole.Tool);
        await f.AssertSafeReturnedAsync(expectedModelCalls: 1);
    }

    [Fact]
    public async Task MissingContextProvider_FailsClosed_BeforeAnyModelOrTool()
    {
        await using Fixture f = await Fixture.CreateAsync("sources", registerContext: false);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.SourceUnavailable, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Empty(f.Model.Requests);
        Assert.Empty(await f.ToolStatesAsync());
        await f.AssertSafeReturnedAsync(expectedModelCalls: 0);
    }

    [Theory]
    [InlineData(AgentReasoningStrategyIds.ReAct)]
    [InlineData(AgentReasoningStrategyIds.ToolUseOnly)]
    public async Task ToolFreeGoal_CanReturnCandidate_ButCannotInventVerifiedSuccess(string strategy)
    {
        await using Fixture f = await Fixture.CreateAsync("sources", script: Script.ImmediateReturn, strategy: strategy);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.False(result.IsCompleted);
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Equal(0, f.Tool.Calls);
        await f.AssertSafeReturnedAsync(expectedModelCalls: 2);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task AssessmentAndSubsequentAction_ConsumeOriginalIterationSlots(int iterations, int assessments)
    {
        await using Fixture f = await Fixture.CreateAsync("numbers", iterations: iterations);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.BudgetExhausted, result.GoalContinuity!.StopReason);
        Assert.Equal(assessments, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(iterations, f.Model.Requests.Count);
        Assert.Equal(Enumerable.Range(0, iterations), f.Model.Requests.Select(r => r.Iteration));
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.ToolStatesAsync());
        await f.AssertSafeReturnedAsync(expectedModelCalls: iterations);
    }

    [Fact]
    public async Task AssessmentLimit_DoesNotOpenAnotherRunOrSilentlyIncreaseBudget()
    {
        await using Fixture f = await Fixture.CreateAsync("numbers", iterations: 10, maxAssessments: 1);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.AssessmentLimit, result.GoalContinuity!.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(5, f.Model.Requests.Count);
        Assert.Equal(2, f.Tool.Calls);
        await f.AssertSafeReturnedAsync(expectedModelCalls: 5);
    }

    [Fact]
    public async Task NoNewObservationAfterContinue_DoesNotRepeatAssessmentForever()
    {
        await using Fixture f = await Fixture.CreateAsync("numbers", script: Script.NoProgress, iterations: 10);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NoProgress, result.GoalContinuity!.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(4, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
        await f.AssertSafeReturnedAsync(expectedModelCalls: 4);
    }

    [Theory]
    [InlineData(Script.ForeignCitation)]
    [InlineData(Script.MalformedAssessment)]
    [InlineData(Script.AssessmentRequestsTool)]
    public async Task InvalidAssessment_CannotContinueOrDispatchAssessmentTools(Script script)
    {
        await using Fixture f = await Fixture.CreateAsync("sources", script: script);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.InvalidAssessment, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.ToolStatesAsync());
        await f.AssertSafeReturnedAsync(expectedModelCalls: 3);
    }

    [Fact]
    public async Task UnknownToolEffect_RemainsOriginalAuthority_WithoutAnotherAssessmentOrReplay()
    {
        await using Fixture f = await Fixture.CreateAsync("numbers", unknownTool: true);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.False(result.IsCompleted);
        Assert.DoesNotContain(f.Model.Requests, IsAssessment);
        Assert.InRange(f.Model.Requests.Count, 1, 2);
        Assert.Equal(1, f.Tool.Calls);
        ToolExecutionState effect = Assert.Single(await f.ToolStatesAsync());
        Assert.Equal(ToolExecutionLifecycleState.Terminal, effect.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
        AgentExecutionSnapshot snapshot = await f.SnapshotAsync();
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, snapshot.Record.LifecycleState);
        Assert.Equal(ExecutionExitClassification.UnsettledEffect, snapshot.AcceptedExitReceipt!.Classification);
        Assert.Null(snapshot.Terminalization);
        Assert.Empty(snapshot.Continuations);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task AssessmentProviderFailure_IsBounded_AndDoesNotInventToolEffectsOrRetryJob()
    {
        await using Fixture f = await Fixture.CreateAsync("sources", script: Script.AssessmentThrows);
        AgentRunResult result = await f.RunAsync();

        Assert.False(result.IsCompleted);
        Assert.NotNull(result.GoalContinuity);
        Assert.Equal(3, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
        ToolExecutionState effect = Assert.Single(await f.ToolStatesAsync());
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, effect.EffectKnowledge);
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        Assert.Equal(1, job.Attempt);
        Assert.Null(job.NextAttemptAtUtc);
        Assert.Null(job.LeaseUntilUtc);
        Assert.Empty((await f.SnapshotAsync()).Continuations);
        Assert.Null((await f.SnapshotAsync()).Terminalization);
    }

    private static bool IsAssessment(ModelCompletionRequest request) =>
        request.ResponseFormat?.Name == "goal_continuity_assessment_v1";

    public enum Script
    {
        TwoTools,
        ImmediateReturn,
        NoProgress,
        ForeignCitation,
        MalformedAssessment,
        AssessmentRequestsTool,
        AssessmentThrows
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("continuity-session", "continuity-agent");
        internal const string ThreadId = "continuity-thread";
        internal const string ExecutionId = "continuity-execution";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-continuity-managed-" + Guid.NewGuid().ToString("N"));
        public FileSystemAgentStore Store { get; private set; } = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public SourceContextProvider Context { get; private set; } = null!;
        public ScriptedProvider Model { get; private set; } = null!;
        public ExternalTools Tool { get; private set; } = null!;
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public string Goal { get; private set; } = null!;
        public MultimodalMessage OriginalMessage { get; private set; } = null!;
        public string? JobId { get; private set; }
        public string? StartFingerprint { get; private set; }

        public static async Task<Fixture> CreateAsync(string goalKind, bool enabled = true,
            GoalContinuityControl control = GoalContinuityControl.Continue, bool registerContext = true,
            Script script = Script.TwoTools, int iterations = 8, int maxAssessments = 2, bool unknownTool = false,
            string? strategy = null)
        {
            Fixture f = new();
            f.Store = new FileSystemAgentStore(f._root);
            f.Goal = goalKind == "numbers"
                ? "Add 2 and 3, then multiply the observed sum by 2 and report both observed values."
                : "Read source alpha and source beta, then compare both reported quantities and cite both sources.";
            f.OriginalMessage = MultimodalMessageFactory.Text(MessageRole.User, f.Goal);
            AgentProfile agent = AgentProfile.CreateBasic(Scope.AgentId, "Continuity agent", "Complete the stated goal within its constraints.",
                new(MaxToolIterations: iterations));
            string[] toolIds = goalKind == "numbers" ? ["arithmetic.add", "arithmetic.multiply"] : ["source.alpha", "source.beta"];
            f.Tool = new ExternalTools(unknownTool);
            f.Model = new ScriptedProvider(f.Store, toolIds, script);
            f.Context = new SourceContextProvider(f.Store);
            AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(f.Store)
                .WithModelClient(f.Model).WithToolExecutor(f.Tool)
                .WithToolCatalog(new StaticToolCatalog(toolIds.Select(id => new ToolDefinition(id, id, "Isolated external operation", ToolRiskLevel.Low)).ToArray()));
            if (registerContext) builder.WithGoalContinuityContextProvider(f.Context);
            f.Kernel = await builder.BuildAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "goal-anchor-v1", ThreadId))).Outcome);
            Dictionary<string, string> metadata = new() { [SourceContextProvider.ControlKey] = control.ToString() };
            if (strategy is not null) metadata[AgentReasoningStrategyMetadataKeys.StrategyId] = strategy;
            AgentRunRequest request = new(Scope.SessionId, f.OriginalMessage, ThreadId, metadata,
                new AgentRunOptions { GoalContinuity = enabled ? new(maxAssessments) : null });
            f.Start = new(Scope, ExecutionId, "continuity-start", 1, agent, request);
            return f;
        }

        public async Task<AgentRunResult> RunAsync()
        {
            AgentExecutionStartResult started = await Kernel.StartAgentExecutionAsync(Start);
            Assert.True(started.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
                started.Disposition + ": " + string.Join(",", started.Issues));
            JobId = started.Job!.JobId;
            StartFingerprint = (await SnapshotAsync()).Start!.Fingerprint;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Kernel.GetJobAsync(JobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed)
                    return Assert.IsType<AgentRunResult>(await Kernel.GetJobResultAsync(JobId, timeout.Token));
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task<AgentExecutionSnapshot> SnapshotAsync() =>
            Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));

        public Task<IReadOnlyList<ToolExecutionState>> ToolStatesAsync() =>
            ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));

        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() =>
            ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));

        public async Task AssertSafeReturnedAsync(int expectedModelCalls)
        {
            AgentExecutionSnapshot snapshot = await SnapshotAsync();
            Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
            Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
            Assert.Equal(ExecutionExitClassification.Returned, snapshot.AcceptedExitReceipt!.Classification);
            Assert.Single(snapshot.ExitReceipts);
            Assert.Empty(snapshot.Continuations);
            Assert.Null(snapshot.Terminalization);
            Assert.Null(snapshot.Abandon);
            Assert.Equal(StartFingerprint, snapshot.Start!.Fingerprint);
            Assert.Single(snapshot.References.RunIds);
            Assert.All(snapshot.Admission.Boundary!.WorkItems, item => Assert.Equal(ExecutionWorkOutcome.Settled, item.Outcome));
            Assert.Equal(expectedModelCalls, snapshot.Admission.Boundary.WorkItems.Count(item => item.Kind == ExecutionWorkKind.Model));
            Assert.All(Model.ObservedRunIds, id => Assert.Equal(snapshot.Admission.RunId, id));
            AgentRunJobDescriptor job = Assert.Single(await JobsAsync());
            Assert.Equal(AgentRunJobStatus.Failed, job.Status);
            Assert.Equal(1, job.Attempt);
            Assert.Null(job.LeaseUntilUtc);
            Assert.Null(job.NextAttemptAtUtc);
            Assert.NotNull(job.CompletedAtUtc);
            Assert.Empty(await Kernel.ApprovalStore.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        }

        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    /// <summary>Reads real persisted Start input. It supplies sources, never an assessment verdict.</summary>
    private sealed class SourceContextProvider(FileSystemAgentStore store) : IGoalContinuityContextProvider
    {
        internal const string ControlKey = "test.original-user-control";
        public GoalContinuityControl? LiveControl { get; set; }
        public ConcurrentQueue<GoalContinuityContextRequest> Requests { get; } = new();
        public ConcurrentQueue<string> ResolvedFingerprints { get; } = new();
        public ConcurrentQueue<GoalContinuityControl> ResolvedControls { get; } = new();

        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            AgentExecutionSnapshot? execution = await ((IAgentExecutionStore)store).GetAsync(
                request.Scope, request.AgentExecutionId, cancellationToken);
            if (execution?.Start is not { } start || execution.StartPayload?.Payload.RunRequest is not { } source ||
                start.RequestId != request.StartRequestId || execution.Record.PrimaryThreadId != request.ThreadId ||
                source.UserMessage.MessageId != request.OriginalGoalMessage.MessageId ||
                source.UserMessage.GetPrimaryText() != request.OriginalGoalMessage.GetPrimaryText()) return null;
            if (!Enum.TryParse(source.Metadata?.GetValueOrDefault(ControlKey), out GoalContinuityControl control)) return null;
            control = LiveControl ?? control;
            ResolvedControls.Enqueue(control);
            ResolvedFingerprints.Enqueue(start.Fingerprint);
            return new(execution.Record.AgentExecutionId, execution.Record.GoalAnchorRef,
                source.UserMessage.MessageId, start.Fingerprint, source.UserMessage.MessageId, start.Fingerprint,
                source.UserMessage.GetPrimaryText(), ["Use only authorized tools. Do not invent observed results."], control);
        }
    }

    /// <summary>A provider boundary double; the real assessor still parses and validates every response.</summary>
    private sealed class ScriptedProvider(FileSystemAgentStore store, string[] toolIds, Script script) : IModelClient
    {
        private int _actions;
        private int _assessments;
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ConcurrentQueue<string> ObservedRunIds { get; } = new();
        public Action? BeforeActionResponse { get; set; }

        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(await ((IAgentExecutionStore)store)
                .GetAsync(Fixture.Scope, Fixture.ExecutionId, cancellationToken));
            Assert.NotNull(AgentExecutionWorkContext.Current);
            Assert.NotNull(snapshot.Admission!.EntryReceipt);
            ObservedRunIds.Enqueue(snapshot.Admission.RunId);
            if (IsAssessment(request))
            {
                Assert.Empty(request.AvailableTools);
                int assessment = Interlocked.Increment(ref _assessments);
                if (script == Script.AssessmentThrows) throw new InvalidOperationException("Isolated provider assessment failure");
                if (script == Script.MalformedAssessment) return Text("not-json");
                if (script == Script.AssessmentRequestsTool)
                {
                    ToolCall forbidden = new("assessment-must-not-dispatch", toolIds[1], "{}");
                    return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [forbidden]), [forbidden]);
                }
                IReadOnlyList<ToolExecutionState> states = await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(
                    new(Fixture.Scope.SessionId, Fixture.ThreadId, Fixture.Scope.AgentId, snapshot.Admission.RunId), cancellationToken);
                string[] ids = script == Script.ForeignCitation ? ["other-execution:not-in-this-run"] :
                    states.Select(state => state.ExecutionId).Order(StringComparer.Ordinal).ToArray();
                string recommendation = script == Script.ImmediateReturn || assessment > 1 ? "return" : "continue";
                return Text(JsonSerializer.Serialize(new
                {
                    recommendation,
                    toolExecutionIds = ids,
                    nextStep = recommendation == "continue" ? "Obtain the remaining required observation using the authorized next operation." : "",
                    reasonCode = recommendation == "continue" ? "goal.remaining_observation" : "goal.candidate_return"
                }));
            }

            int action = Interlocked.Increment(ref _actions) - 1;
            BeforeActionResponse?.Invoke();
            if (script != Script.ImmediateReturn && (action == 0 || action == 2 && script == Script.TwoTools))
            {
                int ordinal = action == 0 ? 0 : 1;
                string arguments = "{}";
                if (toolIds[ordinal] == "arithmetic.add") arguments = "{\"left\":2,\"right\":3}";
                if (toolIds[ordinal] == "arithmetic.multiply")
                {
                    ToolExecutionState observed = Assert.Single(await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(
                        new(Fixture.Scope.SessionId, Fixture.ThreadId, Fixture.Scope.AgentId, snapshot.Admission.RunId,
                            ToolId: "arithmetic.add"), cancellationToken));
                    arguments = JsonSerializer.Serialize(new
                    {
                        left = double.Parse(observed.Result!.Output, CultureInfo.InvariantCulture),
                        right = 2
                    });
                }
                ToolCall call = new("action-" + action, toolIds[ordinal], arguments);
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
            }
            return Text("The model proposes returning its answer.");
        }

        private static ModelCompletionResponse Text(string value) =>
            new(MultimodalMessageFactory.Text(MessageRole.Assistant, value), []);
    }

    private sealed class ExternalTools(bool unknown) : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<string> Outputs { get; } = new();

        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            using JsonDocument arguments = JsonDocument.Parse(call.ArgumentsJson);
            string output = call.ToolId switch
            {
                "arithmetic.add" => (arguments.RootElement.GetProperty("left").GetDouble() +
                    arguments.RootElement.GetProperty("right").GetDouble()).ToString(CultureInfo.InvariantCulture),
                "arithmetic.multiply" => (arguments.RootElement.GetProperty("left").GetDouble() *
                    arguments.RootElement.GetProperty("right").GetDouble()).ToString(CultureInfo.InvariantCulture),
                "source.alpha" => "source-alpha: 17",
                "source.beta" => "source-beta: 23",
                _ => throw new InvalidOperationException("Unexpected external operation")
            };
            Outputs.Enqueue(output);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !unknown, output,
                Error: unknown ? "The external operation returned without a confirmed effect." : null));
        }
    }
}
