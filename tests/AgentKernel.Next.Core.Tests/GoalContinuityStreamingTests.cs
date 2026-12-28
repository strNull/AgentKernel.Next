using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityStreamingTests
{
    [Fact]
    public async Task Enabled_AssessmentUsesManagedStreaming_ButItsPayloadNeverReachesUserStreamOrHistory()
    {
        await using Fixture f = await Fixture.CreateAsync(enabled: true);
        AgentRunResult result = await f.RunAsync();

        Assert.False(result.IsCompleted);
        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(GoalContinuityRecommendation.ReturnCandidate, result.GoalContinuity.LastAssessment!.Recommendation);
        Assert.Equal(StreamingProvider.VisibleText, result.AssistantMessage!.GetPrimaryText());
        Assert.Equal(2, f.Provider.Requests.Count);
        Assert.Equal(new[] { 0, 1 }, f.Provider.Requests.Select(request => request.Iteration));
        Assert.Equal(0, f.Provider.NonStreamingCalls);

        ModelCompletionRequest assessment = Assert.Single(f.Provider.Requests, IsAssessment);
        Assert.Empty(assessment.AvailableTools);
        Assert.Equal(0, assessment.ResponseFormat!.MaxRepairAttempts);
        Assert.Contains(f.Provider.InternalEvents, value => value.Kind == AgentStreamEventKind.ModelToken);
        Assert.Contains(f.Provider.InternalEvents, value => value.Kind == AgentStreamEventKind.ModelMessageDelta);
        Assert.Contains(f.Provider.InternalEvents, value => value.Kind == AgentStreamEventKind.Diagnostic &&
            value.Metadata?[AgentStreamMetadataKeys.StreamDone] == "true");
        await f.AssertPrivateAssessmentNotPublishedAsync();
        await f.AssertManagedOutcomeAsync(expectedModelCalls: 2, AgentRunJobStatus.Failed);
    }

    [Fact]
    public async Task DefaultOff_PreservesActionStreaming_WithoutInvokingAssessmentOrNonStreamingFallback()
    {
        await using Fixture f = await Fixture.CreateAsync(enabled: false);
        AgentRunResult result = await f.RunAsync();

        Assert.True(result.IsCompleted);
        Assert.Null(result.GoalContinuity);
        Assert.Equal(StreamingProvider.VisibleText, result.AssistantMessage!.GetPrimaryText());
        Assert.Single(f.Provider.Requests);
        Assert.DoesNotContain(f.Provider.Requests, IsAssessment);
        Assert.Empty(f.Provider.InternalEvents);
        Assert.Equal(0, f.Provider.NonStreamingCalls);
        Assert.Equal(0, f.Context.Reads);
        await f.AssertPrivateAssessmentNotPublishedAsync();
        await f.AssertManagedOutcomeAsync(expectedModelCalls: 1, AgentRunJobStatus.Completed);
    }

    [Theory]
    [InlineData(AssessmentOutput.ForeignReference)]
    [InlineData(AssessmentOutput.Malformed)]
    public async Task InvalidAssessmentStream_IsHiddenAndStopsWithoutToolOrJobReplay(AssessmentOutput output)
    {
        await using Fixture f = await Fixture.CreateAsync(enabled: true, output);
        AgentRunResult result = await f.RunAsync();

        Assert.False(result.IsCompleted);
        Assert.Equal(GoalContinuityStopReason.InvalidAssessment, result.GoalContinuity!.StopReason);
        Assert.Null(result.GoalContinuity.LastAssessment);
        Assert.Equal(1, result.GoalContinuity.AssessmentsPerformed);
        Assert.Equal(2, f.Provider.Requests.Count);
        Assert.Equal(new[] { 0, 1 }, f.Provider.Requests.Select(request => request.Iteration));
        Assert.Equal(0, f.Provider.NonStreamingCalls);
        Assert.NotEmpty(f.Provider.InternalEvents);
        await f.AssertPrivateAssessmentNotPublishedAsync();
        await f.AssertManagedOutcomeAsync(expectedModelCalls: 2, AgentRunJobStatus.Failed);
    }

    private static bool IsAssessment(ModelCompletionRequest request) =>
        request.ResponseFormat?.Name == "goal_continuity_assessment_v1";

    public enum AssessmentOutput { Return, ForeignReference, Malformed }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("stream-continuity-session", "stream-continuity-agent");
        internal const string ThreadId = "stream-continuity-thread";
        internal const string ExecutionId = "stream-continuity-execution";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-continuity-streaming-" + Guid.NewGuid().ToString("N"));
        private FileSystemAgentStore _store = null!;
        private AgentKernel _kernel = null!;
        private DefaultAgentRunJobRunner _runner = null!;
        private AgentExecutionStartRequest _start = null!;
        private string _jobId = null!;
        public StreamingProvider Provider { get; private set; } = null!;
        public SourceProvider Context { get; private set; } = null!;
        public CollectingSink Sink { get; } = new();

        public static async Task<Fixture> CreateAsync(bool enabled, AssessmentOutput output = AssessmentOutput.Return)
        {
            Fixture f = new();
            f._store = new FileSystemAgentStore(f._root);
            f.Provider = new StreamingProvider(output);
            f.Context = new SourceProvider(f._store);
            StreamForwardingOrchestrator forwarding = new(f.Sink);
            f._runner = new DefaultAgentRunJobRunner(forwarding, f._store,
                runControlStore: f._store, orchestrationEventRecorder: f._store);
            f._kernel = await AgentKernelBuilder.Create()
                .WithRuntimeStore(f._store)
                .WithRunJobRunner(f._runner)
                .WithModelClient(f.Provider)
                .WithToolExecutor(new UnexpectedToolExecutor())
                .WithGoalContinuityContextProvider(f.Context)
                .BuildAsync();
            forwarding.Target = f._kernel.Orchestrator;
            AgentProfile agent = AgentProfile.CreateBasic(Scope.AgentId, "Streaming continuity",
                "Answer the stated objective without inventing facts.", new(MaxToolIterations: 2));
            SessionDescriptor session = await f._kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, agent);
            await f._kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f._kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "stream-goal-v1", ThreadId))).Outcome);
            AgentRunRequest request = new(Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "Compare the definitions of a sequence and a set in two concise sentences."),
                ThreadId, Options: new AgentRunOptions { GoalContinuity = enabled ? new() : null });
            f._start = new(Scope, ExecutionId, "stream-continuity-start", 1, agent, request);
            return f;
        }

        public async Task<AgentRunResult> RunAsync()
        {
            AgentExecutionStartResult started = await _kernel.StartAgentExecutionAsync(_start);
            Assert.True(started.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
                started.Disposition + ": " + string.Join(",", started.Issues));
            _jobId = started.Job!.JobId;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await _kernel.GetJobAsync(_jobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed)
                    return Assert.IsType<AgentRunResult>(await _kernel.GetJobResultAsync(_jobId, timeout.Token));
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task AssertPrivateAssessmentNotPublishedAsync()
        {
            AgentStreamEvent[] events = Sink.Events.ToArray();
            Assert.Contains(events, value => value.Kind == AgentStreamEventKind.ModelToken && value.Text == StreamingProvider.VisiblePart1);
            Assert.Contains(events, value => value.Kind == AgentStreamEventKind.ModelToken && value.Text == StreamingProvider.VisiblePart2);
            Assert.Contains(events, value => value.Kind == AgentStreamEventKind.ModelMessageDelta && value.Text == StreamingProvider.VisibleText);
            string published = JsonSerializer.Serialize(events);
            Assert.DoesNotContain("toolExecutionIds", published);
            Assert.DoesNotContain(StreamingProvider.PrivateReason, published);
            Assert.DoesNotContain(StreamingProvider.PrivateReference, published);
            Assert.DoesNotContain(events, value => value.EventId.StartsWith("assessment-", StringComparison.Ordinal));

            IReadOnlyList<MultimodalMessage> history = await _kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
            Assert.Equal(StreamingProvider.VisibleText, Assert.Single(history, message => message.Role == MessageRole.Assistant).GetPrimaryText());
            string raw = string.Join("\n", history.Select(message => message.GetPrimaryText()));
            Assert.DoesNotContain("toolExecutionIds", raw);
            Assert.DoesNotContain(StreamingProvider.PrivateReason, raw);
            Assert.DoesNotContain(StreamingProvider.PrivateReference, raw);
        }

        public async Task AssertManagedOutcomeAsync(int expectedModelCalls, AgentRunJobStatus expectedStatus)
        {
            AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(await _kernel.GetAgentExecutionAsync(Scope, ExecutionId));
            Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
            Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
            Assert.Equal(ExecutionExitClassification.Returned, snapshot.AcceptedExitReceipt!.Classification);
            Assert.Empty(snapshot.Continuations);
            Assert.Single(snapshot.ExitReceipts);
            Assert.Null(snapshot.Terminalization);
            Assert.Equal(expectedModelCalls, snapshot.Admission.Boundary!.WorkItems.Count(item => item.Kind == ExecutionWorkKind.Model));
            Assert.All(snapshot.Admission.Boundary.WorkItems, item => Assert.Equal(ExecutionWorkOutcome.Settled, item.Outcome));
            Assert.Equal(expectedModelCalls, Provider.ObservedRunIds.Count);
            Assert.All(Provider.ObservedRunIds, runId => Assert.Equal(snapshot.Admission.RunId, runId));
            Assert.All(Provider.ObservedJobIds, jobId => Assert.Equal(_jobId, jobId));
            AgentRunJobDescriptor job = Assert.Single(await ((IAgentRunJobStore)_store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            Assert.Equal(expectedStatus, job.Status);
            Assert.Equal(1, job.Attempt);
            Assert.Null(job.NextAttemptAtUtc);
            Assert.Null(job.LeaseUntilUtc);
            Assert.Empty(await ((IToolExecutionStateStore)_store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        }

        public async ValueTask DisposeAsync()
        {
            if (_runner is not null) await _runner.DisposeAsync();
            if (_kernel is not null) await _kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    /// <summary>Only supplies a real progress bridge; all orchestration is delegated unchanged.</summary>
    private sealed class StreamForwardingOrchestrator(CollectingSink sink) : IAgentOrchestrator
    {
        public IAgentOrchestrator Target { get; set; } = null!;

        public async Task<AgentRunResult> RunAsync(AgentProfile agent, AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default)
        {
            AgentStreamProgressBridge bridge = new(sink, cancellationToken);
            try { return await Target.RunAsync(agent, request, bridge, cancellationToken); }
            finally { await bridge.FlushAsync(); }
        }

        public async Task<AgentRunResult> ResumeApprovalAsync(AgentProfile agent, ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null, CancellationToken cancellationToken = default)
        {
            AgentStreamProgressBridge bridge = new(sink, cancellationToken);
            try { return await Target.ResumeApprovalAsync(agent, request, bridge, cancellationToken); }
            finally { await bridge.FlushAsync(); }
        }
    }

    private sealed class CollectingSink : IAgentStreamSink
    {
        public ConcurrentQueue<AgentStreamEvent> Events { get; } = new();
        public Task PublishAsync(AgentStreamEvent value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Events.Enqueue(value);
            return Task.CompletedTask;
        }
    }

    private sealed class SourceProvider(FileSystemAgentStore store) : IGoalContinuityContextProvider
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            AgentExecutionSnapshot? snapshot = await ((IAgentExecutionStore)store).GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (snapshot?.Start is not { } start || snapshot.StartPayload?.Payload.RunRequest is not { } original ||
                start.RequestId != request.StartRequestId || snapshot.Record.PrimaryThreadId != request.ThreadId ||
                original.UserMessage.MessageId != request.OriginalGoalMessage.MessageId) return null;
            GoalContinuityControlSource control = Assert.Single(request.ControlSources);
            Assert.Equal(start.RequestId, control.RequestId);
            Assert.Equal(original.UserMessage.GetPrimaryText(), control.UserMessage.GetPrimaryText());
            return new(request.AgentExecutionId, request.GoalAnchorRef, start.RequestId, start.Fingerprint,
                control.RequestId, start.Fingerprint, original.UserMessage.GetPrimaryText(),
                ["Use only the stated objective; do not infer verified success from model text."]);
        }
    }

    private sealed class StreamingProvider(AssessmentOutput output) : IStreamingModelClient, IModelClientCapabilityProvider
    {
        internal const string VisiblePart1 = "A sequence preserves order. ";
        internal const string VisiblePart2 = "A set groups distinct elements.";
        internal const string VisibleText = VisiblePart1 + VisiblePart2;
        internal const string PrivateReason = "private.assessor.stream_only";
        internal const string PrivateReference = "private-assessment-tool-execution-reference";
        private int _nonStreamingCalls;
        public int NonStreamingCalls => Volatile.Read(ref _nonStreamingCalls);
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ConcurrentQueue<AgentStreamEvent> InternalEvents { get; } = new();
        public ConcurrentQueue<string> ObservedRunIds { get; } = new();
        public ConcurrentQueue<string> ObservedJobIds { get; } = new();
        public ModelClientCapabilities Capabilities { get; } = new("isolated-stream-provider", "stream-only",
            SupportsStreaming: true, SupportsStructuredOutput: true, StructuredOutputFormat: ModelStructuredOutputFormat.ProviderNative);

        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _nonStreamingCalls);
            throw new InvalidOperationException("This provider supports the exercised path only through streaming.");
        }

        public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            AgentExecutionWorkContext context = Assert.IsType<AgentExecutionWorkContext>(AgentExecutionWorkContext.Current);
            ObservedRunIds.Enqueue(context.Fence.RunId);
            ObservedJobIds.Enqueue(AgentExecutionWorkContext.CurrentJobDelivery!.Lease.JobId);
            bool assessment = IsAssessment(request);
            string text = !assessment ? VisibleText : output == AssessmentOutput.Malformed
                ? "{\"toolExecutionIds\":[\"" + PrivateReference + "\"],\"reasonCode\":\"" + PrivateReason + "\""
                : JsonSerializer.Serialize(new
                {
                    recommendation = "return",
                    toolExecutionIds = output == AssessmentOutput.ForeignReference ? new[] { PrivateReference } : Array.Empty<string>(),
                    nextStep = "",
                    reasonCode = PrivateReason
                });
            string first = assessment ? text[..(text.Length / 2)] : VisiblePart1;
            string second = assessment ? text[(text.Length / 2)..] : VisiblePart2;
            AgentStreamEvent[] events =
            [
                Event(request, assessment, AgentStreamEventKind.ModelToken, first),
                Event(request, assessment, AgentStreamEventKind.ModelToken, second),
                Event(request, assessment, AgentStreamEventKind.ModelMessageDelta, text,
                    new Dictionary<string, string> { [AgentStreamMetadataKeys.DeltaType] = AgentStreamDeltaTypes.Content }),
                Event(request, assessment, AgentStreamEventKind.Diagnostic, text,
                    new Dictionary<string, string>
                    {
                        [AgentStreamMetadataKeys.StreamDone] = "true",
                        [AgentStreamMetadataKeys.FinishReason] = "stop"
                    })
            ];
            foreach (AgentStreamEvent value in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (assessment) InternalEvents.Enqueue(value);
                yield return value;
                await Task.Yield();
            }
        }

        private static AgentStreamEvent Event(ModelCompletionRequest request, bool assessment, AgentStreamEventKind kind,
            string text, IReadOnlyDictionary<string, string>? metadata = null) =>
            new((assessment ? "assessment-" : "action-") + Guid.NewGuid().ToString("N"), kind, DateTimeOffset.UtcNow,
                request.Session.SessionId, request.Thread.ThreadId, request.Agent.AgentId, text, Metadata: metadata);
    }

    private sealed class UnexpectedToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A tool-free comparison must not execute a tool.");
    }
}
