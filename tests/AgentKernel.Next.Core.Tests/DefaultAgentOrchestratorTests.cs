using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core.Tests;

// 这个测试类专门验证 AgentKernel.Next 的“核心编排流程”。
//
// 这里没有接真实大模型，也没有执行真实 PowerShell。
// 原因是：单元测试要稳定、快速、可重复，所以我们使用 FakeModelClient 模拟模型输出，
// 再用 FakeToolExecutor 模拟工具执行结果。
//
// 这三个测试覆盖了 Agent 执行链路里最关键的三种情况：
// 1. 高风险工具：不能直接执行，必须返回 PendingApproval 等用户确认。
// 2. 低风险工具：可以直接执行，并把工具结果回传给模型继续生成最终回复。
// 3. 审批恢复：用户批准后，Kernel 能从待确认状态恢复并继续原来的工作流。
public sealed class DefaultAgentOrchestratorTests
{
    [Fact]
    public async Task RunAsync_ReturnsPendingConfirmation_WhenToolIsHighRisk()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        // Arrange：准备一个最小 Agent。AgentProfile 是未来“好友 / 智能体”的身份配置。
        AgentProfile agent = CreateAgent();

        // 使用内存存储，避免测试污染硬盘。
        // conversationStore：保存会话消息。
        // threadStateStore：保存线程状态，比如 Active / WaitingForApproval / Completed。
        // approvalStore：保存待确认操作。
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryApprovalStore approvalStore = new();

