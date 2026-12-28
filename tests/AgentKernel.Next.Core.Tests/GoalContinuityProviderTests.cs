using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityProviderTests
{
    [Fact]
    public async Task DefaultProviderCapability_UsesTextWireAndStrictLocalAssessment_InSameManagedRun()
    {
        await using Fixture f = await Fixture.CreateAsync(CapabilityMode.Default, AssessmentReply.Valid);
        Assert.False(f.Provider.Capabilities.SupportsStructuredOutput);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(GoalContinuityRecommendation.ReturnCandidate, result.GoalContinuity.LastAssessment!.Recommendation);
        f.AssertAssessmentWire(nativeSchema: false);
        await f.AssertManagedOutcomeAsync(result);
    }

    [Fact]
    public async Task NativeProviderCapability_UsesJsonSchemaWire_WithoutChangingAdvisoryOutcome()
    {
        await using Fixture f = await Fixture.CreateAsync(CapabilityMode.NativeSchema, AssessmentReply.Valid);
        Assert.True(f.Provider.Capabilities.SupportsStructuredOutput);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        Assert.Equal(GoalContinuityRecommendation.ReturnCandidate, result.GoalContinuity.LastAssessment!.Recommendation);
        f.AssertAssessmentWire(nativeSchema: true);
        await f.AssertManagedOutcomeAsync(result);
    }

    [Fact]
    public async Task UnknownCapability_UsesTextEvenWhenUnderlyingHttpClientCanSupportNativeSchema()
    {
        await using Fixture f = await Fixture.CreateAsync(CapabilityMode.Hidden, AssessmentReply.Valid);
        Assert.True(f.Provider.Capabilities.SupportsStructuredOutput);
        Assert.False(f.ConfiguredModel is IModelClientCapabilityProvider);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        f.AssertAssessmentWire(nativeSchema: false);
        await f.AssertManagedOutcomeAsync(result);
    }

    [Theory]
    [InlineData(AssessmentReply.Malformed)]
    [InlineData(AssessmentReply.ForeignReference)]
    public async Task DefaultProviderCapability_InvalidAssessmentIsRejectedWithoutRepairOrReplay(AssessmentReply reply)
    {
        await using Fixture f = await Fixture.CreateAsync(CapabilityMode.Default, reply);
        AgentRunResult result = await f.RunAsync();

        Assert.Equal(GoalContinuityStopReason.InvalidAssessment, result.GoalContinuity!.StopReason);
        Assert.Null(result.GoalContinuity.LastAssessment);
        f.AssertAssessmentWire(nativeSchema: false);
        await f.AssertManagedOutcomeAsync(result);
    }

    public enum AssessmentReply { Valid, Malformed, ForeignReference }
    private enum CapabilityMode { Default, NativeSchema, Hidden }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly AgentExecutionScope Scope = new("http-continuity-session", "http-continuity-agent");
        private const string ExecutionId = "http-continuity-execution";
        private const string ThreadId = "http-continuity-thread";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-continuity-provider-" + Guid.NewGuid().ToString("N"));
        private FileSystemAgentStore _store = null!;
        private AgentKernel _kernel = null!;
        private HttpClient _http = null!;
        private ScriptedHttpTransport _transport = null!;
        private AgentExecutionStartRequest _start = null!;
        private string _jobId = null!;
        public OpenAiCompatibleModelClient Provider { get; private set; } = null!;
        public IModelClient ConfiguredModel { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(CapabilityMode capability, AssessmentReply reply)
        {
            Fixture f = new();
            f._store = new FileSystemAgentStore(f._root);
            f._transport = new ScriptedHttpTransport(reply);
            f._http = new HttpClient(f._transport);
            // Do not opt into structured output for the default case: this is the
            // production options default, not a model double's advertised capability.
            OpenAiCompatibleModelOptions options = new(new Uri("https://goal-continuity.invalid/v1/chat/completions"),
                "isolated-http-model", "unused-isolated-test-key");
            if (capability is not CapabilityMode.Default) options = options with { SupportsStructuredOutput = true };
            f.Provider = new OpenAiCompatibleModelClient(options, f._http);
            f.ConfiguredModel = capability == CapabilityMode.Hidden ? new CapabilityHidingClient(f.Provider) : f.Provider;
            f._kernel = await AgentKernelBuilder.Create().WithRuntimeStore(f._store)
                .WithModelClient(f.ConfiguredModel)
                .WithToolExecutor(new UnexpectedToolExecutor())
                .WithGoalContinuityContextProvider(new StoredGoalSource(f._store))
                .BuildAsync();
            AgentProfile agent = AgentProfile.CreateBasic(Scope.AgentId, "HTTP continuity",
                "Answer only the supplied conceptual question.", new(MaxToolIterations: 2));
            SessionDescriptor session = await f._kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, agent);
            await f._kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f._kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "http-goal-v1", ThreadId))).Outcome);
            AgentRunRequest request = new(Scope.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "State the difference between an ordered sequence and a set."),
                ThreadId, Options: new AgentRunOptions { GoalContinuity = new() });
            f._start = new(Scope, ExecutionId, "http-continuity-start", 1, agent, request);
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

        public void AssertAssessmentWire(bool nativeSchema)
        {
            string[] bodies = _transport.Bodies.ToArray();
            Assert.Equal(2, bodies.Length);
            using JsonDocument action = JsonDocument.Parse(bodies[0]);
            Assert.False(action.RootElement.TryGetProperty("response_format", out _));
            using JsonDocument assessment = JsonDocument.Parse(bodies[1]);
            JsonElement root = assessment.RootElement;
            if (nativeSchema)
            {
                JsonElement format = root.GetProperty("response_format");
                Assert.Equal("json_schema", format.GetProperty("type").GetString());
                JsonElement schema = format.GetProperty("json_schema");
                Assert.Equal("goal_continuity_assessment_v1", schema.GetProperty("name").GetString());
                Assert.True(schema.GetProperty("strict").GetBoolean());
                JsonElement contract = schema.GetProperty("schema");
                Assert.False(contract.GetProperty("additionalProperties").GetBoolean());
                Assert.Equal(4, contract.GetProperty("required").GetArrayLength());
            }
            else Assert.False(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("tools", out _));
            JsonElement messages = root.GetProperty("messages");
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Equal("system", messages[0].GetProperty("role").GetString());
            Assert.Equal("user", messages[1].GetProperty("role").GetString());
            string system = messages[0].GetProperty("content").GetString()!;
            Assert.Contains("Required response JSON schema:", system);
            foreach (string field in new[] { "recommendation", "toolExecutionIds", "nextStep", "reasonCode" })
                Assert.Contains("\"" + field + "\"", system);
            using JsonDocument data = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            Assert.Equal(_start.RunRequest.UserMessage.GetPrimaryText(), data.RootElement.GetProperty("goal").GetProperty("text").GetString());
            Assert.Equal(ScriptedHttpTransport.Candidate, data.RootElement.GetProperty("candidate").GetProperty("text").GetString());
            Assert.Equal(0, data.RootElement.GetProperty("observations").GetArrayLength());
        }

        public async Task AssertManagedOutcomeAsync(AgentRunResult result)
        {
            Assert.False(result.IsCompleted);
            Assert.Equal(ConversationThreadStatus.Active, result.Thread.Status);
            Assert.Equal(1, result.GoalContinuity!.AssessmentsPerformed);
            Assert.Equal(ScriptedHttpTransport.Candidate, result.AssistantMessage!.GetPrimaryText());
            AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(await _kernel.GetAgentExecutionAsync(Scope, ExecutionId));
            Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
            Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
            Assert.Equal(ExecutionExitClassification.Returned, snapshot.AcceptedExitReceipt!.Classification);
            Assert.Empty(snapshot.Continuations);
            Assert.Single(snapshot.ExitReceipts);
            Assert.Single(snapshot.References.RunIds);
            Assert.Null(snapshot.Terminalization);
            Assert.Equal(2, snapshot.Admission.Boundary!.WorkItems.Count(item => item.Kind == ExecutionWorkKind.Model));
            Assert.All(snapshot.Admission.Boundary.WorkItems, item => Assert.Equal(ExecutionWorkOutcome.Settled, item.Outcome));
            Assert.Equal(2, _transport.RunIds.Count);
            Assert.All(_transport.RunIds, value => Assert.Equal(snapshot.Admission.RunId, value));
            Assert.All(_transport.JobIds, value => Assert.Equal(_jobId, value));
            AgentRunJobDescriptor job = Assert.Single(await ((IAgentRunJobStore)_store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            Assert.Equal(AgentRunJobStatus.Failed, job.Status);
            Assert.Equal(1, job.Attempt);
            Assert.Null(job.LeaseUntilUtc);
            Assert.Null(job.NextAttemptAtUtc);
            Assert.Empty(await ((IToolExecutionStateStore)_store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            Assert.Empty(await _kernel.ApprovalStore.QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
            IReadOnlyList<MultimodalMessage> history = await _kernel.ConversationStore.GetMessagesAsync(ThreadId, 100);
            Assert.Equal(ScriptedHttpTransport.Candidate, Assert.Single(history, message => message.Role == MessageRole.Assistant).GetPrimaryText());
            Assert.DoesNotContain("toolExecutionIds", string.Join("\n", history.Select(message => message.GetPrimaryText())));
        }

        public async ValueTask DisposeAsync()
        {
            if (_kernel is not null) await _kernel.DisposeAsync();
            _http?.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    /// <summary>Test-only unknown-capability case; does not assert or invent any capability.</summary>
    private sealed class CapabilityHidingClient(IModelClient inner) : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(request, cancellationToken);
    }

    private sealed class StoredGoalSource(FileSystemAgentStore store) : IGoalContinuityContextProvider
    {
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default)
        {
            AgentExecutionSnapshot? snapshot = await ((IAgentExecutionStore)store).GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (snapshot?.Start is not { } start || snapshot.StartPayload?.Payload.RunRequest is not { } original ||
                start.RequestId != request.StartRequestId || snapshot.Record.PrimaryThreadId != request.ThreadId ||
                original.UserMessage.MessageId != request.OriginalGoalMessage.MessageId || request.ControlSources.Count != 1)
                return null;
            GoalContinuityControlSource control = request.ControlSources[0];
            if (control.RequestId != start.RequestId || control.UserMessage.MessageId != original.UserMessage.MessageId) return null;
            return new(request.AgentExecutionId, request.GoalAnchorRef, start.RequestId, start.Fingerprint,
                control.RequestId, start.Fingerprint, original.UserMessage.GetPrimaryText(),
                ["Use the original conceptual objective; model text is never proof of goal success."]);
        }
    }

    /// <summary>Only the HTTP transport is scripted; request projection and response parsing are production code.</summary>
    private sealed class ScriptedHttpTransport(AssessmentReply reply) : HttpMessageHandler
    {
        internal const string Candidate = "A sequence preserves order; a set groups distinct elements without ordering them.";
        private int _calls;
        public ConcurrentQueue<string> Bodies { get; } = new();
        public ConcurrentQueue<string> RunIds { get; } = new();
        public ConcurrentQueue<string> JobIds { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _calls);
            Assert.InRange(call, 1, 2);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("goal-continuity.invalid", request.RequestUri!.Host);
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            AgentExecutionWorkContext context = Assert.IsType<AgentExecutionWorkContext>(AgentExecutionWorkContext.Current);
            RunIds.Enqueue(context.Fence.RunId);
            JobIds.Enqueue(AgentExecutionWorkContext.CurrentJobDelivery!.Lease.JobId);
            string content = call == 1 ? Candidate : reply == AssessmentReply.Malformed ? "not valid assessment JSON" :
                JsonSerializer.Serialize(new
                {
                    recommendation = "return",
                    toolExecutionIds = reply == AssessmentReply.ForeignReference ? new[] { "unrelated-tool-execution" } : Array.Empty<string>(),
                    nextStep = "",
                    reasonCode = "http.assessment.return"
                });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } }
                }), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class UnexpectedToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This conceptual question must not execute tools.");
    }
}
