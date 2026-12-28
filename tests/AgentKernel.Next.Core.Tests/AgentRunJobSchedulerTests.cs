using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunJobSchedulerTests
{
    [Fact]
    public async Task RunOnceAsync_RecoversThenDispatchesDueJobs()
    {
        RecordingJobRunner runner = new();
        DefaultAgentRunJobScheduler scheduler = new(runner);

        AgentRunJobSchedulerTickResult result = await scheduler.RunOnceAsync(
            new AgentRunJobSchedulerOptions(
                RecoveryPolicy: new AgentRunJobRecoveryPolicy(
                    AgentRunJobRecoveryAction.Requeue,
                    Reason: "recover"),
                DispatchQuery: new AgentRunJobQuery(SessionId: "session-scheduler"),
                MaxDispatchCount: 7));

        Assert.Equal(new[] { "recover", "dispatch" }, runner.Calls);
        Assert.Single(result.RecoveredJobs);
        Assert.Single(result.DispatchedJobs);
        Assert.Equal(AgentRunJobRecoveryAction.Requeue, runner.LastRecoveryPolicy?.ExpiredRunningJobAction);
        Assert.Equal("recover", runner.LastRecoveryPolicy?.Reason);
        Assert.NotNull(runner.LastRecoveryPolicy?.NowUtc);
        Assert.Equal("session-scheduler", runner.LastDispatchRequest?.Query?.SessionId);
        Assert.Equal(7, runner.LastDispatchRequest?.MaxCount);
        Assert.Equal(result.RanAtUtc, runner.LastDispatchRequest?.NowUtc);
    }

    [Fact]
    public async Task RunOnceAsync_SkipsRecovery_WhenDisabled()
    {
        RecordingJobRunner runner = new();
        DefaultAgentRunJobScheduler scheduler = new(runner);

        AgentRunJobSchedulerTickResult result = await scheduler.RunOnceAsync(
            new AgentRunJobSchedulerOptions(RecoverBeforeDispatch: false));

        Assert.Equal(new[] { "dispatch" }, runner.Calls);
        Assert.Empty(result.RecoveredJobs);
        Assert.Single(result.DispatchedJobs);
        Assert.Null(runner.LastRecoveryPolicy);
    }

    [Fact]
    public async Task RunAsync_ReturnsCleanly_WhenCancellationIsRequested()
    {
        RecordingJobRunner runner = new();
        DefaultAgentRunJobScheduler scheduler = new(runner);
        using CancellationTokenSource cancellation = new(TimeSpan.FromMilliseconds(50));

        await scheduler.RunAsync(
            new AgentRunJobSchedulerOptions(
                PollInterval: TimeSpan.FromMilliseconds(5),
                RecoverBeforeDispatch: false),
            cancellation.Token);

        Assert.Contains("dispatch", runner.Calls);
    }

    [Fact]
    public async Task KernelScheduler_DispatchesQueuedPayload()
    {
        InMemoryAgentRunJobStore jobStore = new();
        AgentProfile agent = AgentProfile.CreateBasic("agent-scheduler", "Scheduler", "Test agent.");
        AgentRunJobDescriptor job = new(
            "job-scheduler",
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            agent.AgentId,
            "session-scheduler",
            "thread-scheduler",
            DateTimeOffset.UtcNow);
        AgentRunJobPayload payload = new(
            job.JobId,
            job.Kind,
            agent,
            RunRequest: new AgentRunRequest(
                job.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, "scheduled dispatch"),
                job.ThreadId));
        Assert.True(await jobStore.CreateAsync(job, payload));
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new SingleResponseModelClient("scheduled complete"))
            .WithToolExecutor(new NoOpToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .WithRunJobStore(jobStore)
            .BuildAsync();

        AgentRunJobSchedulerTickResult tick = await kernel.RunJobSchedulerOnceAsync(
            new AgentRunJobSchedulerOptions(MaxDispatchCount: 1));
        AgentRunJobDescriptor completed = await WaitForJobStatusAsync(
            jobStore,
            job.JobId,
            AgentRunJobStatus.Completed);
        AgentRunResult? result = await kernel.GetJobResultAsync(job.JobId);

        Assert.Single(tick.DispatchedJobs);
        Assert.Equal(job.JobId, tick.DispatchedJobs[0].JobId);
        Assert.Equal("thread-scheduler", completed.ThreadId);
        Assert.Equal("scheduled complete", result?.AssistantMessage?.GetPrimaryText());
    }

    private static async Task<AgentRunJobDescriptor> WaitForJobStatusAsync(
        IAgentRunJobStore jobStore,
        string jobId,
        AgentRunJobStatus expectedStatus)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            AgentRunJobDescriptor? job = await jobStore.GetAsync(jobId);
            if (job?.Status == expectedStatus)
            {
                return job;
            }

            await Task.Delay(25, timeout.Token);
        }

        AgentRunJobDescriptor? latest = await jobStore.GetAsync(jobId);
        throw new TimeoutException(
            $"Job '{jobId}' did not reach status '{expectedStatus}'. Latest status: '{latest?.Status}'.");
    }

    private static AgentRunJobDescriptor CreateJob(string jobId)
    {
        return new AgentRunJobDescriptor(
            jobId,
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            "agent-recording",
            "session-recording",
            "thread-recording",
            DateTimeOffset.UtcNow);
    }

    private sealed class RecordingJobRunner : IAgentRunJobRunner
    {
        private readonly List<string> _calls = new();

        public IReadOnlyList<string> Calls => _calls;

        public AgentRunJobRecoveryPolicy? LastRecoveryPolicy { get; private set; }

        public AgentRunJobDispatchRequest? LastDispatchRequest { get; private set; }

        public Task<IReadOnlyList<AgentRunJobDescriptor>> RecoverAsync(
            AgentRunJobRecoveryPolicy policy,
            CancellationToken cancellationToken = default)
        {
            _calls.Add("recover");
            LastRecoveryPolicy = policy;
            return Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>(new[] { CreateJob("job-recovered") });
        }

        public Task<IReadOnlyList<AgentRunJobDescriptor>> DispatchQueuedAsync(
            AgentRunJobDispatchRequest request,
            CancellationToken cancellationToken = default)
        {
            _calls.Add("dispatch");
            LastDispatchRequest = request;
            return Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>(new[] { CreateJob("job-dispatched") });
        }

        public Task<AgentRunJobDescriptor> SubmitRunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IAgentStreamSink? streamSink = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunJobDescriptor> SubmitResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IAgentStreamSink? streamSink = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunJobDescriptor?> GetJobAsync(
            string jobId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryJobsAsync(
            AgentRunJobQuery query,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunResult?> GetResultAsync(
            string jobId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunJobDescriptor> RequestCancelAsync(
            string jobId,
            string? reason = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunJobDescriptor> RequestSuspendAsync(
            string jobId,
            string? reason = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AgentRunJobDescriptor> HeartbeatAsync(
            AgentRunJobLeaseIdentity lease,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SingleResponseModelClient : IModelClient
    {
        private readonly string _text;

        public SingleResponseModelClient(string text)
        {
            _text = text;
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, _text),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class NoOpToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
