using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ToolResultModelProjectionTests
{
    [Fact]
    public void CreateMessage_BoundsDefaultProjectionWithoutMutatingRawResult()
    {
        string output = new string('H', 7_000) + new string('T', 7_000);
        ToolResult result = new("call-large", "large.tool", true, output);

        MultimodalMessage message = ToolResultModelProjection.CreateMessage(result);

        string projected = message.GetPrimaryText();
        Assert.Equal(ToolResultModelProjection.DefaultMaxModelTextChars, projected.Length);
        Assert.StartsWith(new string('H', 64), projected);
        Assert.EndsWith(new string('T', 64), projected);
        Assert.Contains("truncated for model context", projected, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(output, result.Output);
        Assert.False(result.OutputTruncated);
    }

    [Fact]
    public void CreateMessage_BoundsFailureErrorAndPreservesRawError()
    {
        string error = new string('E', 7_000) + new string('Z', 7_000);
        ToolResult result = new(
            "call-failure",
            "failure.tool",
            false,
            "fallback output",
            Error: error,
            FailureKind: ToolExecutionFailureKind.ProcessFailed);

        MultimodalMessage message = ToolResultModelProjection.CreateMessage(result);

        string projected = message.GetPrimaryText();
        Assert.Equal(ToolResultModelProjection.DefaultMaxModelTextChars, projected.Length);
        Assert.StartsWith("Tool execution failed:", projected);
        Assert.EndsWith(new string('Z', 64), projected);
        Assert.Contains("truncated for model context", projected, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(error, result.Error);
    }

    [Fact]
    public void CreateMessage_BoundsFailureFallbackOutput()
    {
        string output = new string('F', ToolResultModelProjection.DefaultMaxModelTextChars + 500);
        ToolResult result = new(
            "call-fallback",
            "fallback.tool",
            false,
            output,
            Error: null,
            FailureKind: ToolExecutionFailureKind.ProcessFailed);

        MultimodalMessage message = ToolResultModelProjection.CreateMessage(result);

        Assert.Equal(ToolResultModelProjection.DefaultMaxModelTextChars, message.GetPrimaryText().Length);
        Assert.Contains("truncated for model context", message.GetPrimaryText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(output, result.Output);
    }

    [Fact]
    public void CreateMessage_UsesExplicitLimitForSelectedFailurePayload()
    {
        string error = new string('E', 100);
        ToolResult result = new(
            "call-explicit",
            "explicit.tool",
            false,
            "fallback",
            Error: error,
            FailureKind: ToolExecutionFailureKind.ProcessFailed);
        ToolDefinition definition = new(
            "explicit.tool",
            "Explicit Tool",
            "Declares a five-character payload limit.",
            ToolRiskLevel.Low,
            MaxOutputChars: 5);

        MultimodalMessage message = ToolResultModelProjection.CreateMessage(result, definition);

        Assert.Equal("Tool execution failed: EEEEE", message.GetPrimaryText());
        Assert.Equal(error, result.Error);
    }

    [Fact]
    public void CreateMessage_PreservesShortTextArtifactsAndToolIdentity()
    {
        ToolExecutionArtifact artifact = new(
            "artifact-1",
            "file",
            "artifact://report",
            "report.txt",
            "text/plain",
            12);
        ToolResult result = new(
            "call-short",
            "short.tool",
            true,
            "short result",
            Artifacts: new[] { artifact });

        MultimodalMessage message = ToolResultModelProjection.CreateMessage(result);

        Assert.Equal("short result", message.GetPrimaryText());
        Assert.Equal("call-short", message.ToolCallId);
        Assert.Equal("short.tool", message.Name);
        ArtifactMessagePart projectedArtifact = Assert.Single(message.Parts.OfType<ArtifactMessagePart>());
        Assert.Equal("artifact-1", projectedArtifact.Artifact.ArtifactId);
    }

    [Fact]
    public async Task NormalizationMiddleware_AppliesExplicitLimitToFailureError()
    {
        ToolExecutionResultNormalizationMiddleware middleware = new();
        ToolExecutionPipelineContext context = CreatePipelineContext(maxOutputChars: 5);

        ToolResult result = await middleware.InvokeAsync(
            context,
            static (_, _) => Task.FromResult(new ToolResult(
                "call-error",
                "error.tool",
                false,
                "fallback",
                Error: "error-too-long",
                FailureKind: ToolExecutionFailureKind.ProcessFailed)));

        Assert.Equal("error", result.Error);
        Assert.True(result.OutputTruncated);
    }

    [Fact]
    public async Task Runtime_BoundsToolResultBeforeTheNextModelSampling()
    {
        string rawOutput = new string('A', 7_000) + new string('Z', 7_000);
        QueueModelClient modelClient = new(new[]
        {
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Running the tool."),
                new[] { new ToolCall("call-runtime", "large.tool", "{}") }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Done."),
                Array.Empty<ToolCall>())
        });
        InMemoryConversationStore conversationStore = new();
        AgentProfile agent = AgentProfile.CreateBasic(
            "projection-agent",
            "Projection Agent",
            "Test model-visible tool output projection.");
        DefaultAgentWorkflowRuntime runtime = new(
            conversationStore,
            new InMemoryThreadStateStore(),
            modelClient,
            new EmptySkillRegistry(),
            new StaticToolCatalog(new[]
            {
                new ToolDefinition(
                    "large.tool",
                    "Large Tool",
                    "Returns a deliberately large result.",
                    ToolRiskLevel.Low)
            }),
            new LargeOutputToolExecutor(rawOutput),
            new InMemoryApprovalStore(),
            new DefaultMemoryContextPipeline(conversationStore));

        AgentRunResult run = await runtime.RunAsync(
            agent,
            new AgentRunRequest(
                "projection-session",
                MultimodalMessageFactory.Text(MessageRole.User, "Run the large tool.")));

        Assert.True(run.IsCompleted);
        Assert.Equal(rawOutput, Assert.Single(run.ToolResults).Output);
        Assert.Equal(2, modelClient.Requests.Count);
        MultimodalMessage toolMessage = Assert.Single(
            modelClient.Requests[1].Messages, message => message.Role == MessageRole.Tool);
        Assert.Equal(ToolResultModelProjection.DefaultMaxModelTextChars, toolMessage.GetPrimaryText().Length);
        Assert.Contains(
            "truncated for model context",
            toolMessage.GetPrimaryText(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Convergence_ProjectedLargeToolResultRemainsACompleteProtocolUnit()
    {
        string canonicalOutput = new string('A', 7_000) + new string('Z', 7_000);
        ToolCall call = new("call-convergence-large", "large.tool", "{}");
        ToolResult canonicalResult = new(call.CallId, call.ToolId, true, canonicalOutput);
        MultimodalMessage assistant = MultimodalMessageFactory.Text(
            MessageRole.Assistant,
            "",
            toolCalls: new[] { call });
        MultimodalMessage projection = ToolResultModelProjection.CreateMessage(canonicalResult);

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            new[]
            {
                MultimodalMessageFactory.Text(MessageRole.User, "run"),
                assistant,
                projection
            },
            targetMessageCount: 1);

        Assert.Equal(new[] { assistant.MessageId, projection.MessageId }, selection.Messages.Select(message => message.MessageId));
        Assert.True(selection.ExceedsTargetMessageCount);
        Assert.Equal(ToolResultModelProjection.DefaultMaxModelTextChars, projection.GetPrimaryText().Length);
        Assert.Equal(canonicalOutput, canonicalResult.Output);
        Assert.False(canonicalResult.OutputTruncated);
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    private static ToolExecutionPipelineContext CreatePipelineContext(int maxOutputChars)
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-error", "Error Agent", "Test error bounds.");
        SessionDescriptor session = new("session-error", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-error",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        return new ToolExecutionPipelineContext(
            new ToolCall("call-error", "error.tool", "{}"),
            new ToolDefinition(
                "error.tool",
                "Error Tool",
                "Returns a long error.",
                ToolRiskLevel.Low,
                MaxOutputChars: maxOutputChars),
            new ToolExecutionContext(session, thread, agent));
    }

    private sealed class QueueModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public QueueModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class LargeOutputToolExecutor : IToolExecutor
    {
        private readonly string _output;

        public LargeOutputToolExecutor(string output)
        {
            _output = output;
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                _output));
        }
    }
}
