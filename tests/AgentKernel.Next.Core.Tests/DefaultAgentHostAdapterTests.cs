using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class DefaultAgentHostAdapterTests
{
    [Fact]
    public void ToRunRequest_ConvertsHostInputToMultimodalMessage()
    {
        DefaultAgentHostAdapter adapter = new();

        AgentRunRequest request = adapter.ToRunRequest(new AgentHostTurnInput(
            "session-host",
            "analyze these inputs",
            "thread-host",
            "user",
            new[]
            {
                new AgentHostAttachment(
                    AgentHostAttachmentKind.Image,
                    Name: "screen.png",
                    MimeType: "image/png",
                    Data: new byte[] { 1, 2, 3 }),
                new AgentHostAttachment(
                    AgentHostAttachmentKind.File,
                    Name: "log.txt",
                    Uri: "C:/logs/build.log",
                    Text: "build log"),
                new AgentHostAttachment(
                    AgentHostAttachmentKind.Artifact,
                    Artifact: new ArtifactRef("artifact-1", "artifact://artifact-1", "log")),
                new AgentHostAttachment(
                    AgentHostAttachmentKind.StructuredData,
                    MimeType: "application/json",
                    Text: "{\"ok\":true}"),
                new AgentHostAttachment(
                    AgentHostAttachmentKind.Audio,
                    Name: "voice.wav",
                    MimeType: "audio/wav",
                    Data: new byte[] { 4, 5 })
            },
            new Dictionary<string, string>
            {
                ["source"] = "test"
            }));

        Assert.Equal("session-host", request.SessionId);
        Assert.Equal("thread-host", request.ThreadId);
        Assert.Equal("test", request.Metadata?["source"]);
        Assert.Equal(MessageRole.User, request.UserMessage.Role);
        Assert.Equal("user", request.UserMessage.Name);
        Assert.IsType<TextMessagePart>(request.UserMessage.Parts[0]);
        Assert.IsType<ImageMessagePart>(request.UserMessage.Parts[1]);
        Assert.IsType<FileReferenceMessagePart>(request.UserMessage.Parts[2]);
        Assert.IsType<ArtifactMessagePart>(request.UserMessage.Parts[3]);
        Assert.IsType<StructuredDataMessagePart>(request.UserMessage.Parts[4]);
        Assert.IsType<BinaryMessagePart>(request.UserMessage.Parts[5]);
    }

    [Fact]
    public void ToApprovalResumeRequest_OmitsUserMessage_WhenNoHostContentIsProvided()
    {
        DefaultAgentHostAdapter adapter = new();

        ApprovalResumeRequest request = adapter.ToApprovalResumeRequest(new AgentHostApprovalResumeInput(
            "session-host",
            "thread-host",
            "approval-host",
            ApprovalDecisionKind.Approved));

        Assert.Equal("session-host", request.SessionId);
        Assert.Equal("thread-host", request.ThreadId);
        Assert.Equal("approval-host", request.ApprovalId);
        Assert.Equal(ApprovalDecisionKind.Approved, request.Decision);
        Assert.Null(request.UserMessage);
    }

    [Fact]
    public void ToRunRequest_RejectsEmptyHostInput()
    {
        DefaultAgentHostAdapter adapter = new();

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => adapter.ToRunRequest(new AgentHostTurnInput("session-empty")));

        Assert.Contains("text or at least one attachment", exception.Message);
    }

    [Fact]
    public async Task AgentKernel_RunAsync_AcceptsHostTurnInput()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-host", "Host", "Test agent."),
            new AgentHostTurnInput(
                "session-host-run",
                "hello from host"));

        Assert.True(result.IsCompleted);
        Assert.Equal("host input received", result.AssistantMessage?.GetPrimaryText());
    }

    private sealed class FakeModelClient : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("hello from host", request.Messages.Last().GetPrimaryText());
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "host input received"),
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
            throw new NotSupportedException();
        }
    }
}
