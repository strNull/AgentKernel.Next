using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentAsToolExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_RunsDelegatedAgentAndReturnsAssistantText()
    {
        AgentProfile childAgent = AgentProfile.CreateBasic(
            "agent-expert",
            "Expert",
            "Handle delegated work.");
        CapturingRuntime runtime = new("child answer");
        AgentAsToolExecutor executor = new(runtime, childAgent);
        ToolExecutionContext context = CreateContext();

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall("call-1", "agent.expert", """{"input":"analyze this"}"""),
            context);

        Assert.True(result.Success);
        Assert.Equal("child answer", result.Output);
        Assert.Equal(ToolExecutionResultCodes.Succeeded, result.Code);
        Assert.Equal("agent-expert", result.Metadata?[AgentAsToolMetadataKeys.DelegatedAgentId]);
        Assert.Equal("thread-child", result.Metadata?[AgentAsToolMetadataKeys.DelegatedThreadId]);
        Assert.Equal("true", result.Metadata?[AgentAsToolMetadataKeys.DelegatedCompleted]);
        Assert.NotNull(runtime.LastRequest);
        Assert.Equal("analyze this", runtime.LastRequest.UserMessage.GetPrimaryText());
        Assert.Equal("agent-tool-session-parent-call-1", runtime.LastRequest.SessionId);
        Assert.Null(runtime.LastRequest.ThreadId);
        Assert.Equal("agent-parent", runtime.LastRequest.Metadata?[AgentAsToolMetadataKeys.ParentAgentId]);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsInvalidArgumentsWhenInputIsMissing()
    {
        AgentAsToolExecutor executor = new(
            new CapturingRuntime("unused"),
            AgentProfile.CreateBasic("agent-expert", "Expert", "Handle delegated work."));

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall("call-1", "agent.expert", "{}"),
            CreateContext());

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.Equal(ToolExecutionResultCodes.InvalidArguments, result.Code);
        Assert.Contains("input", result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSelfDelegationByDefault()
    {
        AgentProfile parent = AgentProfile.CreateBasic("agent-parent", "Parent", "Parent agent.");
        AgentAsToolExecutor executor = new(new CapturingRuntime("unused"), parent);

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall("call-1", "agent.self", """{"input":"loop"}"""),
            CreateContext(parent));

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, result.FailureKind);
        Assert.Equal(AgentAsToolResultCodes.SelfDelegationRejected, result.Code);
    }

    [Fact]
    public void CreateToolDefinition_BuildsStandardAgentToolSchema()
    {
        AgentProfile childAgent = AgentProfile.CreateBasic(
            "agent-expert",
            "Expert",
            "Handle delegated work.");

        ToolDefinition definition = AgentAsToolExecutor.CreateToolDefinition(
            "agent.expert",
            childAgent,
            capabilityId: "agent.delegation");

        Assert.Equal("agent.expert", definition.ToolId);
        Assert.Equal("agent.delegation", definition.CapabilityId);
        Assert.Equal("agent-expert", definition.Metadata?[AgentAsToolMetadataKeys.DelegatedAgentId]);

        using JsonDocument schema = JsonDocument.Parse(definition.ParametersJsonSchema!);
        JsonElement root = schema.RootElement;
        Assert.Equal("object", root.GetProperty("type").GetString());
        Assert.Equal("input", root.GetProperty("required")[0].GetString());
        Assert.Equal("string", root.GetProperty("properties").GetProperty("input").GetProperty("type").GetString());
        Assert.Equal("string", root.GetProperty("properties").GetProperty("threadId").GetProperty("type").GetString());
        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task KernelRun_CanRouteToolCallToDelegatedAgent()
    {
        ToolCall delegateCall = new("call-agent", "agent.expert", """{"input":"diagnose service"}""");
        CapturingRuntime childRuntime = new("service is healthy");
        AgentProfile childAgent = AgentProfile.CreateBasic(
            "agent-expert",
            "Expert",
            "Handle delegated work.");
        ToolDefinition agentTool = AgentAsToolExecutor.CreateToolDefinition("agent.expert", childAgent);
        CapabilityPackDefinition pack = new(
            "agent-delegation",
            "Agent Delegation",
            "Exposes a delegated agent as a tool.",
            new[]
            {
                new CapabilityDefinition(
                    "agent.delegation",
                    "Agent delegation",
                    "Delegate bounded tasks to another agent.",
                    ToolRiskLevel.Medium)
            },
            new[] { agentTool with { CapabilityId = "agent.delegation" } });

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new QueueModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(
                        MessageRole.Assistant,
                        string.Empty,
                        toolCalls: new[] { delegateCall }),
                    new[] { delegateCall }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "parent final"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(pack, new AgentAsToolExecutor(childRuntime, childAgent))
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateWithCapabilities(
                "agent-parent",
                "Parent",
                "Parent agent.",
                new[]
                {
                    new AgentCapabilityGrant("agent.delegation", CapabilityPermission.Execute)
                }),
            new AgentRunRequest(
                "session-parent",
                MultimodalMessageFactory.Text(MessageRole.User, "ask expert")));

        Assert.True(result.IsCompleted);
        Assert.Equal("parent final", result.AssistantMessage?.GetPrimaryText());
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.True(toolResult.Success);
        Assert.Equal("service is healthy", toolResult.Output);
        Assert.Equal("diagnose service", childRuntime.LastRequest?.UserMessage.GetPrimaryText());
    }

    private static ToolExecutionContext CreateContext(AgentProfile? parentAgent = null)
    {
        AgentProfile agent = parentAgent ?? AgentProfile.CreateBasic("agent-parent", "Parent", "Parent agent.");
        SessionDescriptor session = new("session-parent", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-parent",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        return new ToolExecutionContext(session, thread, agent);
    }

    private sealed class CapturingRuntime : IAgentWorkflowRuntime
    {
        private readonly string _assistantText;
        private readonly bool _isCompleted;

        public CapturingRuntime(string assistantText, bool isCompleted = true)
        {
            _assistantText = assistantText;
            _isCompleted = isCompleted;
        }

        public AgentRunRequest? LastRequest { get; private set; }

        public AgentProfile? LastAgent { get; private set; }

        public Task<AgentRunResult> RunAsync(
            AgentProfile agent,
            AgentRunRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastAgent = agent;
            LastRequest = request;

            SessionDescriptor session = new(request.SessionId, agent.AgentId, DateTimeOffset.UtcNow);
            ConversationThread thread = new(
                request.ThreadId ?? "thread-child",
                session.SessionId,
                agent.AgentId,
                ConversationThreadStatus.Completed,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);

            return Task.FromResult(new AgentRunResult(
                session,
                thread,
                MultimodalMessageFactory.Text(MessageRole.Assistant, _assistantText),
                Array.Empty<ToolResult>(),
                null,
                null,
                _isCompleted));
        }

        public Task<AgentRunResult> ResumeApprovalAsync(
            AgentProfile agent,
            ApprovalResumeRequest request,
            IProgress<OrchestrationEvent>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
