using System.Security.Cryptography;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class StageHandoffIntegrityTests
{
    internal static readonly DateTimeOffset Timestamp = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AbsentReport_PreservesTheFrozenCheckpointFieldSequenceAndJson()
    {
        WorkflowCheckpoint checkpoint = Checkpoint();
        // This is the pre-handoff wire sequence, independent of the production identity helper.
        const string legacyCanonical = "[\"workflow-checkpoint-v1\",\"checkpoint\",\"thread\",\"session\",\"agent\",7,4,\"2026-11-22T00:00:00.0000000\\u002B00:00\",\"assistant\",null,{\"a\":\"first\",\"runId\":\"run\",\"z\":\"last\"}]";
        string legacyDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacyCanonical))).ToLowerInvariant();
        Assert.Equal(legacyDigest, ExecutionCheckpointIdentity.Compute(checkpoint));
        string json = JsonSerializer.Serialize(checkpoint);
        Assert.DoesNotContain("StageHandoff", json, StringComparison.Ordinal);
        WorkflowCheckpoint roundTrip = JsonSerializer.Deserialize<WorkflowCheckpoint>(json)!;
        Assert.Null(roundTrip.StageHandoff);
        Assert.Equal(json, JsonSerializer.Serialize(roundTrip));
        Assert.Equal(legacyDigest, ExecutionCheckpointIdentity.Compute(roundTrip));
    }

    [Theory]
    [InlineData("report-id")]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("execution")]
    [InlineData("run")]
    [InlineData("admission")]
    [InlineData("activation")]
    [InlineData("checkpoint")]
    [InlineData("assistant")]
    [InlineData("call")]
    [InlineData("body")]
    [InlineData("prompt")]
    public void EveryReportField_IsBoundByTheAcceptedCheckpointDigest(string field)
    {
        WorkflowCheckpoint checkpoint = Checkpoint() with { StageHandoff = Report() };
        ExecutionStageHandoffReport original = checkpoint.StageHandoff!;
        ExecutionStageHandoffReport altered = field switch
        {
            "report-id" => original with { ReportId = "other" },
            "session" => original with { Scope = original.Scope with { SessionId = "other" } },
            "agent" => original with { Scope = original.Scope with { AgentId = "other" } },
            "execution" => original with { AgentExecutionId = "other" },
            "run" => original with { RunId = "other" },
            "admission" => original with { AdmissionId = "other" },
            "activation" => original with { ActivationId = "other" },
            "checkpoint" => original with { CheckpointId = "other" },
            "assistant" => original with { SourceAssistantMessageId = "other" },
            "call" => original with { SourceToolCallId = "other" },
            "body" => original with { ReportText = "The observed value is 43." },
            "prompt" => original with { ConfirmationPrompt = "Confirm another stage." },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        Assert.NotEqual(ExecutionCheckpointIdentity.Compute(checkpoint),
            ExecutionCheckpointIdentity.Compute(checkpoint with { StageHandoff = altered }));
        Assert.NotEqual(ExecutionCheckpointIdentity.Compute(checkpoint),
            ExecutionCheckpointIdentity.Compute(checkpoint with { StageHandoff = null }));
    }

    [Fact]
    public void ReportId_IsStablePerOriginalSourceAndCannotCrossExecutionScope()
    {
        ExecutionStageHandoffReport report = Report();
        Assert.Equal(report.ReportId, ExecutionStageHandoffIdentity.CreateReportId(report));
        Assert.NotEqual(report.ReportId, ExecutionStageHandoffIdentity.CreateReportId(report with
            { Scope = report.Scope with { SessionId = "other" } }));
        Assert.NotEqual(report.ReportId, ExecutionStageHandoffIdentity.CreateReportId(report with
            { AgentExecutionId = "other" }));
        Assert.NotEqual(report.ReportId, ExecutionStageHandoffIdentity.CreateReportId(report with
            { SourceToolCallId = "other" }));
        Assert.Equal(report.ReportId, ExecutionStageHandoffIdentity.CreateReportId(report with
            { ReportText = "Changed text does not change the source identity; checkpoint digest detects it." }));
        Assert.DoesNotContain(report.ReportText, report.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(report.ConfirmationPrompt, report.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"report\"")]
    [InlineData("{}")]
    [InlineData("{\"reportText\":\"report\"}")]
    [InlineData("{\"confirmationPrompt\":\"Confirm?\"}")]
    [InlineData("{\"reportText\":\" \t\",\"confirmationPrompt\":\"Confirm?\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":\" \"}")]
    [InlineData("{\"reportText\":7,\"confirmationPrompt\":\"Confirm?\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":null}")]
    [InlineData("{\"reportText\":\"report\",\"reportText\":\"other\",\"confirmationPrompt\":\"Confirm?\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":\"Confirm?\",\"confirmationPrompt\":\"Other?\"}")]
    [InlineData("{\"ReportText\":\"report\",\"confirmationPrompt\":\"Confirm?\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":\"Confirm?\",\"approved\":true}")]
    [InlineData("{\"arguments\":{\"reportText\":\"report\",\"confirmationPrompt\":\"Confirm?\"}}")]
    [InlineData("{\"arguments\":\"{\\\"reportText\\\":\\\"report\\\",\\\"confirmationPrompt\\\":\\\"Confirm?\\\"}\"}")]
    public void MalformedOrWrappedReport_IsNeverAccepted(string arguments)
    {
        ToolCall call = new("call", "kernel.submit_stage_report", arguments);
        Assert.False(StageHandoffControlTool.TryParse(call, out _, out _));
    }

    [Fact]
    public void ValidReport_PreservesActualUnicodeBodyAndQuestion()
    {
        const string body = "第一阶段：读取完成。\n合计 42，未写入。";
        const string prompt = "是否进入已约定的下一阶段？";
        ToolCall call = new("call", "kernel.submit_stage_report", JsonSerializer.Serialize(new
            { reportText = body, confirmationPrompt = prompt }));
        Assert.True(StageHandoffControlTool.TryParse(call, out string actualBody, out string actualPrompt));
        Assert.Equal(body, actualBody);
        Assert.Equal(prompt, actualPrompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OversizeUtf8Content_IsRejected(bool body)
    {
        string text = new('界', body ? 65536 / 3 + 1 : 8192 / 3 + 1);
        ToolCall call = new("call", "kernel.submit_stage_report", JsonSerializer.Serialize(new
            { reportText = body ? text : "report", confirmationPrompt = body ? "Confirm?" : text }));
        Assert.False(StageHandoffControlTool.TryParse(call, out _, out _));
    }

    [Fact]
    public void RecordedProtocolCompletion_RequiresOriginalCallNameRoleIdentityAndOnePlainPart()
    {
        ExecutionStageHandoffReport report = Report();
        ToolCall call = new(report.SourceToolCallId, "kernel.submit_stage_report", "{}");
        MultimodalMessage completion = StageHandoffControlTool.CreateCompletion(call, report.ReportId);
        Assert.True(StageHandoffControlTool.IsRecordedCompletion(completion, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with { Role = MessageRole.Assistant }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with { Name = "another.tool" }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with { ToolCallId = "other" }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with { MessageId = "other" }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with { Parts = [] }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(completion with
            { Parts = [.. completion.Parts, new TextMessagePart("approved")] }, report));
        Assert.False(StageHandoffControlTool.IsRecordedCompletion(StageHandoffControlTool.CreateCompletion(call), report));
        Assert.DoesNotContain(report.ReportText, completion.GetPrimaryText(), StringComparison.Ordinal);
        Assert.DoesNotContain(report.ConfirmationPrompt, completion.GetPrimaryText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExactReportQueries_AreReadOnlyAndIdempotentAcrossReopen()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        ExecutionStageHandoffReport report = (await f.StartAsync()).StageHandoff!;
        await f.ReopenAsync();
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        string filesBefore = StoreFileDigests(f.Root);
        string stateBefore = JsonSerializer.Serialize(snapshot);
        for (int index = 0; index < 3; index++)
        {
            AgentExecutionStageHandoffQueryResult query = await f.Kernel.GetAgentExecutionStageHandoffAsync(
                StageHandoffTestFixture.Scope, StageHandoffTestFixture.ExecutionId, snapshot.AcceptedExitReceipt!.ExitReceiptId);
            Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
            Assert.Equal(report, query.Report);
            Assert.Equal(snapshot.Record.Version, query.ExecutionVersion);
        }
        Assert.Equal(stateBefore, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(filesBefore, StoreFileDigests(f.Root));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData("missing-source")]
    [InlineData("changed-source-body")]
    [InlineData("duplicate-source")]
    [InlineData("missing-completion")]
    [InlineData("duplicate-completion")]
    [InlineData("assistant-completion")]
    [InlineData("interleaved-message")]
    public async Task DamagedRawProtocolHistory_CannotBeProjectedAsAConfirmedHandoff(string damage)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        ExecutionStageHandoffReport report = (await f.StartAsync()).StageHandoff!;
        AgentExecutionSnapshot before = await f.CurrentAsync();
        // Fault injection is restricted to this test's generated isolated store.
        string path = Assert.Single(Directory.GetFiles(f.Root, "messages.json", SearchOption.AllDirectories));
        JsonArray history = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
        JsonNode source = history.Single(n => n!["MessageId"]!.GetValue<string>() == report.SourceAssistantMessageId)!;
        JsonNode completion = history.Single(n => n!["ToolCallId"]?.GetValue<string>() == report.SourceToolCallId)!;
        switch (damage)
        {
            case "missing-source": history.Remove(source); break;
            case "changed-source-body":
                source["ToolCalls"]![0]!["ArgumentsJson"] = JsonSerializer.Serialize(new
                    { reportText = "Different actual report", confirmationPrompt = report.ConfirmationPrompt });
                break;
            case "duplicate-source":
                JsonNode sourceCopy = source.DeepClone();
                sourceCopy["MessageId"] = "duplicate-source";
                history.Add(sourceCopy);
                break;
            case "missing-completion": history.Remove(completion); break;
            case "duplicate-completion":
                JsonNode completionCopy = completion.DeepClone();
                completionCopy["MessageId"] = "duplicate-completion";
                history.Add(completionCopy);
                break;
            case "assistant-completion": completion["Role"] = JsonSerializer.SerializeToNode(MessageRole.Assistant); break;
            case "interleaved-message":
                JsonNode interleaved = source.DeepClone();
                interleaved["MessageId"] = "interleaved-message";
                interleaved["ToolCalls"] = null;
                history.Insert(history.IndexOf(source) + 1, interleaved);
                break;
        }
        await File.WriteAllTextAsync(path, history.ToJsonString());
        string damagedFiles = StoreFileDigests(f.Root);

        AgentExecutionStageHandoffQueryResult query = await f.Kernel.GetAgentExecutionStageHandoffAsync(
            StageHandoffTestFixture.Scope, StageHandoffTestFixture.ExecutionId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.Conflict, query.Disposition);
        Assert.Null(query.Report);
        Assert.Contains("stage_handoff.binding_unverified", query.Issues!);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(damagedFiles, StoreFileDigests(f.Root));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task AcceptedCheckpointWhileOriginalJobStillHasLease_IsNotYetPublishable()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionBoundaryCoordinator!.ManagedExitStageObserver = async stage =>
        {
            if (stage == "Committed")
            {
                committed.TrySetResult();
                await release.Task;
            }
        };
        Task<AgentRunResult> running = f.StartAsync();
        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot snapshot = await f.CurrentAsync();
            Assert.NotNull(snapshot.AcceptedExitReceipt?.CheckpointBinding);
            AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
            Assert.NotNull(job.LeaseUntilUtc);
            Assert.Equal(AgentRunJobStatus.Running, job.Status);
            AgentExecutionStageHandoffQueryResult query = await f.Kernel.GetAgentExecutionStageHandoffAsync(
                StageHandoffTestFixture.Scope, StageHandoffTestFixture.ExecutionId);
            Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
            Assert.Equal(1, f.Model.Calls);
            Assert.Equal(0, f.Tool.Calls);
        }
        finally { release.TrySetResult(); }
        AgentRunResult result = await running.WaitAsync(TimeSpan.FromSeconds(15));
        AgentExecutionStageHandoffQueryResult settled = await f.Kernel.GetAgentExecutionStageHandoffAsync(
            StageHandoffTestFixture.Scope, StageHandoffTestFixture.ExecutionId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, settled.Disposition);
        Assert.Equal(result.StageHandoff, settled.Report);
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("checkpoint")]
    [InlineData("binding")]
    public async Task InterruptedPublication_DoesNotYieldReportOrReplayOriginalModel(string stage)
    {
        StagePublicationFaultProxy? fault = null;
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(wrapStore: inner =>
        {
            IStagePublicationFaultStore view = DispatchProxy.Create<IStagePublicationFaultStore, StagePublicationFaultProxy>();
            fault = (StagePublicationFaultProxy)(object)view;
            fault.Inner = inner;
            fault.Stage = stage;
            return view;
        });
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Start);
        StageHandoffTestFixture.AssertSubmitted(submitted.Disposition, submitted.Issues);
        await fault!.Triggered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        AgentRunJobDescriptor job;
        do
        {
            job = Assert.IsType<AgentRunJobDescriptor>(await ((IAgentRunJobStore)f.Store).GetAsync(submitted.Job!.JobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null) break;
            await Task.Delay(10, timeout.Token);
        } while (true);
        Assert.Equal(AgentRunJobStatus.Failed, job.Status);
        Assert.NotNull(job.Error);
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        Assert.DoesNotContain(snapshot.ExitReceipts, e => e.Classification == ExecutionExitClassification.Returned);
        Assert.NotEqual(ExecutionAdmissionPhase.Closed, snapshot.Admission!.Phase);
        Assert.Equal(stage == "completion" ? 0 : 1,
            (await f.HistoryAsync()).Count(m => m.Role == MessageRole.Tool && m.Name == StageHandoffTestFixture.ControlToolId));
        if (stage != "completion")
        {
            Assert.NotNull(fault.CheckpointId);
            WorkflowCheckpoint? stored = await f.Kernel.ThreadStateStore.GetCheckpointAsync(fault.CheckpointId!);
            if (stage == "checkpoint") Assert.Null(stored);
            else Assert.NotNull(stored?.StageHandoff);
        }
        AgentExecutionStageHandoffQueryResult query = await f.Kernel.GetAgentExecutionStageHandoffAsync(
            StageHandoffTestFixture.Scope, StageHandoffTestFixture.ExecutionId);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Null(query.Report);
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.True(retry.Job is null || retry.Job.JobId == submitted.Job!.JobId);
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, fault.HitCount);
    }

    public interface IStagePublicationFaultStore : IAgentRuntimeStore, IToolExecutionStateStore,
        IAgentExecutionVerificationFeedbackStore, IAgentExecutionJobBoundaryStore, IAgentExecutionExternalInputStore { }

    // One proxy preserves the original joint-store identity; no production test hook is needed.
    public class StagePublicationFaultProxy : DispatchProxy
    {
        internal IAgentRuntimeStore Inner { get; set; } = null!;
        internal string Stage { get; set; } = string.Empty;
        internal string? CheckpointId { get; private set; }
        internal int HitCount { get; private set; }
        internal TaskCompletionSource Triggered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            bool inject = Stage == "completion" && targetMethod!.Name == nameof(IConversationStore.AppendMessageAsync) &&
                args is { Length: > 1 } && args[1] is MultimodalMessage
                    { Role: MessageRole.Tool, Name: StageHandoffTestFixture.ControlToolId };
            if (targetMethod!.Name == nameof(IThreadStateStore.SaveCheckpointAsync) && args?[0] is WorkflowCheckpoint { StageHandoff: not null } checkpoint)
            {
                CheckpointId = checkpoint.CheckpointId;
                inject |= Stage == "checkpoint";
            }
            if (Stage == "binding" && targetMethod.Name == nameof(IAgentExecutionBoundaryStore.RegisterAuthorityReferencesAsync) &&
                args?[0] is ExecutionAuthorityRegistrationRequest registration &&
                registration.CheckpointBinding is { } binding && binding.CheckpointId == CheckpointId)
                inject = true;
            if (inject)
            {
                HitCount++;
                Triggered.TrySetResult();
                throw new IOException("Synthetic stage publication interruption.");
            }
            try { return targetMethod.Invoke(Inner, args); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }

    private static string StoreFileDigests(string root) => JsonSerializer.Serialize(
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".json" or ".txt")
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new { Path = Path.GetRelativePath(root, path), Hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }));

    internal static WorkflowCheckpoint Checkpoint() => new("checkpoint", "thread", "session", "agent", 7,
        WorkflowCheckpointKind.Completed, Timestamp, "assistant", Metadata: new Dictionary<string, string>
        { ["z"] = "last", ["runId"] = "run", ["a"] = "first" });

    internal static ExecutionStageHandoffReport Report()
    {
        ExecutionStageHandoffReport report = new("", new("session", "agent"), "execution", "run", "admission",
            "activation", "checkpoint", "assistant", "call", "The observed value is 42.", "Confirm the next agreed stage?");
        return report with { ReportId = ExecutionStageHandoffIdentity.CreateReportId(report) };
    }
}