        // FakeModelClient 用来模拟“大模型返回了一个工具调用”。
        // 这里模型说“我可以帮忙”，同时要求调用 shell.delete。
        // 这个测试的重点不是模型能力，而是 Kernel 收到高风险工具调用后是否会拦截。
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I can help with that."),
                new[]
                {
                    new ToolCall("call-1", "shell.delete", "{\"path\":\"C:/danger.txt\"}")
                })
        });

        // DefaultAgentWorkflowRuntime 是真正承载核心流程的运行时。
        // 这里注册了一个 shell.delete 工具，并且把风险等级设置为 High。
        // 高风险意味着：不能直接执行，需要先生成 ApprovalRequest。
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("shell.delete", "Delete File", "Dangerous delete operation.", ToolRiskLevel.High)
            }),
            new FakeToolExecutor(),
            approvalStore,
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        // Orchestrator 是 Host 层会直接调用的门面。
        // 它把外部请求转交给 Runtime，不让 UI 直接依赖内部复杂流程。
        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        // Act：用户发起一个“delete it”的请求。
        // 由于 FakeModelClient 会返回 shell.delete 工具调用，所以这里会进入高风险审批分支。
        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-1",
                MultimodalMessageFactory.Text(MessageRole.User, "delete it")));

        // Assert：高风险工具不应该被执行，而应该返回待确认对象。
        Assert.NotNull(result.PendingApproval);

        // 工作流还没真正完成，因为它停在“等待用户确认”阶段。
        Assert.False(result.IsCompleted);

        // 高风险工具被拦截了，所以此时不应该有工具执行结果。
        Assert.Empty(result.ToolResults);

        // Runtime 会保存 Checkpoint，后续用户确认时可以从这里恢复继续执行。
        Assert.NotNull(result.Checkpoint);

        // Thread 状态必须明确标记为 WaitingForApproval，方便 Host/UI 知道要展示确认按钮。
        Assert.Equal(ConversationThreadStatus.WaitingForApproval, result.Thread.Status);
    }

    [Fact]
    public async Task RunAsync_ExecutesLowRiskToolAndLoopsBackToModel()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        // Arrange：准备 Agent 与内存存储。
        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryOrchestrationEventStore eventStore = new();
        FakeToolExecutionRecorder toolExecutionRecorder = new();

        // 这个 FakeModelClient 准备了两次模型回复。
        //
        // 第一次回复：
        // - 模型说“Checking the system.”
        // - 同时要求调用 shell.ping 工具。
        //
        // 第二次回复：
        // - Kernel 执行完工具后，会把工具结果塞回上下文，再次请求模型。
        // - 模型最终回复“The system check finished successfully.”
        //
        // 这就是最小 ReAct 循环雏形：模型 -> 工具 -> 结果回填 -> 模型继续。
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Checking the system."),
                new[]
                {
                    new ToolCall("call-2", "shell.ping", "{\"host\":\"localhost\"}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "The system check finished successfully."),
                Array.Empty<ToolCall>())
        });

        // 注册低风险工具 shell.ping。
        // ToolRiskLevel.Low 表示 Kernel 可以直接执行，不需要审批。
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("shell.ping", "Ping Host", "Simple network probe.", ToolRiskLevel.Low)
            }),
            new FakeToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            toolExecutionRecorder: toolExecutionRecorder,
            orchestrationEventRecorder: eventStore);

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        // Act：用户请求检查 localhost。
        // FakeModelClient 会先规划 shell.ping，Runtime 执行后再循环回模型得到最终答复。
        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-2",
                MultimodalMessageFactory.Text(MessageRole.User, "check localhost")));

        // Assert：低风险工具应该完整执行完，并得到最终回复。
        Assert.True(result.IsCompleted);

        // 低风险工具不需要用户确认。
        Assert.Null(result.PendingApproval);

        // FakeToolExecutor 应该被调用一次，对应 shell.ping。
        Assert.Single(result.ToolResults);
        Assert.Equal("shell.ping", result.ToolResults[0].ToolId);

        // 最终回复来自 FakeModelClient 的第二次模型响应，证明“工具结果回喂模型”这一步发生了。
        Assert.Equal("The system check finished successfully.", result.AssistantMessage?.GetPrimaryText());

        // Thread 状态应收敛到 Completed。
        Assert.Equal(ConversationThreadStatus.Completed, result.Thread.Status);

        IReadOnlyList<MultimodalMessage> persistedMessages = await conversationStore.GetMessagesAsync(result.Thread.ThreadId, 10);
        MultimodalMessage plannedAssistantMessage = persistedMessages.Single(message =>
            message.Role == MessageRole.Assistant &&
            message.GetPrimaryText() == "Checking the system.");
        ToolCall persistedToolCall = Assert.Single(plannedAssistantMessage.ToolCalls ?? Array.Empty<ToolCall>());
        Assert.Equal("call-2", persistedToolCall.CallId);
        Assert.Equal("shell.ping", persistedToolCall.ToolId);
        IReadOnlyList<OrchestrationEvent> recordedEvents = await eventStore.QueryAsync(
            new OrchestrationEventQuery(ThreadId: result.Thread.ThreadId, Take: 20));
        Assert.Contains(recordedEvents, @event => @event.EventType == OrchestrationEventType.Started);
        Assert.Contains(recordedEvents, @event => @event.EventType == OrchestrationEventType.ToolStarted);
        Assert.Contains(recordedEvents, @event => @event.EventType == OrchestrationEventType.ToolCompleted);
        Assert.Contains(recordedEvents, @event => @event.EventType == OrchestrationEventType.Completed);
        Assert.All(recordedEvents, @event => Assert.Equal(result.Thread.ThreadId, @event.Metadata?[OrchestrationEventMetadataKeys.ThreadId]));
        ToolExecutionRecord audit = Assert.Single(toolExecutionRecorder.Records);
        Assert.Equal("shell.ping", audit.ToolId);
        Assert.Equal("call-2", audit.CallId);
        Assert.True(audit.Success);
    }

    [Fact]
    public async Task ResumeApprovalAsync_ExecutesApprovedTool_AndContinuesWorkflow()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        // Arrange：准备 Agent、内存存储和审批存储。
        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryApprovalStore approvalStore = new();

        // 模拟两次模型响应：
        //
        // 第一次：模型想调用高风险 shell.delete，所以 Runtime 会暂停并返回 PendingApproval。
        // 第二次：用户批准后，Runtime 执行工具，再把工具结果回传给模型，模型给出最终答复。
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I need approval before deleting the file."),
                new[]
                {
                    new ToolCall("call-3", "shell.delete", "{\"path\":\"C:/safe.txt\"}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "The approved delete completed successfully."),
                Array.Empty<ToolCall>())
        });

        // shell.delete 仍然被声明为 High 风险工具。
        // 这个测试和第一个测试的区别是：这里会继续模拟用户审批通过后的恢复流程。
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("shell.delete", "Delete File", "Dangerous delete operation.", ToolRiskLevel.High)
            }),
            new FakeToolExecutor(),
            approvalStore,
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        // Act 1：第一次运行，应该停在等待确认阶段。
        AgentRunResult firstResult = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-3",
                MultimodalMessageFactory.Text(MessageRole.User, "delete the file")));

        // 确认第一阶段确实生成了待审批对象。
        Assert.NotNull(firstResult.PendingApproval);

        // Act 2：模拟用户点击“确认执行”。
        //
        // ResumeApprovalAsync 需要三个关键身份：
        // - sessionId：属于哪个会话。
        // - threadId：恢复哪条任务线程。
        // - approvalId：批准哪一个待确认操作。
        AgentRunResult resumedResult = await orchestrator.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                "session-3",
                firstResult.Thread.ThreadId,
                firstResult.PendingApproval!.ApprovalId,
                ApprovalDecisionKind.Approved,
                UserMessage: MultimodalMessageFactory.Text(MessageRole.User, "approved")));

        // Assert：批准后，工具应被真正执行，并继续回到模型生成最终答复。
        Assert.True(resumedResult.IsCompleted);
        Assert.Single(resumedResult.ToolResults);
        Assert.Equal("shell.delete", resumedResult.ToolResults[0].ToolId);
        Assert.Equal("The approved delete completed successfully.", resumedResult.AssistantMessage?.GetPrimaryText());
        ApprovalResolution? resolution = await approvalStore.GetResolutionAsync(firstResult.PendingApproval.ApprovalId);
        Assert.Equal(ApprovalResolutionCodes.Approved, resolution?.Code);
        Assert.Equal(ApprovalResolutionCodes.Approved, resolution?.Metadata?[ApprovalMetadataKeys.ApprovalResolutionCode]);

        IReadOnlyList<MultimodalMessage> history = await conversationStore.GetMessagesAsync(
            resumedResult.Thread.ThreadId,
            int.MaxValue);
        Assert.Equal(
            new[]
            {
                MessageRole.User,
                MessageRole.Assistant,
                MessageRole.Tool,
                MessageRole.User,
                MessageRole.Assistant
            },
            history.Select(message => message.Role));
        ProviderMessageProtocol.Validate(history);
    }

    [Fact]
    public async Task RunAsync_ReturnsToolResult_WhenToolArgumentsFailSchemaValidation()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        FakeToolExecutionRecorder recorder = new();
        CountingToolExecutor executor = new();

        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Checking the host."),
                new[]
                {
                    new ToolCall("call-invalid", "shell.ping", "{}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "The tool arguments were invalid."),
                Array.Empty<ToolCall>())
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "shell.ping",
                    "Ping Host",
                    "Simple network probe.",
                    ToolRiskLevel.Low,
                    ParametersJsonSchema: """
                    {
                      "type": "object",
                      "required": ["host"],
                      "additionalProperties": false,
                      "properties": {
                        "host": { "type": "string" }
                      }
                    }
                    """)
            }),
            executor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            recorder);

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-validation",
                MultimodalMessageFactory.Text(MessageRole.User, "check localhost")));

        Assert.True(result.IsCompleted);
        Assert.Single(result.ToolResults);
        Assert.False(result.ToolResults[0].Success);
        Assert.Contains("Missing required argument 'host'", result.ToolResults[0].Error);
        Assert.Equal(0, executor.ExecutionCount);
        ToolExecutionRecord record = Assert.Single(recorder.Records);
        Assert.Equal("shell.ping", record.ToolId);
        Assert.False(record.Success);
    }

    [Fact]
    public async Task ResumeApprovalAsync_RejectsApproval_WhenSessionDoesNotMatch()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        InMemoryThreadStateStore threadStateStore = new();
        InMemoryApprovalStore approvalStore = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I need approval before deleting the file."),
                new[]
                {
                    new ToolCall("call-mismatch", "shell.delete", "{\"path\":\"C:/safe.txt\"}")
                })
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            threadStateStore,
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("shell.delete", "Delete File", "Dangerous delete operation.", ToolRiskLevel.High)
            }),
            new FakeToolExecutor(),
            approvalStore,
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult firstResult = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-owned",
                MultimodalMessageFactory.Text(MessageRole.User, "delete the file")));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.ResumeApprovalAsync(
                agent,
                new ApprovalResumeRequest(
                    "session-other",
                    firstResult.Thread.ThreadId,
                    firstResult.PendingApproval!.ApprovalId,
                    ApprovalDecisionKind.Approved)));

        Assert.Contains("session", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await approvalStore.GetResolutionAsync(firstResult.PendingApproval!.ApprovalId));
    }

    [Fact]
    public async Task RunAsync_FiltersToolsByCapabilityGrant()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent() with
        {
            CapabilityGrants = new[]
            {
                new AgentCapabilityGrant("desktop.filesystem", CapabilityPermission.Read)
            }
        };
        InMemoryConversationStore conversationStore = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "No action needed."),
                Array.Empty<ToolCall>())
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "filesystem.read",
                    "Read File",
                    "Read a file.",
                    ToolRiskLevel.Low,
                    CapabilityId: "desktop.filesystem",
                    RequiredPermission: CapabilityPermission.Read),
                new ToolDefinition(
                    "filesystem.delete",
                    "Delete File",
                    "Delete a file.",
                    ToolRiskLevel.High,
                    CapabilityId: "desktop.filesystem",
                    RequiredPermission: CapabilityPermission.Modify),
                new ToolDefinition(
                    "powershell.execute",
                    "Execute PowerShell",
                    "Run a command.",
                    ToolRiskLevel.High,
                    CapabilityId: "desktop.powershell",
                    RequiredPermission: CapabilityPermission.Execute)
            }),
            new FakeToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-capability-filter",
                MultimodalMessageFactory.Text(MessageRole.User, "what can you do?")));

        ModelCompletionRequest request = Assert.Single(modelClient.Requests);
        ToolDefinition visibleTool = Assert.Single(request.AvailableTools);
        Assert.Equal("filesystem.read", visibleTool.ToolId);
    }

    [Fact]
    public async Task RunAsync_DeniesToolCall_WhenCapabilityGrantIsInsufficient()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent() with
        {
            CapabilityGrants = new[]
            {
                new AgentCapabilityGrant("desktop.filesystem", CapabilityPermission.Read)
            }
        };
        InMemoryConversationStore conversationStore = new();
        CountingToolExecutor executor = new();
        FakeToolExecutionRecorder recorder = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I will delete it."),
                new[]
                {
                    new ToolCall("call-denied", "filesystem.delete", "{\"path\":\"C:/temp/a.txt\"}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "The action was denied."),
                Array.Empty<ToolCall>())
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "filesystem.delete",
                    "Delete File",
                    "Delete a file.",
                    ToolRiskLevel.High,
                    CapabilityId: "desktop.filesystem",
                    RequiredPermission: CapabilityPermission.Modify)
            }),
            executor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            recorder);

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-capability-denied",
                MultimodalMessageFactory.Text(MessageRole.User, "delete it")));

        Assert.True(result.IsCompleted);
        Assert.Equal(0, executor.ExecutionCount);
        ToolResult deniedResult = Assert.Single(result.ToolResults);
        Assert.False(deniedResult.Success);
        Assert.Contains("denied", deniedResult.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, deniedResult.FailureKind);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, deniedResult.Metadata?[PolicyDecisionMetadataKeys.PolicyCode]);
        Assert.Equal("filesystem.delete", deniedResult.Metadata?[PolicyDecisionMetadataKeys.ToolId]);
        Assert.Equal("desktop.filesystem", deniedResult.Metadata?[PolicyDecisionMetadataKeys.CapabilityId]);
        Assert.Equal("Modify", deniedResult.Metadata?[PolicyDecisionMetadataKeys.RequiredPermission]);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            deniedResult.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        ToolExecutionRecord audit = Assert.Single(recorder.Records);
        Assert.Equal("desktop.filesystem", audit.CapabilityId);
        Assert.Equal("filesystem.delete", audit.ToolId);
        Assert.False(audit.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, audit.FailureKind);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, audit.Metadata?[PolicyDecisionMetadataKeys.PolicyCode]);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            audit.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
    }

    [Fact]
    public async Task RunAsync_DeniesCapabilityTaggedTools_WhenAgentUsesBasicProfile()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-basic",
            "Basic Agent",
            "You are a simple single-agent runtime.");
        InMemoryConversationStore conversationStore = new();
        CountingToolExecutor executor = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I will read it."),
                new[]
                {
                    new ToolCall("call-basic", "filesystem.read", "{\"path\":\"C:/temp/a.txt\"}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Read completed."),
                Array.Empty<ToolCall>())
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "filesystem.read",
                    "Read File",
                    "Read a file.",
                    ToolRiskLevel.Low,
                    CapabilityId: "desktop.filesystem",
                    RequiredPermission: CapabilityPermission.Read)
            }),
            executor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-basic-capability",
                MultimodalMessageFactory.Text(MessageRole.User, "read the file")));

        Assert.True(result.IsCompleted);
        Assert.Equal(0, executor.ExecutionCount);
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.False(toolResult.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, toolResult.FailureKind);
        Assert.Equal("filesystem.read", toolResult.ToolId);
    }

    [Fact]
    public async Task RunAsync_HidesToolsFromModel_WhenModelDeclaresNoToolCalling()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        NonToolCallingModelClient modelClient = new(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "I cannot call tools."),
            Array.Empty<ToolCall>()));
        InMemoryOrchestrationEventStore eventStore = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("custom.tool", "Custom Tool", "A policy-controlled tool.", ToolRiskLevel.Low)
            }),
            new CountingToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            orchestrationEventRecorder: eventStore);

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-no-tool-calling",
                MultimodalMessageFactory.Text(MessageRole.User, "run custom tool")));

        ModelCompletionRequest request = Assert.Single(modelClient.Requests);
        IReadOnlyList<OrchestrationEvent> modelRequestedEvents = await eventStore.QueryAsync(
            new OrchestrationEventQuery(
                SessionId: result.Session.SessionId,
                EventType: OrchestrationEventType.ModelRequested));

        Assert.True(result.IsCompleted);
        Assert.Empty(request.AvailableTools);
        OrchestrationEvent modelRequested = Assert.Single(modelRequestedEvents);
        Assert.Equal("1", modelRequested.Metadata?[ModelInvocationMetadataKeys.ToolCount]);
        Assert.Equal("0", modelRequested.Metadata?[ModelInvocationMetadataKeys.ModelVisibleToolCount]);
    }

    [Fact]
    public async Task RunAsync_FailsBeforeModelCall_WhenModelDeclaresNoVisionAndInputHasImage()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        NonVisionModelClient modelClient = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new CountingToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        MultimodalMessage imageMessage = new(
            Guid.NewGuid().ToString("N"),
            MessageRole.User,
            new MessagePart[]
            {
                new TextMessagePart("what is in this image?"),
                new ImageMessagePart("image/png", new byte[] { 1, 2, 3 }, "screen.png")
            },
            DateTimeOffset.UtcNow);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.RunAsync(
                agent,
                new AgentRunRequest("session-no-vision", imageMessage)));

        Assert.Contains("does not support vision input", exception.Message);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task RunAsync_FailsBeforeModelCall_WhenModelDeclaresNoStructuredOutputAndRequestNeedsJson()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        NonStructuredOutputModelClient modelClient = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new CountingToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.RunAsync(
                agent,
                new AgentRunRequest(
                    "session-no-structured-output",
                    MultimodalMessageFactory.Text(MessageRole.User, "return json"),
                    Options: new AgentRunOptions(ResponseFormat: ModelResponseFormat.JsonObject()))));

        Assert.Contains("does not support structured output", exception.Message);
        Assert.Empty(modelClient.Requests);
    }

    [Fact]
    public async Task RunAsync_UsesInjectedPolicyEvaluator()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        AgentProfile agent = CreateAgent();
        InMemoryConversationStore conversationStore = new();
        CountingToolExecutor executor = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "I will run the tool."),
                new[]
                {
                    new ToolCall("call-policy", "custom.tool", "{}")
                }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Policy denied it."),
                Array.Empty<ToolCall>())
        });

        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition("custom.tool", "Custom Tool", "A policy-controlled tool.", ToolRiskLevel.Low)
            }),
            executor,
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            policyEvaluator: new DenyAllPolicyEvaluator());

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            loggerFactory.CreateLogger<DefaultAgentOrchestrator>());

        AgentRunResult result = await orchestrator.RunAsync(
            agent,
            new AgentRunRequest(
                "session-policy",
                MultimodalMessageFactory.Text(MessageRole.User, "run custom tool")));

        Assert.True(result.IsCompleted);
        Assert.Equal(0, executor.ExecutionCount);
        ToolResult denied = Assert.Single(result.ToolResults);
        Assert.False(denied.Success);
        Assert.Contains("custom policy", denied.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, denied.FailureKind);
    }

    [Fact]
    public async Task RunAsync_PassesResponseFormatToModelRequest()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        InMemoryConversationStore conversationStore = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"status":"ok"}"""),
                Array.Empty<ToolCall>())
        });
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new FakeToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        ModelResponseFormat responseFormat = ModelResponseFormat.ForJsonSchema(
            "status_response",
            """{"type":"object","properties":{"status":{"type":"string"}}}""");

        AgentRunResult result = await runtime.RunAsync(
            AgentProfile.CreateBasic("agent-response-format", "Response Format", "Test agent."),
            new AgentRunRequest(
                "session-response-format",
                MultimodalMessageFactory.Text(MessageRole.User, "return json"),
                Options: new AgentRunOptions(ResponseFormat: responseFormat)));

        Assert.True(result.IsCompleted);
        ModelCompletionRequest modelRequest = Assert.Single(modelClient.Requests);
        Assert.Same(responseFormat, modelRequest.ResponseFormat);
    }

    [Fact]
    public async Task RunAsync_FailsWhenStructuredResponseIsInvalid()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        InMemoryConversationStore conversationStore = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not json"),
                Array.Empty<ToolCall>())
        });
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new FakeToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.RunAsync(
                AgentProfile.CreateBasic("agent-invalid-response", "Invalid Response", "Test agent."),
                new AgentRunRequest(
                    "session-invalid-response",
                    MultimodalMessageFactory.Text(MessageRole.User, "return json"),
                    Options: new AgentRunOptions(ResponseFormat: ModelResponseFormat.JsonObject(maxRepairAttempts: 0)))));

        Assert.Contains("requested response format", exception.Message);
    }

    [Fact]
    public async Task RunAsync_RepairsInvalidStructuredResponseOnce()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        InMemoryConversationStore conversationStore = new();
        FakeModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not json"),
                Array.Empty<ToolCall>()),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"status":"ok"}"""),
                Array.Empty<ToolCall>())
        });
        InMemoryOrchestrationEventStore eventStore = new();
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(Array.Empty<ToolDefinition>()),
            new FakeToolExecutor(),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(
                conversationStore,
                logger: loggerFactory.CreateLogger<DefaultMemoryContextPipeline>()),
            loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
            orchestrationEventRecorder: eventStore);

        AgentRunResult result = await runtime.RunAsync(
            AgentProfile.CreateBasic("agent-repair-response", "Repair Response", "Test agent."),
            new AgentRunRequest(
                "session-repair-response",
                MultimodalMessageFactory.Text(MessageRole.User, "return json"),
                Options: new AgentRunOptions(ResponseFormat: ModelResponseFormat.JsonObject())));

        Assert.True(result.IsCompleted);
        Assert.Equal("""{"status":"ok"}""", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(2, modelClient.Requests.Count);
        Assert.Contains(
            modelClient.Requests[1].Messages,
            message => message.Role == MessageRole.System &&
                       message.GetPrimaryText().Contains("Validation error", StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<MultimodalMessage> messages = await conversationStore.GetMessagesAsync(result.Thread.ThreadId, 10);
        Assert.DoesNotContain(messages, message =>
            message.Role == MessageRole.Assistant &&
            message.GetPrimaryText() == "not json");
        Assert.Contains(messages, message =>
            message.Role == MessageRole.Assistant &&
            message.GetPrimaryText() == """{"status":"ok"}""");
        Assert.Contains(
            await eventStore.QueryAsync(new OrchestrationEventQuery(ThreadId: result.Thread.ThreadId)),
            @event => @event.Metadata?.TryGetValue(ModelResponseValidationMetadataKeys.RepairAttempt, out string? attempt) == true &&
                      attempt == "1");
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_InvokesMiddlewareAroundExecutor()
    {
        List<string> calls = new();
        DefaultToolExecutionPipeline pipeline = new(
            new FakeToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new RecordingToolExecutionMiddleware("outer", calls),
                new RecordingToolExecutionMiddleware("inner", calls)
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-pipeline", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-pipeline",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolCall toolCall = new("call-pipeline", "shell.ping", "{\"host\":\"localhost\"}");
        ToolDefinition toolDefinition = new("shell.ping", "Ping Host", "Simple network probe.", ToolRiskLevel.Low);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                toolCall,
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.True(result.Success);
        Assert.Equal("shell.ping", result.ToolId);
        Assert.Equal(
            new[]
            {
                "outer:before:shell.ping",
                "inner:before:shell.ping",
                "inner:after:shell.ping",
                "outer:after:shell.ping"
            },
            calls);
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_ReturnsTimeout_WhenToolExceedsTimeout()
    {
        FakeToolExecutionRecorder recorder = new();
        InMemoryOrchestrationEventStore eventStore = new();
        DefaultToolExecutionPipeline pipeline = new(
            new HangingToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(eventStore),
                new ToolExecutionAuditMiddleware(recorder),
                new ToolExecutionTimeoutMiddleware(TimeSpan.FromMilliseconds(20))
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-timeout", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-timeout",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolCall toolCall = new("call-timeout", "slow.tool", "{}");
        ToolDefinition toolDefinition = new("slow.tool", "Slow Tool", "Never finishes until cancelled.", ToolRiskLevel.Low);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                toolCall,
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.False(result.Success);
        Assert.Equal("slow.tool", result.ToolId);
        Assert.Equal(ToolExecutionFailureKind.Timeout, result.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.Timeout, result.Code);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        ToolExecutionRecord audit = Assert.Single(recorder.Records);
        Assert.Equal("slow.tool", audit.ToolId);
        Assert.False(audit.Success);
        Assert.Equal(ToolExecutionFailureKind.Timeout, audit.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.Timeout, audit.Code);
        IReadOnlyList<OrchestrationEvent> events = await eventStore.QueryAsync(
            new OrchestrationEventQuery(ThreadId: thread.ThreadId, Take: 10));
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.ToolStarted);
        Assert.Contains(
            events,
            @event => @event.EventType == OrchestrationEventType.ToolFailed &&
                      @event.Metadata?[ToolExecutionMetadataKeys.ResultCode] == ToolExecutionResultCodes.Timeout);
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_ReturnsTimeout_WhenToolIgnoresCancellation()
    {
        DefaultToolExecutionPipeline pipeline = new(
            new IgnoringCancellationToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionTimeoutMiddleware(TimeSpan.FromMilliseconds(20))
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-ignored-timeout", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-ignored-timeout",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolCall toolCall = new("call-ignored-timeout", "stuck.tool", "{}");
        ToolDefinition toolDefinition = new(
            "stuck.tool",
            "Stuck Tool",
            "Ignores cancellation.",
            ToolRiskLevel.Low);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                toolCall,
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.False(result.Success);
        Assert.Equal("stuck.tool", result.ToolId);
        Assert.Equal(ToolExecutionFailureKind.Timeout, result.FailureKind);
        Assert.Equal("20 milliseconds", result.Metadata?[ToolExecutionMetadataKeys.Timeout]);
        Assert.Equal(bool.TrueString, result.Metadata?[ToolExecutionMetadataKeys.SupportsCancellation]);
        Assert.Equal(ToolExecutionResultCodes.Timeout, result.Code);
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_ReturnsFailure_WhenToolExecutorThrows()
    {
        FakeToolExecutionRecorder recorder = new();
        InMemoryOrchestrationEventStore eventStore = new();
        DefaultToolExecutionPipeline pipeline = new(
            new ThrowingToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionEventMiddleware(eventStore),
                new ToolExecutionAuditMiddleware(recorder),
                new ToolExecutionExceptionMiddleware(),
                new ToolExecutionTimeoutMiddleware(TimeSpan.FromSeconds(1))
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-exception", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-exception",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolCall toolCall = new("call-exception", "boom.tool", "{}");
        ToolDefinition toolDefinition = new("boom.tool", "Boom Tool", "Throws during execution.", ToolRiskLevel.Low);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                toolCall,
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.False(result.Success);
        Assert.Equal("boom.tool", result.ToolId);
        Assert.Equal(ToolExecutionFailureKind.Exception, result.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.Exception, result.Code);
        Assert.Contains("InvalidOperationException", result.Error);
        ToolExecutionRecord audit = Assert.Single(recorder.Records);
        Assert.False(audit.Success);
        Assert.Equal(ToolExecutionFailureKind.Exception, audit.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.Exception, audit.Code);
        Assert.Equal(ToolExecutionResultCodes.Exception, audit.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode]);
        Assert.Equal(AgentKernelErrorCategory.Internal.ToString(), audit.Metadata?[AgentKernelErrorMetadataKeys.ErrorCategory]);
        IReadOnlyList<OrchestrationEvent> events = await eventStore.QueryAsync(
            new OrchestrationEventQuery(ThreadId: thread.ThreadId, Take: 10));
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.ToolStarted);
        Assert.Contains(
            events,
            @event => @event.EventType == OrchestrationEventType.ToolFailed &&
                      @event.Metadata?[ToolExecutionMetadataKeys.ResultCode] == ToolExecutionResultCodes.Exception &&
                      @event.Metadata?[AgentKernelErrorMetadataKeys.ErrorCode] == ToolExecutionResultCodes.Exception &&
                      @event.Metadata?[AgentKernelErrorMetadataKeys.ErrorCategory] == AgentKernelErrorCategory.Internal.ToString());
    }

    [Fact]
    public void DefaultToolArgumentValidator_ValidatesJsonSchema()
    {
        ToolDefinition toolDefinition = new(
            "schema.tool",
            "Schema Tool",
            "Requires a command.",
            ToolRiskLevel.Low,
            ParametersJsonSchema:
            """
            {
              "type": "object",
              "required": ["command"],
              "properties": {
                "command": { "type": "string", "minLength": 2, "maxLength": 16 },
                "mode": { "type": "string", "enum": ["read", "write"] },
                "retry": { "type": "integer", "minimum": 0, "maximum": 3 },
                "tags": { "type": "array", "minItems": 1, "maxItems": 2 },
                "options": {
                  "type": "object",
                  "required": ["path"],
                  "properties": {
                    "path": { "type": "string", "minLength": 2 },
                    "recursive": { "type": "boolean" }
                  },
                  "additionalProperties": false
                },
                "files": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "required": ["name"],
                    "properties": {
                      "name": { "type": "string", "minLength": 1 }
                    },
                    "additionalProperties": false
                  }
                }
              },
              "additionalProperties": false
            }
            """);

        ToolArgumentValidationResult valid = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-valid", "schema.tool", "{\"command\":\"status\",\"mode\":\"read\",\"retry\":2,\"tags\":[\"safe\"],\"options\":{\"path\":\"C:/temp\",\"recursive\":false},\"files\":[{\"name\":\"a.txt\"}]}"));
        ToolArgumentValidationResult invalid = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid", "schema.tool", "{\"command\":42,\"extra\":true}"));
        ToolArgumentValidationResult invalidEnum = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid-enum", "schema.tool", "{\"command\":\"status\",\"mode\":\"delete\"}"));
        ToolArgumentValidationResult invalidRange = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid-range", "schema.tool", "{\"command\":\"status\",\"retry\":9}"));
        ToolArgumentValidationResult invalidArray = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid-array", "schema.tool", "{\"command\":\"status\",\"tags\":[]}"));
        ToolArgumentValidationResult invalidNested = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid-nested", "schema.tool", "{\"command\":\"status\",\"options\":{}}"));
        ToolArgumentValidationResult invalidArrayItem = DefaultToolArgumentValidator.Instance.Validate(
            toolDefinition,
            new ToolCall("call-invalid-array-item", "schema.tool", "{\"command\":\"status\",\"files\":[{\"name\":\"\"}]}"));

        Assert.True(valid.IsValid);
        Assert.False(invalid.IsValid);
        Assert.Equal(ToolExecutionResultCodes.InvalidArguments, invalid.Code);
        Assert.Contains("wrong type", invalid.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("command", invalid.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
        Assert.False(invalidEnum.IsValid);
        Assert.Contains("enum", invalidEnum.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("mode", invalidEnum.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
        Assert.False(invalidRange.IsValid);
        Assert.Contains("less than or equal", invalidRange.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("retry", invalidRange.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
        Assert.False(invalidArray.IsValid);
        Assert.Contains("at least 1 items", invalidArray.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("tags", invalidArray.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
        Assert.False(invalidNested.IsValid);
        Assert.Contains("Missing required", invalidNested.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("options.path", invalidNested.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
        Assert.False(invalidArrayItem.IsValid);
        Assert.Contains("at least 1 characters", invalidArrayItem.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("files[0].name", invalidArrayItem.Metadata?[ToolExecutionMetadataKeys.ArgumentName]);
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_ReturnsInvalidArguments_WhenValidationFails()
    {
        CountingToolExecutor executor = new();
        FakeToolExecutionRecorder recorder = new();
        DefaultToolExecutionPipeline pipeline = new(
            executor,
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionAuditMiddleware(recorder),
                new ToolExecutionResultNormalizationMiddleware(),
                new ToolArgumentValidationMiddleware()
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-invalid-args", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-invalid-args",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolDefinition toolDefinition = new(
            "schema.tool",
            "Schema Tool",
            "Requires a command.",
            ToolRiskLevel.Low,
            ParametersJsonSchema:
            """
            {
              "type": "object",
              "required": ["command"],
              "properties": {
                "command": { "type": "string" }
              },
              "additionalProperties": false
            }
            """);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                new ToolCall("call-invalid-args", "schema.tool", "{\"command\":42}"),
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.False(result.Success);
        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.InvalidArguments, result.Code);
        Assert.Equal(ToolExecutionResultCodes.InvalidArguments, result.Metadata?[ToolExecutionMetadataKeys.ResultCode]);
        Assert.Contains("wrong type", result.Metadata?[ToolExecutionMetadataKeys.ValidationError], StringComparison.OrdinalIgnoreCase);
        ToolExecutionRecord audit = Assert.Single(recorder.Records);
        Assert.False(audit.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, audit.FailureKind);
    }

    [Fact]
    public async Task DefaultToolExecutionPipeline_NormalizesToolResult()
    {
        DefaultToolExecutionPipeline pipeline = new(
            new VerboseToolExecutor(),
            new IToolExecutionMiddleware[]
            {
                new ToolExecutionResultNormalizationMiddleware()
            });

        AgentProfile agent = CreateAgent();
        SessionDescriptor session = new("session-normalize", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-normalize",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        ToolCall toolCall = new("call-normalize", "verbose.tool", "{}");
        ToolDefinition toolDefinition = new(
            "verbose.tool",
            "Verbose Tool",
            "Returns too much output.",
            ToolRiskLevel.Low,
            MaxOutputChars: 5);

        ToolResult result = await pipeline.ExecuteAsync(
            new ToolExecutionPipelineContext(
                toolCall,
                toolDefinition,
                new ToolExecutionContext(session, thread, agent)));

        Assert.Equal("call-normalize", result.CallId);
        Assert.Equal("verbose.tool", result.ToolId);
        Assert.Equal("abcde", result.Output);
        Assert.Equal("12345", result.StandardOutput);
        Assert.Equal("error", result.StandardError);
        Assert.True(result.OutputTruncated);
        Assert.NotNull(result.StartedAtUtc);
        Assert.NotNull(result.CompletedAtUtc);
        Assert.Equal(ToolExecutionResultCodes.Succeeded, result.Code);
        Assert.Equal(ToolExecutionResultCodes.Succeeded, result.Metadata?[ToolExecutionMetadataKeys.ResultCode]);
    }

    private static AgentProfile CreateAgent()
    {
        // 创建测试用 Agent。
        //
        // record 的位置参数依次是：
        // AgentId：稳定身份 ID，未来用于区分不同“好友”或不同 Agent。
        // DisplayName：展示名。
        // SystemPrompt：系统提示词。
        // ExecutionPolicy：执行策略，例如最大循环次数、风险策略等。
        return new AgentProfile(
            "agent-1",
            "Kernel Next",
            "You are the orchestrator test agent.",
            new AgentExecutionPolicy());
    }

    // 测试专用模型客户端。
    //
    // 它不访问网络，也不调用真实 LLM，而是按队列顺序返回预设的 ModelCompletionResponse。
    // 好处是测试结果完全可控：我们可以精确模拟“模型要求调用工具”“模型给出最终回复”等场景。
    private sealed class FakeModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public List<ModelCompletionRequest> Requests { get; } = new();

        public FakeModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            // 如果测试用例没有准备足够的模型响应，这里直接抛异常。
            // 这样可以防止 Runtime 意外多循环时测试还静默通过。
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("No fake model responses remain.");
            }

            Requests.Add(request);

            // 每次 CompleteAsync 都弹出队列中的下一条响应，模拟多轮模型调用。
            return Task.FromResult(_responses.Dequeue());
        }
    }

    // 测试专用工具执行器。
    //
    // 它不会真正删除文件、执行命令或访问网络，只会返回一条成功结果。
    // 这样编排器测试可以专注验证 Runtime 流程，而不是被具体工具实现影响。
    private sealed class NonToolCallingModelClient : IModelClient, IModelClientCapabilityProvider
    {
        private readonly ModelCompletionResponse _response;

        public NonToolCallingModelClient(ModelCompletionResponse response)
        {
            _response = response;
        }

        public ModelClientCapabilities Capabilities { get; } = new(
            "test",
            "no-tool-calling",
            SupportsToolCalling: false);

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_response);
        }
    }

    private sealed class NonVisionModelClient : IModelClient, IModelClientCapabilityProvider
    {
        public ModelClientCapabilities Capabilities { get; } = new(
            "test",
            "no-vision",
            SupportsVision: false);

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "unexpected"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class NonStructuredOutputModelClient : IModelClient, IModelClientCapabilityProvider
    {
        public ModelClientCapabilities Capabilities { get; } = new(
            "test",
            "no-structured-output",
            SupportsStructuredOutput: false);

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"unexpected":true}"""),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class FakeToolExecutor : IToolExecutor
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
                $"Executed {toolCall.ToolId} with args {toolCall.ArgumentsJson}."));
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        public int ExecutionCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "executed"));
        }
    }

    private sealed class HangingToolExecutor : IToolExecutor
    {
        public async Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ToolResult(toolCall.CallId, toolCall.ToolId, true, "completed");
        }
    }

    private sealed class IgnoringCancellationToolExecutor : IToolExecutor
    {
        private readonly TaskCompletionSource<ToolResult> _completion = new();

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return _completion.Task;
        }
    }

    private sealed class ThrowingToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("simulated tool failure");
        }
    }

    private sealed class VerboseToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                string.Empty,
                string.Empty,
                true,
                "abcdefghij",
                StandardOutput: "1234567890",
                StandardError: "error-output"));
        }
    }

    private sealed class FakeToolExecutionRecorder : IToolExecutionRecorder
    {
        public List<ToolExecutionRecord> Records { get; } = new();

        public Task RecordAsync(
            ToolExecutionRecord record,
            CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingToolExecutionMiddleware : IToolExecutionMiddleware
    {
        private readonly string _name;
        private readonly List<string> _calls;

        public RecordingToolExecutionMiddleware(string name, List<string> calls)
        {
            _name = name;
            _calls = calls;
        }

        public async Task<ToolResult> InvokeAsync(
            ToolExecutionPipelineContext context,
            ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            _calls.Add($"{_name}:before:{context.ToolDefinition.ToolId}");
            ToolResult result = await next(context, cancellationToken);
            _calls.Add($"{_name}:after:{result.ToolId}");
            return result;
        }
    }

    private sealed class DenyAllPolicyEvaluator : IAgentPolicyEvaluator
    {
        public ToolPolicyDecision EvaluateToolUse(ToolPolicyEvaluationRequest request)
        {
            return ToolPolicyDecision.Deny("Denied by custom policy evaluator.");
        }
    }
}
