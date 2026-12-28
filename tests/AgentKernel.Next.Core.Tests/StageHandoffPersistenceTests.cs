using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class StageHandoffPersistenceTests
{
    [Theory]
    [InlineData("memory", false)]
    [InlineData("memory", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("file", false)]
    [InlineData("file", true)]
    public async Task CheckpointAndJobResult_RoundTripOneReportAuthority_WithoutClaimingCompletion(string backend, bool hasReport)
    {
        string root = Path.Combine(Path.GetTempPath(), "stage-handoff-persistence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            IAgentRuntimeStore first = Open(backend, root);
            AgentProfile agent = AgentProfile.CreateBasic("agent", "Agent", "Preserve the goal.");
            SessionDescriptor session = await first.GetOrCreateSessionAsync("session", agent);
            ConversationThread thread = await first.GetOrCreateAsync(session, "thread");
            WorkflowCheckpoint checkpoint = StageHandoffIntegrityTests.Checkpoint() with
                { StageHandoff = hasReport ? StageHandoffIntegrityTests.Report() : null };
            await first.SaveCheckpointAsync(checkpoint);
            string expectedDigest = ExecutionCheckpointIdentity.Compute(checkpoint);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentRunRequest request = new(session.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Read and report."),
                thread.ThreadId, Options: new("run"));
            AgentRunJobDescriptor job = new("run", AgentRunJobKind.Run, AgentRunJobStatus.Queued,
                agent.AgentId, session.SessionId, thread.ThreadId, now);
            Assert.True(await first.CreateAsync(job, new("run", AgentRunJobKind.Run, agent, request)));
            AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(
                await first.TryAcquireAsync(job.JobId, "synthetic-worker", TimeSpan.FromMinutes(5), now));
            AgentRunResult result = new(session, thread, null, [], null, checkpoint, false)
            {
                GoalContinuity = new(GoalContinuityStopReason.NeedHumanInput, "stage_handoff.awaiting_confirmation", 0)
            };
            Assert.NotNull(await first.TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity.FromDescriptor(acquired),
                acquired with { Status = AgentRunJobStatus.Completed, CompletedAtUtc = now.AddSeconds(1) },
                result, now.AddSeconds(1)));

            IAgentRuntimeStore reopened = backend == "memory" ? first : Open(backend, root);
            WorkflowCheckpoint restored = Assert.IsType<WorkflowCheckpoint>(await reopened.GetCheckpointAsync(checkpoint.CheckpointId));
            AgentRunResult restoredResult = Assert.IsType<AgentRunResult>(await reopened.GetResultAsync(job.JobId));
            Assert.Equal(checkpoint.StageHandoff, restored.StageHandoff);
            Assert.Equal(expectedDigest, ExecutionCheckpointIdentity.Compute(restored));
            Assert.Equal(checkpoint.StageHandoff, restoredResult.StageHandoff);
            Assert.Same(restoredResult.Checkpoint!.StageHandoff, restoredResult.StageHandoff);
            Assert.Equal(expectedDigest, ExecutionCheckpointIdentity.Compute(restoredResult.Checkpoint!));
            Assert.False(restoredResult.IsCompleted);
            Assert.Null(restoredResult.PendingApproval);
            Assert.Null(restoredResult.PendingExternalInput);
            Assert.Empty(restoredResult.ToolResults);
            Assert.Equal(GoalContinuityStopReason.NeedHumanInput, restoredResult.GoalContinuity?.StopReason);

            using JsonDocument serialized = JsonDocument.Parse(JsonSerializer.Serialize(restoredResult));
            Assert.False(serialized.RootElement.TryGetProperty("StageHandoff", out _));
            Assert.Equal(hasReport, serialized.RootElement.GetProperty("Checkpoint").TryGetProperty("StageHandoff", out _));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static IAgentRuntimeStore Open(string backend, string root) => backend switch
    {
        "memory" => new InMemoryAgentRuntimeStore(),
        "sqlite" => new SqliteAgentStore(Path.Combine(root, "kernel.db")),
        "file" => new FileSystemAgentStore(Path.Combine(root, "files")),
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };
}
