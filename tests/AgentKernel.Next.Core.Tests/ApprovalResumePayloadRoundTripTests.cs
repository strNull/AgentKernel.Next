using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ApprovalResumePayloadRoundTripTests
{
    [Theory]
    [InlineData("file", ApprovalDecisionKind.Approved)]
    [InlineData("file", ApprovalDecisionKind.Rejected)]
    [InlineData("file", ApprovalDecisionKind.Cancelled)]
    [InlineData("sqlite", ApprovalDecisionKind.Approved)]
    [InlineData("sqlite", ApprovalDecisionKind.Rejected)]
    [InlineData("sqlite", ApprovalDecisionKind.Cancelled)]
    public async Task ReopenPreservesEveryRequestAndFenceField(string backend, ApprovalDecisionKind decision)
    {
        string root = Path.Combine(Path.GetTempPath(), "approval-payload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            IAgentRunJobStore Open() => backend == "sqlite"
                ? new SqliteAgentStore(Path.Combine(root, "kernel.db"))
                : new FileSystemAgentStore(root);
            // Serialization sentinel: all fields are populated, not a runnable admission.
            AgentExecutionActivationFence fence = new("execution", "admission", 17, 23,
                "run", "activation", "payload-identity", "thread", ExecutionActivationKind.ApprovalResume, "approval")
            { ContinuationRequestId = "continuation", StartRequestId = "start-marker" };
            MultimodalMessage message = new("message", MessageRole.User,
                [new TextMessagePart("确认 蓝桥9274-今晚吃面"),
                 new ImageMessagePart("image/png", [1, 2, 3], "image"),
                 new BinaryMessagePart("application/octet-stream", [4, 5], "binary", "description"),
                 new FileReferenceMessagePart("test-only-path", "file"),
                 new StructuredDataMessagePart("application/json", "{\"count\":1}"),
                 new ArtifactMessagePart(new("artifact", "test:artifact", "test", "display", "text/plain", 7), "artifact")],
                DateTimeOffset.Parse("2026-09-01T01:02:03+00:00"), "user-name", "call-id",
                [new ToolCall("call", "tool", "{}", "reason")]);
            ApprovalResumeRequest request = new("session", "thread", "approval", decision, "comment", message)
            { ExecutionAdmission = fence };
            AgentRunJobPayload original = new("job", AgentRunJobKind.ResumeApproval,
                AgentProfile.CreateBasic("agent", "Agent", "system"), ApprovalResumeRequest: request,
                Metadata: new Dictionary<string, string> { ["test"] = "value" });
            AgentRunJobDescriptor job = new("job", AgentRunJobKind.ResumeApproval, AgentRunJobStatus.Queued,
                "agent", "session", "thread", DateTimeOffset.UtcNow);
            Assert.True(await Open().CreateAsync(job, original));
            AgentRunJobPayload actual = Assert.IsType<AgentRunJobPayload>(await Open().GetPayloadAsync("job"));
            Assert.Equal(fence, actual.ApprovalResumeRequest!.ExecutionAdmission);
            Assert.Equal(JsonSerializer.Serialize(new ExecutionContinuationPayload("request", original)),
                JsonSerializer.Serialize(new ExecutionContinuationPayload("request", actual)));
            // The continuation snapshot uses a separate polymorphic payload codec.
            ExecutionContinuationPayload snapshot = JsonSerializer.Deserialize<ExecutionContinuationPayload>(
                JsonSerializer.Serialize(new ExecutionContinuationPayload("request", original)))!;
            Assert.Equal(fence, snapshot.Payload.ApprovalResumeRequest!.ExecutionAdmission);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
