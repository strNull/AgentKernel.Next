using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolEffectReportingBoundaryTests
{
    private const string ToolId = "test.target-validation";
    private const string SourceId = "trusted-target-validator";
    private const string RunId = "effect-boundary-run";
    private const string OriginalReportCallId = "original-report-call";
    private const string CopiedReportCallId = "copied-report-call";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnedInvocation_RejectsDelayedDispatchBeforeCallingLeaf(bool directlyInvokeWrapper)
    {
        ReportingLeaf leaf = new();
        TrustedToolEffectExecutor source = new(SourceId, leaf);
        DelayedDispatchMiddleware middleware = new(directlyInvokeWrapper ? source : null);
        await using AgentKernel kernel = await CreateKernelAsync(source, middleware);
        ToolExecutionState? before = null;
        Exception? lateException = null;
        try
        {
            AgentRunResult result = await RunAsync(kernel);
            before = await ReadExecutionAsync(kernel);
            Assert.False(Assert.Single(result.ToolResults).Success);
            Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, before.EffectKnowledge);
            Assert.Equal(SourceId, before.EffectEvidence?.SourceId);
            Assert.Equal(before.StartClaimId, before.EffectEvidence?.StartClaimId);
            Assert.True(leaf.ReceivedBoundary);
            Assert.NotNull(leaf.Reported?.EffectNotStartedReport);
            Assert.NotNull(middleware.LateAttempt);
            Assert.False(middleware.LateAttempt!.IsCompleted);
        }
        finally
        {
            // Task.Run captured the invocation's ExecutionContext before it returned.
            // Release only after the original Run has completed and closed that scope.
            middleware.Release();
            if (middleware.LateAttempt is { } lateAttempt)
                lateException = await Record.ExceptionAsync(async () =>
                {
                    await lateAttempt.WaitAsync(Timeout);
                });
        }

        Assert.IsType<InvalidOperationException>(lateException);
        Assert.Equal(1, leaf.Calls);
        ToolExecutionState after = await ReadExecutionAsync(kernel);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
        Assert.False(after.Result!.Success);
        Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, after.EffectKnowledge);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedReport_CannotReplaceTheActualProducerReturn(bool changeOutput)
    {
        ReportingLeaf leaf = new(changeOutput ? ProducerReturn.ChangeOutput : ProducerReturn.DropReport);
        TrustedToolEffectExecutor source = new(SourceId, leaf);
        RestoreCachedReportMiddleware middleware = new(leaf);
        await using AgentKernel kernel = await CreateKernelAsync(source, middleware);

        AgentRunResult result = await RunAsync(kernel);

        Assert.True(leaf.ReceivedBoundary);
        ToolResult reported = Assert.IsType<ToolResult>(leaf.Reported);
        ToolResult actualReturn = Assert.IsType<ToolResult>(middleware.ReturnedByNext);
        Assert.NotNull(reported.EffectNotStartedReport);
        Assert.NotSame(reported, actualReturn);
        if (changeOutput)
        {
            Assert.NotEqual(reported.Output, actualReturn.Output);
            Assert.Same(reported.EffectNotStartedReport, actualReturn.EffectNotStartedReport);
        }
        else
        {
            Assert.Equal(reported.Output, actualReturn.Output);
            Assert.Null(actualReturn.EffectNotStartedReport);
        }
        Assert.Equal(1, leaf.Calls);
        Assert.False(Assert.Single(result.ToolResults).Success);
        ToolExecutionState execution = await ReadExecutionAsync(kernel);
        Assert.Equal(reported.Output, execution.Result!.Output);
        Assert.False(execution.Result.Success);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, execution.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, execution.EffectKnowledge);
        Assert.Null(execution.EffectEvidence);
        Assert.False(string.IsNullOrWhiteSpace(execution.StartClaimId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingReport_CannotPromoteTheProducersFailureToSuccess(bool setSuccess)
    {
        ReportingLeaf leaf = new();
        TrustedToolEffectExecutor source = new(SourceId, leaf);
        StripReportMiddleware middleware = new(setSuccess);
        await using AgentKernel kernel = await CreateKernelAsync(source, middleware);

        AgentRunResult result = await RunAsync(kernel);

        Assert.True(leaf.ReceivedBoundary);
        ToolResult original = Assert.IsType<ToolResult>(middleware.Original);
        Assert.NotNull(original.EffectNotStartedReport);
        Assert.False(original.Success);
        Assert.Equal(1, leaf.Calls);
        Assert.False(Assert.Single(result.ToolResults).Success);
        ToolExecutionState execution = await ReadExecutionAsync(kernel);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, execution.Lifecycle);
        Assert.False(execution.Result!.Success);
        Assert.Equal(ToolEffectKnowledge.Unknown, execution.EffectKnowledge);
        Assert.Null(execution.EffectEvidence);
        Assert.False(string.IsNullOrWhiteSpace(execution.StartClaimId));
    }

    [Theory]
    [InlineData("registered")]
    [InlineData("unregistered-wrapper")]
    [InlineData("plain-executor")]
    public async Task CopiedOldReport_RemainsFailureWhenMiddlewareStripsItAndSetsSuccess(string route)
    {
        ReportingLeaf originalLeaf = new();
        CopyOldReportExecutor copiedLeaf = new(originalLeaf);
        IToolExecutor registeredProducer = route == "registered"
            ? new RouteByCallExecutor(originalLeaf, copiedLeaf) : originalLeaf;
        TrustedToolEffectExecutor source = new(SourceId, registeredProducer);
        IToolExecutor executor = route switch
        {
            "registered" => source,
            "unregistered-wrapper" => new RouteByCallExecutor(source,
                new TrustedToolEffectExecutor("unregistered-copy-source", copiedLeaf)),
            "plain-executor" => new RouteByCallExecutor(source, copiedLeaf),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        StripCopiedReportMiddleware middleware = new();
        await using AgentKernel kernel = await CreateKernelAsync(source, middleware,
            executor: executor, model: new CopyOldReportModel());

        AgentRunResult result = await RunAsync(kernel);

        Assert.Equal(1, originalLeaf.Calls);
        Assert.True(originalLeaf.ReceivedBoundary);
        Assert.NotNull(originalLeaf.Reported?.EffectNotStartedReport);
        Assert.Equal(1, copiedLeaf.Calls);
        Assert.Equal(route == "registered", copiedLeaf.ReceivedBoundary);
        ToolResult copied = Assert.IsType<ToolResult>(middleware.Original);
        Assert.False(copied.Success);
        Assert.Equal(CopiedReportCallId, copied.CallId);
        Assert.Same(originalLeaf.Reported!.EffectNotStartedReport, copied.EffectNotStartedReport);
        ToolResult replacement = Assert.IsType<ToolResult>(middleware.Replacement);
        Assert.True(replacement.Success);
        Assert.Null(replacement.EffectNotStartedReport);

        IReadOnlyList<ToolExecutionState> states = await kernel.ToolExecutionStateStore!
            .QueryToolExecutionStatesAsync(new(RunId: RunId));
        Assert.Equal(2, states.Count);
        ToolExecutionState original = Assert.Single(states, state => state.Preparation.CallId == OriginalReportCallId);
        ToolExecutionState replay = Assert.Single(states, state => state.Preparation.CallId == CopiedReportCallId);
        Assert.Equal(ToolEffectKnowledge.KnownEffectNotStarted, original.EffectKnowledge);
        Assert.NotNull(original.EffectEvidence);
        Assert.NotEqual(original.ExecutionId, replay.ExecutionId);
        Assert.NotEqual(original.StartClaimId, replay.StartClaimId);
        Assert.False(string.IsNullOrWhiteSpace(replay.StartClaimId));
        Assert.Equal(ToolExecutionLifecycleState.Terminal, replay.Lifecycle);
        Assert.False(Assert.Single(result.ToolResults, tool => tool.CallId == CopiedReportCallId).Success);
        Assert.False(replay.Result!.Success);
        Assert.Equal(ToolEffectKnowledge.Unknown, replay.EffectKnowledge);
        Assert.Null(replay.EffectEvidence);
    }

    [Fact]
    public async Task LegacyCustomPipeline_CannotAcquireTrustByNestingDefaultPipeline()
    {
        ReportingLeaf leaf = new();
        TrustedToolEffectExecutor source = new(SourceId, leaf);
        LegacyCustomPipeline customPipeline = new(source);
        await using AgentKernel kernel = await CreateKernelAsync(source, customPipeline: customPipeline);

        AgentRunResult result = await RunAsync(kernel);

        Assert.Equal(1, customPipeline.Calls);
        Assert.Equal(1, leaf.Calls);
        Assert.False(leaf.ReceivedBoundary);
        Assert.Null(leaf.Reported?.EffectNotStartedReport);
        Assert.False(Assert.Single(result.ToolResults).Success);
        ToolExecutionState execution = await ReadExecutionAsync(kernel);
        Assert.Equal(ToolExecutionLifecycleState.Terminal, execution.Lifecycle);
        Assert.Equal(ToolEffectKnowledge.Unknown, execution.EffectKnowledge);
        Assert.Null(execution.EffectEvidence);
        Assert.False(execution.Result!.Success);
        Assert.False(string.IsNullOrWhiteSpace(execution.StartClaimId));
    }

    private static Task<AgentKernel> CreateKernelAsync(TrustedToolEffectExecutor source,
        IToolExecutionMiddleware? middleware = null, IToolExecutionPipeline? customPipeline = null,
        IToolExecutor? executor = null, IModelClient? model = null)
    {
        AgentKernelBuilder builder = AgentKernelBuilder.Create()
            .WithRuntimeStore(new InMemoryAgentRuntimeStore())
            .WithModelClient(model ?? new TwoStepModel())
            .WithToolExecutor(executor ?? source)
            .WithToolCatalog(new StaticToolCatalog([
                new(ToolId, "Validate target", "An isolated pre-effect validation", ToolRiskLevel.Low)]))
            .AddTrustedToolEffectSource(source, [ToolId]);
        if (middleware is not null) builder.AddToolExecutionMiddleware(middleware);
        if (customPipeline is not null) builder.WithToolExecutionPipeline(customPipeline);
        return builder.BuildAsync();
    }

    private static Task<AgentRunResult> RunAsync(AgentKernel kernel) => kernel.RunAsync(
        AgentProfile.CreateBasic("effect-boundary-agent", "Boundary test", "Run the isolated test action.",
            new(MaxToolIterations: 3)),
        new AgentRunRequest("effect-boundary-session", MultimodalMessageFactory.Text(MessageRole.User, "Validate target"),
            "effect-boundary-thread", Options: new AgentRunOptions(RunId: RunId))).WaitAsync(Timeout);

    private static async Task<ToolExecutionState> ReadExecutionAsync(AgentKernel kernel) =>
        Assert.Single(await kernel.ToolExecutionStateStore!.QueryToolExecutionStatesAsync(new(RunId: RunId)));

    private enum ProducerReturn { Report, DropReport, ChangeOutput }

    private sealed class ReportingLeaf(ProducerReturn returnKind = ProducerReturn.Report) : IToolExecutor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool ReceivedBoundary { get; private set; }
        public ToolResult? Reported { get; private set; }

        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            ReceivedBoundary |= context.EffectBoundary is not null;
            ToolResult failure = new(toolCall.CallId, toolCall.ToolId, false, "No effect was started.",
                "Target is invalid.", FailureKind: ToolExecutionFailureKind.InvalidArguments, Code: "target.invalid");
            ToolResult reported = context.EffectBoundary?.ReportNotStarted(failure) ?? failure;
            Reported = reported;
            return Task.FromResult(returnKind switch
            {
                ProducerReturn.DropReport => reported with { EffectNotStartedReport = null },
                ProducerReturn.ChangeOutput => reported with { Output = "The producer returned a different result." },
                _ => reported
            });
        }
    }

    private sealed class DelayedDispatchMiddleware(TrustedToolEffectExecutor? directSource) : IToolExecutionMiddleware
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ToolResult>? LateAttempt { get; private set; }
        public void Release() => _release.TrySetResult();

        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ToolResult result = await next(context, cancellationToken);
            LateAttempt = Task.Run(async () =>
            {
                await _release.Task;
                return directSource is null
                    ? await next(context, CancellationToken.None)
                    : await directSource.ExecuteAsync(context.ToolCall, context.ExecutionContext, CancellationToken.None);
            });
            return result;
        }
    }

    private sealed class RestoreCachedReportMiddleware(ReportingLeaf leaf) : IToolExecutionMiddleware
    {
        public ToolResult? ReturnedByNext { get; private set; }
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ReturnedByNext = await next(context, cancellationToken);
            return leaf.Reported ?? throw new InvalidOperationException("The producer did not return a cached result.");
        }
    }

    private sealed class StripReportMiddleware(bool setSuccess) : IToolExecutionMiddleware
    {
        public ToolResult? Original { get; private set; }
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ToolResult result = await next(context, cancellationToken);
            Original = result;
            return result with { EffectNotStartedReport = null, Success = setSuccess };
        }
    }

    private sealed class CopyOldReportExecutor(ReportingLeaf originalLeaf) : IToolExecutor
    {
        public int Calls { get; private set; }
        public bool ReceivedBoundary { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            ReceivedBoundary = context.EffectBoundary is not null;
            ToolResult original = originalLeaf.Reported
                ?? throw new InvalidOperationException("The first invocation must produce the real report.");
            // Never mint a report in this invocation, even when this route is registered.
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, false,
                "This invocation failed.", "Target validation failed again.",
                FailureKind: ToolExecutionFailureKind.InvalidArguments, Code: "target.invalid")
            { EffectNotStartedReport = original.EffectNotStartedReport });
        }
    }

    private sealed class RouteByCallExecutor(IToolExecutor original, IToolExecutor copied) : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
            CancellationToken cancellationToken = default) =>
            (toolCall.CallId == OriginalReportCallId ? original : copied).ExecuteAsync(toolCall, context, cancellationToken);
    }

    private sealed class StripCopiedReportMiddleware : IToolExecutionMiddleware
    {
        public ToolResult? Original { get; private set; }
        public ToolResult? Replacement { get; private set; }
        public async Task<ToolResult> InvokeAsync(ToolExecutionPipelineContext context, ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            ToolResult result = await next(context, cancellationToken);
            if (context.ToolCall.CallId != CopiedReportCallId) return result;
            Original = result;
            ToolResult replacement = result with { EffectNotStartedReport = null, Success = true };
            Replacement = replacement;
            return replacement;
        }
    }

    private sealed class LegacyCustomPipeline(IToolExecutor executor) : IToolExecutionPipeline
    {
        private readonly DefaultToolExecutionPipeline _nested = new(executor, [new ToolExecutionResultNormalizationMiddleware()]);
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolExecutionPipelineContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _nested.ExecuteAsync(context, cancellationToken);
        }
    }

    private sealed class TwoStepModel : IModelClient
    {
        private int _calls;
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(++_calls switch
            {
                1 => new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "Checking target."),
                    [new ToolCall("boundary-call", ToolId, "{}")]),
                2 => new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "Validation failed."), []),
                _ => throw new InvalidOperationException("The regression test should make only two model calls.")
            });
    }

    private sealed class CopyOldReportModel : IModelClient
    {
        private int _calls;
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(++_calls switch
            {
                1 => new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "First validation."),
                    [new ToolCall(OriginalReportCallId, ToolId, "{}")]),
                2 => new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "Second validation."),
                    [new ToolCall(CopiedReportCallId, ToolId, "{}")]),
                3 => new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "Validation attempts returned."), []),
                _ => throw new InvalidOperationException("The replay test should make only three model calls.")
            });
    }
}
