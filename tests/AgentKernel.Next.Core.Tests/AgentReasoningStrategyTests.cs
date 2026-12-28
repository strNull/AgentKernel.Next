using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentReasoningStrategyTests
{
    [Fact]
    public async Task RunAsync_UsesConfiguredReasoningStrategy()
    {
        CountingModelClient modelClient = new();
        ShortCircuitReasoningStrategy strategy = new("test.short-circuit", "handled by strategy");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .WithReasoningStrategy(strategy)
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-strategy", "Strategy", "Test agent."),
            new AgentRunRequest(
                "session-strategy",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        Assert.True(result.IsCompleted);
        Assert.Equal("handled by strategy", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(1, strategy.CallCount);
        Assert.Equal("agent-strategy", strategy.LastContext?.Agent.AgentId);
        Assert.Equal(0, modelClient.CallCount);
    }

    [Fact]
    public async Task RunAsync_SelectsRegisteredReasoningStrategyFromAgentMetadata()
    {
        CountingModelClient modelClient = new();
        ShortCircuitReasoningStrategy strategy = new("test.metadata", "handled by metadata strategy");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .AddReasoningStrategy(strategy)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-strategy-metadata",
            "Strategy Metadata",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = strategy.StrategyId
            });

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-strategy-metadata",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        Assert.True(result.IsCompleted);
        Assert.Equal("handled by metadata strategy", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(1, strategy.CallCount);
        Assert.Equal(0, modelClient.CallCount);
    }

    [Fact]
    public async Task RunAsync_RequestMetadataOverridesAgentReasoningStrategy()
    {
        CountingModelClient modelClient = new();
        ShortCircuitReasoningStrategy agentStrategy = new("test.agent", "handled by agent strategy");
        ShortCircuitReasoningStrategy requestStrategy = new("test.request", "handled by request strategy");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .AddReasoningStrategy(agentStrategy)
            .AddReasoningStrategy(requestStrategy)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-strategy-override",
            "Strategy Override",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = agentStrategy.StrategyId
            });

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-strategy-override",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                Metadata: new Dictionary<string, string>
                {
                    [AgentReasoningStrategyMetadataKeys.StrategyId] = requestStrategy.StrategyId
                }));

        Assert.True(result.IsCompleted);
        Assert.Equal("handled by request strategy", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(0, agentStrategy.CallCount);
        Assert.Equal(1, requestStrategy.CallCount);
        Assert.Equal(0, modelClient.CallCount);
    }

    [Fact]
    public async Task ToolUseOnlyStrategy_FailsWhenModelCompletesWithoutToolUse()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "plain response"),
                Array.Empty<ToolCall>())
        });
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .AddCapabilityPack(CreateToolUsePack())
            .BuildAsync();
        AgentProfile agent = CreateToolUseOnlyAgent("agent-tool-use-required");

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-tool-use-required",
                MultimodalMessageFactory.Text(MessageRole.User, "do something")));

        Assert.False(result.IsCompleted);
        Assert.Equal(ConversationThreadStatus.Failed, result.Thread.Status);
        Assert.Equal(WorkflowCheckpointKind.Failed, result.Checkpoint?.Kind);
        Assert.Equal(AgentKernelErrorCodes.ToolUseRequired, result.Checkpoint?.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode]);
        Assert.Equal(AgentReasoningStrategyIds.ToolUseOnly, result.Checkpoint?.Metadata?[AgentReasoningStrategyMetadataKeys.StrategyId]);
        Assert.Empty(result.ToolResults);
        Assert.Equal(1, modelClient.CallCount);
    }

    [Fact]
    public async Task ToolUseOnlyStrategy_CompletesAfterAtLeastOneToolUse()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "planning"),
                new[]
                {
                    new ToolCall("call-tool-use-only", "strategy.tool", "{}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                Array.Empty<ToolCall>())
        });
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .AddCapabilityPack(CreateToolUsePack())
            .BuildAsync();
        AgentProfile agent = CreateToolUseOnlyAgent("agent-tool-use-success");

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-tool-use-success",
                MultimodalMessageFactory.Text(MessageRole.User, "do something")));

        Assert.True(result.IsCompleted);
        Assert.Equal("done", result.AssistantMessage?.GetPrimaryText());
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.Equal("strategy.tool", toolResult.ToolId);
        Assert.Equal(2, modelClient.CallCount);
    }

    [Fact]
    public async Task PlanAndExecuteStrategy_CompletesThroughDefaultLoopAndStoresPlanMetadata()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "planned answer"),
                Array.Empty<ToolCall>())
        });
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-plan-execute",
            "Plan Execute",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
            });

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-plan-execute",
                MultimodalMessageFactory.Text(MessageRole.User, "make a plan")));

        Assert.True(result.IsCompleted);
        Assert.Equal("planned answer", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(WorkflowCheckpointKind.Completed, result.Checkpoint?.Kind);
        Assert.Equal(AgentReasoningStrategyIds.PlanAndExecute, result.Checkpoint?.Metadata?[AgentReasoningStrategyMetadataKeys.StrategyId]);
        Assert.Equal(AgentReasoningStrategyIds.PlanAndExecute, result.Checkpoint?.Metadata?[AgentPlanMetadataKeys.StrategyId]);
        string planId = Assert.IsType<string>(result.Checkpoint?.Metadata?[AgentPlanMetadataKeys.PlanId]);
        Assert.False(string.IsNullOrWhiteSpace(planId));
        AgentPlan? plan = await kernel.GetPlanAsync(planId);
        Assert.NotNull(plan);
        Assert.Equal(result.Thread.ThreadId, plan.ThreadId);
        AgentPlanStep planStep = Assert.Single(plan.Steps);
        Assert.Equal(AgentPlanStepStatus.Completed, planStep.Status);
        PlanCheckpoint? planCheckpoint = await kernel.GetLatestPlanCheckpointAsync(planId);
        Assert.NotNull(planCheckpoint);
        Assert.Equal(AgentPlanStatus.Completed, planCheckpoint.Status);
        AgentRunSnapshot snapshot = await kernel.GetSnapshotAsync(new AgentRunSnapshotRequest(result.Thread.ThreadId));
        Assert.Equal(planId, snapshot.LatestPlan?.PlanId);
        Assert.Equal(AgentPlanStatus.Completed, snapshot.LatestPlanCheckpoint?.Status);
        AgentRunTimeline timeline = await kernel.GetTimelineAsync(new AgentRunTimelineRequest(result.Thread.ThreadId));
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.Plan &&
            item.SourceId == planId);
        Assert.Contains(timeline.Items, item =>
            item.Kind == AgentRunTimelineItemKind.PlanCheckpoint &&
            item.Metadata?[AgentPlanMetadataKeys.PlanId] == planId &&
            item.Metadata?[AgentPlanMetadataKeys.PlanStatus] == AgentPlanStatus.Completed.ToString());
        AgentPlan queriedPlan = Assert.Single(await kernel.QueryPlansAsync(new AgentPlanQuery(
            SessionId: "session-plan-execute",
            ThreadId: result.Thread.ThreadId,
            AgentId: agent.AgentId)));
        Assert.Equal(planId, queriedPlan.PlanId);
        Assert.Equal(1, modelClient.CallCount);
    }

    [Fact]
    public void AgentPlan_CreateSingleStep_CreatesGenericPlanSkeleton()
    {
        AgentPlan plan = AgentPlan.CreateSingleStep("thread-plan", "agent-plan", "analyze issue");

        Assert.Equal("thread-plan", plan.ThreadId);
        Assert.Equal("agent-plan", plan.AgentId);
        Assert.Equal("analyze issue", plan.Goal);
        AgentPlanStep step = Assert.Single(plan.Steps);
        Assert.Equal("analyze issue", step.Title);
        Assert.Equal(AgentPlanStepStatus.Pending, step.Status);
    }

    [Fact]
    public async Task PlanAndExecuteStrategy_ResumeApprovalKeepsExistingPlan()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "needs approval"),
                new[]
                {
                    new ToolCall("call-plan-approval", "strategy.risky", "{}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "approved done"),
                Array.Empty<ToolCall>())
        });
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolCatalog(new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "strategy.risky",
                    "Risky",
                    "Requires approval.",
                    ToolRiskLevel.High,
                    RequiresConfirmation: true)
            }))
            .AddToolExecutor("strategy.risky", new NoopToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-plan-approval",
            "Plan Approval",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
            });

        AgentRunResult first = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-plan-approval",
                MultimodalMessageFactory.Text(MessageRole.User, "run risky"),
                "thread-plan-approval"));

        Assert.False(first.IsCompleted);
        string planId = Assert.IsType<string>(first.Checkpoint?.Metadata?[AgentPlanMetadataKeys.PlanId]);
        AgentPlan? waitingPlan = await kernel.GetPlanAsync(planId);
        Assert.Equal(AgentPlanStepStatus.Running, Assert.Single(waitingPlan!.Steps).Status);
        PlanCheckpoint? approvalPlanCheckpoint = await kernel.GetLatestPlanCheckpointAsync(planId);
        Assert.Equal(AgentPlanStatus.WaitingForApproval, approvalPlanCheckpoint?.Status);

        AgentRunResult resumed = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                first.Session.SessionId,
                first.Thread.ThreadId,
                first.PendingApproval!.ApprovalId,
                ApprovalDecisionKind.Approved,
                UserMessage: MultimodalMessageFactory.Text(MessageRole.User, "approved")));

        Assert.True(resumed.IsCompleted);
        Assert.Equal(planId, resumed.Checkpoint?.Metadata?[AgentPlanMetadataKeys.PlanId]);
        AgentPlan plan = Assert.Single(await kernel.QueryPlansAsync(new AgentPlanQuery(
            SessionId: first.Session.SessionId,
            ThreadId: first.Thread.ThreadId,
            AgentId: agent.AgentId)));
        Assert.Equal(planId, plan.PlanId);
        Assert.Equal(AgentPlanStepStatus.Completed, Assert.Single(plan.Steps).Status);
        PlanCheckpoint? completedPlanCheckpoint = await kernel.GetLatestPlanCheckpointAsync(planId);
        Assert.Equal(AgentPlanStatus.Completed, completedPlanCheckpoint?.Status);
    }

    [Fact]
    public async Task PlanAndExecuteStrategy_UsesConfiguredPlanGeneratorAndExecutor()
    {
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "custom plan done"),
                Array.Empty<ToolCall>())
        });
        CapturingPlanGenerator generator = new("custom generated goal");
        CapturingPlanExecutor executor = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoopToolExecutor())
            .WithPlanGenerator(generator)
            .WithPlanExecutor(executor)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-custom-plan",
            "Custom Plan",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.PlanAndExecute
            });

        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-custom-plan",
                MultimodalMessageFactory.Text(MessageRole.User, "use custom planner")));

        Assert.True(result.IsCompleted);
        Assert.Equal(1, generator.CallCount);
        Assert.Equal(1, executor.CallCount);
        Assert.Equal("agent-custom-plan", generator.LastRequest?.Agent.AgentId);
        Assert.Equal("custom generated goal", executor.LastRequest?.Plan.Goal);
        Assert.Equal("true", result.Checkpoint?.Metadata?["test.planExecutor"]);
        string planId = Assert.IsType<string>(result.Checkpoint?.Metadata?[AgentPlanMetadataKeys.PlanId]);
        AgentPlan? storedPlan = await kernel.GetPlanAsync(planId);
        Assert.Equal("custom generated goal", storedPlan?.Goal);
    }

    private static AgentProfile CreateToolUseOnlyAgent(string agentId)
    {
        return AgentProfile.CreateBasic(
            agentId,
            "Tool Use Only",
            "Test agent.",
            metadata: new Dictionary<string, string>
            {
                [AgentReasoningStrategyMetadataKeys.StrategyId] = AgentReasoningStrategyIds.ToolUseOnly
            });
    }

    private static CapabilityPackDefinition CreateToolUsePack()
    {
        return new CapabilityPackDefinition(
            "strategy",
            "Strategy pack",
            "Test strategy pack.",
            new[]
            {
                new CapabilityDefinition(
                    "strategy.capability",
                    "Strategy capability",
                    "Test capability.",
                    ToolRiskLevel.Low)
            },
            new[]
            {
                new ToolDefinition(
                    "strategy.tool",
                    "Strategy tool",
                    "Test tool.",
                    ToolRiskLevel.Low,
                    CapabilityId: "strategy.capability")
            });
    }

    private sealed class ShortCircuitReasoningStrategy : IAgentReasoningStrategy
    {
        private readonly string _strategyId;
        private readonly string _text;

        public ShortCircuitReasoningStrategy(string strategyId, string text)
        {
            _strategyId = strategyId;
            _text = text;
        }

        public int CallCount { get; private set; }

        public AgentReasoningStrategyContext? LastContext { get; private set; }

        public string StrategyId => _strategyId;

        public Task<AgentRunResult> ExecuteAsync(
            AgentReasoningStrategyContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastContext = context;

            ConversationThread completedThread = context.Thread with
            {
                Status = ConversationThreadStatus.Completed
            };
            MultimodalMessage assistant = MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                _text,
                context.Agent.DisplayName);

            return Task.FromResult(new AgentRunResult(
                context.Session,
                completedThread,
                assistant,
                context.ToolResults,
                null,
                context.IncomingCheckpoint,
                true));
        }
    }

    private sealed class CountingModelClient : IModelClient
    {
        public int CallCount { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "model response"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public int CallCount { get; private set; }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class NoopToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                string.Empty));
        }
    }

    private sealed class CapturingPlanGenerator : IAgentPlanGenerator
    {
        private readonly string _goal;

        public CapturingPlanGenerator(string goal)
        {
            _goal = goal;
        }

        public int CallCount { get; private set; }

        public AgentPlanGenerationRequest? LastRequest { get; private set; }

        public Task<AgentPlan> GeneratePlanAsync(
            AgentPlanGenerationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastRequest = request;
            return Task.FromResult(AgentPlan.CreateSingleStep(
                request.Thread.ThreadId,
                request.Agent.AgentId,
                _goal));
        }
    }

    private sealed class CapturingPlanExecutor : IAgentPlanExecutor
    {
        public int CallCount { get; private set; }

        public AgentPlanExecutionRequest? LastRequest { get; private set; }

        public Task<AgentRunResult> ExecutePlanAsync(
            AgentPlanExecutionRequest request,
            AgentPlanExecutionDelegate executeAsync,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastRequest = request;
            Dictionary<string, string> metadata = request.Metadata is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(request.Metadata, StringComparer.OrdinalIgnoreCase);
            metadata["test.planExecutor"] = "true";
            return executeAsync(request.Plan, metadata, cancellationToken);
        }
    }
}
