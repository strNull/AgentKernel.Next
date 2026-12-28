using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;
using static AgentKernel.Next.Core.Tests.ManagedExternalInputTestFixture;

namespace AgentKernel.Next.Core.Tests;

public sealed class ManagedExternalInputRuntimeTests
{
    [Theory]
    [InlineData("Reserved", "Ready", 1)]
    [InlineData("Ready", "Activated", 1)]
    [InlineData("Reserved", "Ready", 2)]
    [InlineData("Ready", "Activated", 2)]
    public async Task ExactInput_PreflightSeesPeerAdvance_ReportsReadOnlyReentry(string staleAt, string advanceTo, int pauseRead)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        var view = System.Reflection.DispatchProxy.Create<IAdmissionReadView, AdmissionReadProxy>();
        var barrier = (AdmissionReadProxy)(object)view;
        barrier.Inner = new FileSystemAgentStore(f.Root);
        await using AgentKernel slow = await AgentKernelBuilder.Create().WithRuntimeStore(view)
            .WithModelClient(f.Model).WithToolExecutor(f.Tool)
            .WithExternalInputStore(new InMemoryExternalInputStore())
            .WithToolCatalog(new StaticToolCatalog([
                new(LowToolId, "Inspect", "Synthetic observation", ToolRiskLevel.Low, SideEffectKind: ToolSideEffectKind.None),
                new(HighToolId, "Change", "Synthetic operation", ToolRiskLevel.High)])).BuildAsync();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.ExecutionContinuationCoordinator!.Observer = stage =>
        {
            if (stage.ToString() == staleAt) barrier.ReadsUntilPause = pauseRead;
            return Task.CompletedTask;
        };
        f.Kernel.ExecutionContinuationCoordinator!.Observer = async stage =>
        {
            if (stage.ToString() == advanceTo) { reached.TrySetResult(); await release.Task; }
        };
        Task<AgentExecutionContinuationResult> stale = slow.ContinueAgentExecutionAsync(request);
        Task<AgentExecutionContinuationResult>? leader = null;
        try
        {
            await barrier.Read.Task.WaitAsync(TimeSpan.FromSeconds(15));
            leader = f.Kernel.ContinueAgentExecutionAsync(request);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            string before = JsonSerializer.Serialize(await f.CurrentAsync());
            barrier.Release.TrySetResult();
            var result = await stale.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(Assert.Single((await f.CurrentAsync()).Continuations).Plan, result.Request!.Plan);
            Assert.Null(result.Job);
            Assert.True(result.Disposition == AgentExecutionContinuationDisposition.Unknown,
                $"{result.Disposition}: {string.Join(",", result.Issues)}");
            Assert.Equal("continuation.explicit_reentry_required", Assert.Single(result.Issues));
            Assert.Single(await f.JobsAsync());
        }
        finally
        {
            barrier.Release.TrySetResult();
            release.TrySetResult();
            if (leader is not null)
            {
                var delivered = await leader;
                AssertSubmitted(delivered.Disposition, delivered.Issues);
                await f.WaitForExitAsync(delivered.Job!.JobId);
            }
        }
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single((await f.CurrentAsync()).Continuations);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    public interface IAdmissionReadView : IAgentRuntimeStore, IToolExecutionStateStore,
        IAgentExecutionIterationBudgetStore, IAgentExecutionJobBoundaryStore, IAgentExecutionExternalInputStore { }

    public class AdmissionReadProxy : System.Reflection.DispatchProxy
    {
        internal FileSystemAgentStore Inner { get; set; } = null!;
        internal int ReadsUntilPause { get; set; }
        internal bool HideJobPayload { get; set; }
        internal TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (HideJobPayload && method!.Name == nameof(IAgentRunJobStore.GetPayloadAsync))
                return Task.FromResult<AgentRunJobPayload?>(null);
            object? value = method!.Invoke(Inner, args);
            if (value is Task<AgentExecutionSnapshot?> read && ReadsUntilPause > 0 && --ReadsUntilPause == 0)
                return PauseAfterReadAsync(read);
            return value;
        }

        private async Task<AgentExecutionSnapshot?> PauseAfterReadAsync(Task<AgentExecutionSnapshot?> read)
        {
            var snapshot = await read;
            Read.TrySetResult();
            await Release.Task;
            return snapshot;
        }
    }

    [Theory]
    [InlineData("Bound", false, false)]
    [InlineData("Bound", true, false)]
    [InlineData("Bound", true, true)]
    [InlineData("Activated", true, false)]
    public async Task ExactInput_ReadOnlyObservationRequiresFullJobProof(string stopAt, bool peer, bool partial)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        f.Model.HoldAtIndex = 2;
        var request = await f.RequestAsync();
        var view = System.Reflection.DispatchProxy.Create<IAdmissionReadView, AdmissionReadProxy>();
        var barrier = (AdmissionReadProxy)(object)view;
        barrier.Inner = new FileSystemAgentStore(f.Root);
        await using AgentKernel slow = await AgentKernelBuilder.Create().WithRuntimeStore(view)
            .WithModelClient(f.Model).WithToolExecutor(f.Tool)
            .WithExternalInputStore(new InMemoryExternalInputStore())
            .WithToolCatalog(new StaticToolCatalog([
                new(LowToolId, "Inspect", "Synthetic observation", ToolRiskLevel.Low, SideEffectKind: ToolSideEffectKind.None),
                new(HighToolId, "Change", "Synthetic operation", ToolRiskLevel.High)])).BuildAsync();
        AgentExecutionContinuationResult? winner = null;
        string? before = null;
        slow.ExecutionContinuationCoordinator!.Observer = async stage =>
        {
            if (stage.ToString() != stopAt) return;
            if (peer)
            {
                winner = await f.Kernel.ContinueAgentExecutionAsync(request);
                AssertSubmitted(winner.Disposition, winner.Issues);
                await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            // Without a peer make even the prior Job payload unavailable to the early proof.
            barrier.HideJobPayload = partial || !peer;
            before = JsonSerializer.Serialize(await f.CurrentAsync());
        };
        try
        {
            var result = await slow.ContinueAgentExecutionAsync(request);
            var snapshot = await f.CurrentAsync();
            Assert.Equal(before, JsonSerializer.Serialize(snapshot));
            Assert.Equal(Assert.Single(snapshot.Continuations).Plan, result.Request!.Plan);
            if (peer && !partial)
            {
                AssertSubmitted(result.Disposition, result.Issues);
                Assert.Equal(winner!.Job!.JobId, result.Job!.JobId);
            }
            else
            {
                Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
                Assert.Null(result.Job);
                Assert.Equal(peer ? "continuation.job_incomplete" : "continuation.delivery_unproven", Assert.Single(result.Issues));
            }
            Assert.Equal(peer ? 2 : 1, (await f.JobsAsync()).Count);
            Assert.Equal(peer ? 3 : 2, f.Model.Calls);
            Assert.Equal(1, f.Tool.Calls);
        }
        finally
        {
            f.Model.Release.TrySetResult();
            if (winner?.Job is { } delivery) await f.WaitForExitAsync(delivery.JobId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactInput_ExecutionPublicationRespectsReaderSharing(bool shareDelete)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        var request = await f.RequestAsync();
        string path = Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Root, "agent-executions"), "*.json"));
        byte[] prior = await File.ReadAllBytesAsync(path);
        var sharing = shareDelete ? FileShare.ReadWrite | FileShare.Delete : FileShare.ReadWrite;
        await using (FileStream reader = new(path, FileMode.Open, FileAccess.Read, sharing))
        {
            var result = await f.Kernel.ContinueAgentExecutionAsync(request);
            if (!shareDelete && OperatingSystem.IsWindows())
            {
                // The binding store reports a failed commit as a conflict. No owner exists.
                Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
                Assert.Equal("continuation.bind_conflict", Assert.Single(result.Issues));
                Assert.Null(result.Request);
                Assert.Null(result.Job);
                Assert.Equal(prior, await File.ReadAllBytesAsync(path));
                Assert.Empty((await f.CurrentAsync()).Continuations);
                Assert.Single(await f.JobsAsync());
                Assert.Equal(2, f.Model.Calls);
            }
            else
            {
                AssertSubmitted(result.Disposition, result.Issues);
                await f.WaitForExitAsync(result.Job!.JobId);
                Assert.Single((await f.CurrentAsync()).Continuations);
                Assert.Equal(2, (await f.JobsAsync()).Count);
                Assert.Equal(3, f.Model.Calls);
            }
            using MemoryStream copy = new();
            await reader.CopyToAsync(copy);
            Assert.Equal(prior, copy.ToArray());
        }
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealManagedWait_ProducesDurableInputAndWaitingJob_WithoutInputOrToolAuthorityCopies(bool ordinaryCompanion)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(ordinaryCompanion: ordinaryCompanion);
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        AgentRunJobDescriptor job = Assert.Single(await f.JobsAsync());
        ManagedExternalInputRecord input = await f.PendingAsync();

        Assert.Equal(ExecutionAdmissionPhase.Yielded, waiting.Admission!.Phase);
        Assert.Equal(ExecutionExitClassification.WaitingForHumanInput, waiting.AcceptedExitReceipt!.Classification);
        Assert.Equal(new(ExecutionControlReferenceKind.ExternalInput, input.Request.RequestId), waiting.AcceptedExitReceipt.ControlReference);
        Assert.Equal(input.CheckpointDigest, waiting.AcceptedExitReceipt.CheckpointBinding!.CanonicalDigest);
        Assert.Equal(input.Request.RunId, waiting.Admission.RunId);
        Assert.Equal(input.SourceActivationId, waiting.Admission.ActivationReceipt!.ActivationId);
        Assert.All(waiting.Admission.Boundary!.WorkItems, item => Assert.Equal(ExecutionWorkOutcome.Settled, item.Outcome));
        Assert.Null(job.LeaseUntilUtc);
        Assert.Null(job.NextAttemptAtUtc);
        Assert.Empty(await f.OrdinaryInputs.QueryRequestsAsync(new()));
        Assert.Equal(2, f.Model.Calls);
        Assert.All(f.Model.Requests, request => Assert.Contains(request.AvailableTools,
            tool => tool.ToolId == "kernel.request_external_input"));
        Assert.Equal(1, f.Tool.Calls);
        ToolExecutionState observed = Assert.Single(await f.Effects.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, observed.EffectKnowledge);
        Assert.Equal(LowToolId, observed.Preparation.ToolId);
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.Role == MessageRole.Tool && message.ToolCallId == input.Request.SourceToolCallId);

        string before = JsonSerializer.Serialize(waiting);
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        AgentExecutionExternalInputQueryResult query = await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId);
        Assert.Equal(AgentExecutionExternalInputDisposition.Pending, query.Disposition);
        Assert.Equal(waiting.Record.Version, query.ExecutionVersion);
        Assert.Equal(waiting.AcceptedExitReceipt.ExitReceiptId, query.PredecessorExitReceiptId);
        Assert.Equal(input.RequestIdentity, query.Input!.RequestIdentity);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitInput_ContinuesOriginalRunAtNextIteration_WithDistinctJobAndOneProtocolPair(bool ordinaryCompanion)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(ordinaryCompanion: ordinaryCompanion);
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        AgentExecutionContinuationResult submitted = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        Assert.NotEqual(f.LastJobId, submitted.Job!.JobId);
        Assert.Equal(AgentRunJobKind.ResumeExternalInput, submitted.Job.Kind);
        Assert.Equal(waiting.Admission!.RunId, submitted.Request!.Plan.RunId);
        Assert.NotEqual(waiting.Admission.ActivationReceipt!.ActivationId, submitted.Request.Plan.ActivationId);

        Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(submitted.Job.JobId)).Status);
        AgentExecutionSnapshot finished = await f.CurrentAsync();
        Assert.Equal(ExecutionExitClassification.Returned, finished.AcceptedExitReceipt!.Classification);
        Assert.Equal(waiting.Admission.RunId, finished.Admission!.RunId);
        Assert.Single(finished.References.RunIds);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.Effects.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        ModelCompletionRequest resumed = f.Model.Requests.Last();
        Assert.Equal(2, resumed.Iteration);
        Assert.Equal(WorkflowCheckpointKind.ExternalInputReceived, resumed.Checkpoint!.Kind);
        ProviderMessageProtocol.Validate(resumed.Messages);
        ManagedExternalInputRecord input = Assert.Single(finished.ManagedExternalInputs!.Requests);
        Assert.True(input.Response!.InputApplied);
        AssertPair(resumed.Messages, input);
        AssertPair(await f.HistoryAsync(), input);
        Assert.Equal(AgentExecutionExternalInputDisposition.Accepted,
            (await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId, input.Request.RequestId)).Disposition);
        Assert.Equal(AgentExecutionLifecycleState.Active, finished.Record.LifecycleState);
        Assert.Null(finished.Terminalization);
    }

    [Fact]
    public async Task ResumedRequest_UsesMatchingProviderSnapshotAndWire_WithOriginalCallId()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationResult submitted = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        await f.WaitForExitAsync(submitted.Job!.JobId);
        ModelCompletionRequest resumed = f.Model.Requests.Last();
        ManagedExternalInputRecord input = Assert.Single((await f.CurrentAsync()).ManagedExternalInputs!.Requests);
        CaptureHandler handler = new();
        using HttpClient http = new(handler);
        OpenAiCompatibleModelClient provider = new(
            new(new Uri("https://managed-input.invalid/v1/chat/completions"), "synthetic-model", "unused-test-key"), http);
        ModelInputSnapshot snapshot = provider.CreateInputSnapshot(resumed);
        await provider.CompleteAsync(resumed);
        using JsonDocument wire = JsonDocument.Parse(handler.Body);
        JsonElement[] messages = wire.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        int declaration = Array.FindIndex(messages, m => m.TryGetProperty("tool_calls", out JsonElement calls) &&
            calls.EnumerateArray().Any(c => c.GetProperty("id").GetString() == input.Request.SourceToolCallId));
        Assert.True(declaration >= 0);
        Assert.Equal("tool", messages[declaration + 1].GetProperty("role").GetString());
        Assert.Equal(input.Request.SourceToolCallId, messages[declaration + 1].GetProperty("tool_call_id").GetString());
        Assert.Equal("user", messages[declaration + 2].GetProperty("role").GetString());
        Assert.Equal(input.Response!.Submission.Text, messages[declaration + 2].GetProperty("content").GetString());
        Assert.Single(messages, m => m.TryGetProperty("tool_call_id", out JsonElement id) &&
            id.GetString() == input.Request.SourceToolCallId);
        ModelInputComponentSnapshot[] components = snapshot.Components.Where(c => c.Kind == ModelInputComponentKind.Message).ToArray();
        Assert.Equal(messages.Length, components.Length);
        for (int i = 0; i < messages.Length; i++)
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messages[i].GetRawText()))).ToLowerInvariant(),
                components[i].Fingerprint);
    }

    [Fact]
    public async Task SameRequestWhileModelIsRunning_ReturnsSameJobWithoutNewAdmissionOrToolReplay()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        f.Model.HoldAtIndex = 2;
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(first.Disposition, first.Issues);
        try
        {
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot before = await f.CurrentAsync();
            AgentRunJobDescriptor job = (await f.Jobs.GetAsync(first.Job!.JobId))!;
            f.Kernel.ExecutionContinuationCoordinator!.Observer = _ => throw new InvalidOperationException("Exact retry must not advance.");
            AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
            AssertSubmitted(retry.Disposition, retry.Issues);
            AgentExecutionContinuationResult diagnosis = await f.Kernel.DiagnoseAgentExecutionContinuationAsync(Scope, ExecutionId, request.ContinuationRequestId);
            AssertSubmitted(diagnosis.Disposition, diagnosis.Issues);
            Assert.Equal(first.Request!.Plan, retry.Request!.Plan);
            Assert.Equal(job.JobId, retry.Job!.JobId);
            Assert.Equal(job.OwnerId, retry.Job.OwnerId);
            Assert.Equal(job.Attempt, retry.Job.Attempt);
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(2, (await f.JobsAsync()).Count);
            Assert.Equal(1, f.Tool.Calls);
            Assert.Equal(3, f.Model.Calls);
        }
        finally { f.Model.Release.TrySetResult(); }
        await f.WaitForExitAsync(first.Job!.JobId);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("execution")]
    [InlineData("request")]
    [InlineData("checkpoint")]
    [InlineData("digest")]
    [InlineData("call")]
    public async Task ForeignOrStaleInputIdentity_IsRejectedBeforeConsumption(string changed)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationRequest original = await f.RequestAsync();
        AgentExecutionContinuationRequest request = changed switch
        {
            "version" => original with { ExpectedExecutionVersion = original.ExpectedExecutionVersion - 1 },
            "session" => original with { Scope = Scope with { SessionId = "foreign" } },
            "agent" => original with { Scope = Scope with { AgentId = "foreign" } },
            "execution" => original with { AgentExecutionId = "foreign" },
            "request" => original with { ExternalInput = original.ExternalInput! with { RequestId = "foreign" } },
            "checkpoint" => original with { ExternalInput = original.ExternalInput! with { CheckpointId = "foreign" } },
            "digest" => original with { ExternalInput = original.ExternalInput! with { CheckpointDigest = "sha256:" + new string('a', 64) } },
            _ => original with { ExternalInput = original.ExternalInput! with { SourceToolCallId = "foreign" } }
        };
        string before = JsonSerializer.Serialize(await f.CurrentAsync());
        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null((await f.PendingAsync()).Response);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task DifferentRequestOrChangedPayload_CannotReplaceAcceptedResponse()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        f.Model.HoldAtIndex = 2;
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(first.Disposition, first.Issues);
        try
        {
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            string before = JsonSerializer.Serialize(await f.CurrentAsync());
            foreach (AgentExecutionContinuationRequest rival in new[]
            {
                request with { ContinuationRequestId = "another-response" },
                request with { ExternalInput = request.ExternalInput! with { Text = "different content" } },
                request with { ExpectedExecutionVersion = (await f.CurrentAsync()).Record.Version }
            })
                Assert.Equal(AgentExecutionContinuationDisposition.Conflict,
                    (await f.Kernel.ContinueAgentExecutionAsync(rival)).Disposition);
            Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(2, (await f.JobsAsync()).Count);
            Assert.Equal(1, f.Tool.Calls);
        }
        finally { f.Model.Release.TrySetResult(); }
        await f.WaitForExitAsync(first.Job!.JobId);
    }

    [Fact]
    public async Task ReopenPreservesPendingAndConsumedInput_ExactRetryReturnsOriginalDelivery()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ManagedExternalInputRecord pending = await f.PendingAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        await f.ReopenAsync();
        AgentExecutionExternalInputQueryResult query = await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId);
        Assert.Equal(AgentExecutionExternalInputDisposition.Pending, query.Disposition);
        Assert.Equal(pending.RequestIdentity, query.Input!.RequestIdentity);
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(first.Disposition, first.Issues);
        await f.WaitForExitAsync(first.Job!.JobId);
        string before = JsonSerializer.Serialize(await f.CurrentAsync());
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(retry.Disposition, retry.Issues);
        Assert.Equal(first.Request!.Plan, retry.Request!.Plan);
        Assert.Equal(first.Job.JobId, retry.Job!.JobId);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    [InlineData((int)ExecutionContinuationStage.Submitting)]
    [InlineData((int)ExecutionContinuationStage.JobSubmitted)]
    public async Task SubmissionCrash_ReopenAndExactRetryKeepOnePlanAndOneDelivery(int stopAt)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        bool crashed = false;
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage =>
        {
            if (!crashed && stage == (ExecutionContinuationStage)stopAt)
            {
                crashed = true;
                throw new IOException("Synthetic loss after durable stage.");
            }
            return Task.CompletedTask;
        };
        await f.Kernel.ContinueAgentExecutionAsync(request);
        Assert.True(crashed);
        ExecutionContinuationRecord owner = Assert.Single((await f.CurrentAsync()).Continuations);
        if ((ExecutionContinuationStage)stopAt == ExecutionContinuationStage.JobSubmitted)
        {
            AgentRunJobDescriptor delivery = Assert.Single((await f.JobsAsync()), j => j.Kind == AgentRunJobKind.ResumeExternalInput);
            await f.WaitForExitAsync(delivery.JobId);
        }
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(retry.Disposition, retry.Issues);
        Assert.Equal(owner.Plan, retry.Request!.Plan);
        await f.WaitForExitAsync(retry.Job!.JobId);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single((await f.CurrentAsync()).Continuations);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        AssertPair(await f.HistoryAsync(), Assert.Single((await f.CurrentAsync()).ManagedExternalInputs!.Requests));
    }

    [Fact]
    public async Task B0_WaitReceiptCommittedButOriginalJobRunning_BlocksInputWithoutMutatingState()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionBoundaryCoordinator!.ManagedExitStageObserver = async stage =>
        {
            if (stage == "Committed") { committed.TrySetResult(); await release.Task; }
        };
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            AgentExecutionSnapshot before = await f.CurrentAsync();
            Assert.Equal(AgentExecutionLifecycleState.WaitingForHumanInput, before.Record.LifecycleState);
            AgentRunJobDescriptor job = (await f.Jobs.GetAsync(start.Job!.JobId))!;
            Assert.Equal(AgentRunJobStatus.Running, job.Status);
            AgentExecutionExternalInputQueryResult query = await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId);
            Assert.Equal(AgentExecutionExternalInputDisposition.NeedReconciliation, query.Disposition);
            AgentExecutionContinuationResult blocked = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
            Assert.Equal(AgentExecutionContinuationDisposition.NeedReconciliation, blocked.Disposition);
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Single(await f.JobsAsync());
            Assert.Equal(2, f.Model.Calls);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(AgentRunJobStatus.WaitingForExternalInput, (await f.WaitForExitAsync(start.Job!.JobId)).Status);
    }

    [Theory]
    [InlineData("apply.before_history", false, false)]
    [InlineData("apply.after_history", true, false)]
    [InlineData("apply.after_receipt", true, true)]
    public async Task InputApplicationFault_DoesNotCallModelOrReplayTools_AndExactRetryPreservesDurablePair(
        string stopAt, bool pairPersisted, bool receiptPersisted)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        bool faulted = false;
        f.Store.ManagedExternalInputStageObserver = stage =>
        {
            if (!faulted && stage == stopAt)
            {
                faulted = true;
                throw new IOException("Synthetic interruption while applying the durable input.");
            }
            return Task.CompletedTask;
        };
        AgentExecutionContinuationResult submitted = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        Assert.Equal(AgentRunJobStatus.Failed, (await f.WaitForExitAsync(submitted.Job!.JobId)).Status);
        Assert.True(faulted);
        ManagedExternalInputRecord input = Assert.Single((await f.CurrentAsync()).ManagedExternalInputs!.Requests);
        Assert.Equal(receiptPersisted, input.Response!.InputApplied);
        IReadOnlyList<MultimodalMessage> messages = await f.HistoryAsync();
        if (pairPersisted) AssertPair(messages, input);
        else
        {
            Assert.DoesNotContain(messages, message => message.MessageId == input.Response.ToolResultMessageId);
            Assert.DoesNotContain(messages, message => message.MessageId == input.Response.UserMessageId);
        }
        string history = JsonSerializer.Serialize(messages);
        string authority = JsonSerializer.Serialize(await f.CurrentAsync());
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(retry.Disposition, retry.Issues);
        Assert.Equal(submitted.Job.JobId, retry.Job!.JobId);
        Assert.Equal(submitted.Request!.Plan, retry.Request!.Plan);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(authority, JsonSerializer.Serialize(await f.CurrentAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceJobLeaseEvenWhenExpired_DoesNotAuthorizeInputConsumption(bool expired)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        AgentRunJobDescriptor original = Assert.Single(await f.JobsAsync());
        // Corrupt only the isolated fixture after the real worker has stopped. A lease
        // timestamp, expired or current, must not substitute for proved quiescence.
        string jobFile = Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "run-jobs"), "*.json"));
        await File.WriteAllTextAsync(jobFile, JsonSerializer.Serialize(original with
        {
            LeaseUntilUtc = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 1)
        }));
        string before = JsonSerializer.Serialize(await f.CurrentAsync());
        AgentExecutionExternalInputQueryResult query = await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId);
        Assert.Equal(AgentExecutionExternalInputDisposition.NeedReconciliation, query.Disposition);
        Assert.Equal(AgentExecutionContinuationDisposition.NeedReconciliation,
            (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null((await f.PendingAsync()).Response);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task OrdinaryResumeAndNormalResume_DoNotBypassManagedPendingInput()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        ManagedExternalInputRecord input = await f.PendingAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Kernel.ResumeExternalInputAsync(f.Agent,
            new(Scope.SessionId, ThreadId, input.Request.RequestId,
                MultimodalMessageFactory.Text(MessageRole.User, "ordinary"), "ordinary")));
        AgentExecutionContinuationResult normal = await f.Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId,
            "wrong-normal", waiting.Record.Version, waiting.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.NormalResume, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), ThreadId)));
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, normal.Disposition);
        Assert.Null((await f.PendingAsync()).Response);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Calls);
    }

    [Fact]
    public async Task UnknownToolEffect_RemainsUnknownAndCannotBeReleasedByInput()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        f.Tool.Unknown = true;
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        ToolExecutionState effect = Assert.Single(await f.Effects.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
        Assert.Equal(ToolEffectKnowledge.Unknown, effect.EffectKnowledge);
        Assert.Equal(AgentExecutionLifecycleState.NeedsReconciliation, current.Record.LifecycleState);
        Assert.NotEqual(AgentExecutionExternalInputDisposition.Pending,
            (await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId)).Disposition);
        string before = JsonSerializer.Serialize(current);
        ManagedExternalInputRecord? pending = current.ManagedExternalInputs!.Requests.SingleOrDefault();
        if (pending is not null)
        {
            AgentExecutionContinuationRequest request = await f.RequestAsync();
            Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
                (await f.Kernel.ContinueAgentExecutionAsync(request)).Disposition);
        }
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(JsonSerializer.Serialize(effect), JsonSerializer.Serialize(await f.Effects.GetToolExecutionStateAsync(effect.ExecutionId)));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentKernelsSharingRoot_CompeteOnOneInputConsumption(bool sameRequest)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        f.Model.HoldAtIndex = 2;
        AgentExecutionContinuationRequest request = await f.RequestAsync();
        FileSystemAgentStore otherStore = new(f.Root);
        await using AgentKernel other = await AgentKernelBuilder.Create().WithRuntimeStore(otherStore)
            .WithModelClient(f.Model).WithToolExecutor(f.Tool)
            .WithExternalInputStore(new InMemoryExternalInputStore())
            .WithToolCatalog(new StaticToolCatalog([
                new(LowToolId, "Inspect", "Synthetic observation", ToolRiskLevel.Low, SideEffectKind: ToolSideEffectKind.None),
                new(HighToolId, "Change", "Synthetic operation", ToolRiskLevel.High)])).BuildAsync();
        AgentExecutionContinuationResult[] results;
        try
        {
            results = await Task.WhenAll(
                f.Kernel.ContinueAgentExecutionAsync(request),
                other.ContinueAgentExecutionAsync(sameRequest ? request : request with { ContinuationRequestId = "rival" }));
            if (sameRequest)
            {
                AgentExecutionContinuationResult winner = results.First(r => r.Disposition == AgentExecutionContinuationDisposition.JobSubmitted);
                Assert.All(results, result =>
                {
                    Assert.Equal(winner.Request!.Plan, result.Request!.Plan);
                    if (result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted)
                        Assert.Equal(winner.Job!.JobId, result.Job!.JobId);
                    else
                    {
                        // An exact owner can lose a stage CAS to its concurrent caller.
                        // Only this read-only, explicit-reentry result is transient.
                        Assert.Equal(AgentExecutionContinuationDisposition.Unknown, result.Disposition);
                        Assert.Equal("continuation.explicit_reentry_required", Assert.Single(result.Issues));
                        Assert.Null(result.Job);
                    }
                });
            }
            else
            {
                Assert.Single(results, r => r.Disposition == AgentExecutionContinuationDisposition.JobSubmitted);
                Assert.Single(results, r => r.Disposition == AgentExecutionContinuationDisposition.Conflict);
            }
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, (await f.JobsAsync()).Count);
            Assert.Single((await f.CurrentAsync()).Continuations);
            Assert.Equal(3, f.Model.Calls);
            Assert.Equal(1, f.Tool.Calls);
        }
        finally { f.Model.Release.TrySetResult(); }
        AgentRunJobDescriptor delivery = Assert.Single((await f.JobsAsync()), j => j.Kind == AgentRunJobKind.ResumeExternalInput);
        await f.WaitForExitAsync(delivery.JobId);
        if (sameRequest)
        {
            string before = JsonSerializer.Serialize(await f.CurrentAsync());
            foreach (AgentKernel kernel in new[] { f.Kernel, other })
            {
                kernel.ExecutionContinuationCoordinator!.Observer = _ => throw new InvalidOperationException("Exact retry must not advance.");
                AgentExecutionContinuationResult retry = await kernel.ContinueAgentExecutionAsync(request);
                AgentExecutionContinuationResult diagnosis = await kernel.DiagnoseAgentExecutionContinuationAsync(
                    Scope, ExecutionId, request.ContinuationRequestId);
                AssertSubmitted(retry.Disposition, retry.Issues);
                AssertSubmitted(diagnosis.Disposition, diagnosis.Issues);
                Assert.Equal(delivery.JobId, retry.Job!.JobId);
                Assert.Equal(delivery.JobId, diagnosis.Job!.JobId);
                Assert.Equal(results[0].Request!.Plan, retry.Request!.Plan);
            }
            Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
            Assert.Equal(2, (await f.JobsAsync()).Count);
            Assert.Equal(3, f.Model.Calls);
            Assert.Equal(1, f.Tool.Calls);
        }
    }

    [Fact]
    public async Task TwoConsecutiveInputs_KeepSameRunAndDistinctRequestActivationAndJobIdentities()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(["observe", "input", "input", "done"]);
        AgentExecutionSnapshot firstWait = await f.RunToWaitAsync();
        AgentExecutionContinuationResult first = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync("response-one"));
        AssertSubmitted(first.Disposition, first.Issues);
        Assert.Equal(AgentRunJobStatus.WaitingForExternalInput, (await f.WaitForExitAsync(first.Job!.JobId)).Status);
        AgentExecutionContinuationResult second = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync("response-two"));
        AssertSubmitted(second.Disposition, second.Issues);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(second.Job!.JobId)).Status);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Single(current.References.RunIds);
        Assert.Equal(firstWait.Admission!.RunId, first.Request!.Plan.RunId);
        Assert.Equal(first.Request.Plan.RunId, second.Request!.Plan.RunId);
        Assert.NotEqual(first.Request.Plan.ActivationId, second.Request.Plan.ActivationId);
        Assert.Equal(3, (await f.JobsAsync()).Select(j => j.JobId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, current.ManagedExternalInputs!.Requests.Count);
        Assert.All(current.ManagedExternalInputs.Requests, input => Assert.True(input.Response!.InputApplied));
        Assert.Equal(new[] { 0, 1, 2, 3 }, f.Model.Requests.Select(r => r.Iteration));
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData("structured")]
    [InlineData("file_reference")]
    [InlineData("multimodal")]
    [InlineData("any")]
    public async Task UnsupportedInputKind_DoesNotCreateConsumableManagedRequest(string kind)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(["input:" + kind, "done"]);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Empty(current.ManagedExternalInputs!.Requests);
        Assert.Empty(current.Continuations);
        Assert.Equal(0, f.Tool.Calls);
        Assert.NotEqual(AgentExecutionExternalInputDisposition.Pending,
            (await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId)).Disposition);
    }

    [Fact]
    public async Task FileSystemOnlyOptOut_DoesNotAdvertiseManagedInputTool()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(
            ["done"], enrolled: false, ordinaryCompanion: false);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(start.Job!.JobId)).Status);
        ModelCompletionRequest request = Assert.Single(f.Model.Requests);
        Assert.DoesNotContain(request.AvailableTools, tool => tool.ToolId == "kernel.request_external_input");
        Assert.Null((await f.CurrentAsync()).ManagedExternalInputs);
        Assert.Empty(await f.OrdinaryInputs.QueryRequestsAsync(new()));
        Assert.Equal(0, f.Tool.Calls);
    }

    [Fact]
    public async Task UnenrolledExecution_IsNotRetrofittedByExternalInputOrStartRetry()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(enrolled: false);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        await f.WaitForExitAsync(start.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Null(current.ManagedExternalInputs);
        Assert.Equal(AgentExecutionExternalInputDisposition.Unavailable,
            (await f.Kernel.GetAgentExecutionExternalInputAsync(Scope, ExecutionId)).Disposition);
        AgentExecutionStartResult retrofit = await f.Kernel.StartAgentExecutionAsync(f.Start with
        {
            RunRequest = f.Start.RunRequest with
            { Options = f.Start.RunRequest.Options! with { ManagedExternalInput = ManagedExternalInputPolicy.TextV1 } }
        });
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, retrofit.Disposition);
        Assert.Null((await f.CurrentAsync()).ManagedExternalInputs);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovalAndExternalInput_CanAlternateWithoutReplayingRejectedTools(bool approvalFirst)
    {
        string[] script = approvalFirst ? ["risky", "input", "done"] : ["input", "risky", "done"];
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(script);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        Assert.Equal(approvalFirst ? AgentRunJobStatus.WaitingForApproval : AgentRunJobStatus.WaitingForExternalInput,
            (await f.WaitForExitAsync(start.Job!.JobId)).Status);
        AgentExecutionContinuationResult first;
        if (approvalFirst)
            first = await f.DecideApprovalAsync(ApprovalDecisionKind.Approved, "approve");
        else
        {
            first = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
            AssertSubmitted(first.Disposition, first.Issues);
        }
        Assert.Equal(approvalFirst ? AgentRunJobStatus.WaitingForExternalInput : AgentRunJobStatus.WaitingForApproval,
            (await f.WaitForExitAsync(first.Job!.JobId)).Status);
        AgentExecutionContinuationResult second;
        if (approvalFirst)
        {
            second = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
            AssertSubmitted(second.Disposition, second.Issues);
        }
        else second = await f.DecideApprovalAsync(ApprovalDecisionKind.Rejected, "reject");
        await f.WaitForExitAsync(second.Job!.JobId);
        Assert.Equal(approvalFirst ? 1 : 0, f.Tool.Calls);
        Assert.Single((await f.CurrentAsync()).References.RunIds);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        AssertPair(await f.HistoryAsync(), Assert.Single((await f.CurrentAsync()).ManagedExternalInputs!.Requests));
        if (!approvalFirst)
            Assert.Empty(await f.Effects.QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId)));
    }

    [Fact]
    public async Task BudgetedInput_ReusesOriginalReservationAndRealControl_AtNextIteration()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(budget: 24);
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        string originalBudget = JsonSerializer.Serialize(waiting.IterationBudget);
        AgentExecutionContinuationResult submitted = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        await f.WaitForExitAsync(submitted.Job!.JobId);
        AgentExecutionSnapshot current = await f.CurrentAsync();
        Assert.Equal(originalBudget, JsonSerializer.Serialize(current.IterationBudget));
        Assert.Single(current.IterationBudget!.Reservations);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(current.IterationBudget));
        Assert.Equal(1, f.Tool.Calls);
        Assert.Contains(f.Sources.Contexts, context => context.ActivationKind == ExecutionActivationKind.ExternalInputResume &&
            context.ExternalInput is not null && context.ActivationUserMessage!.GetPrimaryText() == "The missing value is 42.");
        Assert.All(f.Sources.Contexts, context => Assert.Single(context.ControlSources));
        ModelCompletionRequest resumed = f.Model.Requests.First(r => r.Iteration == 2);
        Assert.Equal(WorkflowCheckpointKind.ExternalInputReceived, resumed.Checkpoint!.Kind);
        Assert.Equal(24, current.IterationBudget.Policy.MaxTotalIterationSlots);
    }

    [Fact]
    public async Task NormalResumeInput_UsesExactSourceRunProfileInsteadOfOriginalStartProfile()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(
            ["done", "observe", "input", "done"]);
        AgentExecutionStartResult start = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(start.Disposition, start.Issues);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(start.Job!.JobId)).Status);
        AgentExecutionSnapshot initial = await f.CurrentAsync();
        AgentProfile sourceAgent = f.Agent with
        {
            SystemPrompt = "Preserve the goal using the explicitly selected source profile.",
            ExecutionPolicy = f.Agent.ExecutionPolicy with { MaxToolIterations = 4 }
        };
        AgentExecutionContinuationResult normal = await f.Kernel.ContinueAgentExecutionAsync(new(
            Scope, ExecutionId, "normal-resume", initial.Record.Version, initial.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.NormalResume, sourceAgent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Read the next value, then ask me."), ThreadId)));
        AssertSubmitted(normal.Disposition, normal.Issues);
        Assert.Equal(AgentRunJobStatus.WaitingForExternalInput, (await f.WaitForExitAsync(normal.Job!.JobId)).Status);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        AgentExecutionContinuationRequest oldProfile = await f.RequestAsync();
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict,
            (await f.Kernel.ContinueAgentExecutionAsync(oldProfile)).Disposition);
        Assert.Equal(JsonSerializer.Serialize(waiting), JsonSerializer.Serialize(await f.CurrentAsync()));
        AgentExecutionContinuationResult input = await f.Kernel.ContinueAgentExecutionAsync(oldProfile with { Agent = sourceAgent });
        AssertSubmitted(input.Disposition, input.Issues);
        Assert.Equal(normal.Request!.Plan.RunId, input.Request!.Plan.RunId);
        Assert.NotEqual(start.Request!.Plan.RunId, input.Request.Plan.RunId);
        Assert.Equal(AgentRunJobStatus.Completed, (await f.WaitForExitAsync(input.Job!.JobId)).Status);
        Assert.Equal(2, f.Model.Requests.Last().Iteration);
        Assert.Equal(4, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(3, (await f.JobsAsync()).Count);
        AssertPair(await f.HistoryAsync(), Assert.Single((await f.CurrentAsync()).ManagedExternalInputs!.Requests));
    }

    [Fact]
    public async Task InputAtOriginalRunLimit_DoesNotMintAnotherRunOrConsumeAResponse()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync(
            ["observe", "input", "done"], budget: 6, runLimit: 2);
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        string before = JsonSerializer.Serialize(waiting);
        AgentExecutionContinuationResult result = await f.Kernel.ContinueAgentExecutionAsync(await f.RequestAsync());
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted, result.Disposition);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null((await f.PendingAsync()).Response);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Theory]
    [InlineData(int.MinValue, 8, false)]
    [InlineData(-1, 8, false)]
    [InlineData(int.MaxValue, 8, false)]
    [InlineData(int.MaxValue, int.MaxValue, false)]
    [InlineData(int.MaxValue - 1, int.MaxValue, false)]
    [InlineData(int.MaxValue - 2, int.MaxValue, true)]
    [InlineData(0, 1, false)]
    [InlineData(0, 2, true)]
    public void PersistedIterationBounds_CannotWrapOrGrantAnExtraModelInvocation(int iteration, int limit, bool allowed)
    {
        Assert.Equal(allowed, ManagedExternalInputRules.CanContinueIteration(iteration, limit));
    }

    private static void AssertPair(IReadOnlyList<MultimodalMessage> messages, ManagedExternalInputRecord input)
    {
        ManagedExternalInputResponse response = Assert.IsType<ManagedExternalInputResponse>(input.Response);
        MultimodalMessage[] values = messages.ToArray();
        int declaration = Array.FindIndex(values, m => m.ToolCalls?.Any(c => c.CallId == input.Request.SourceToolCallId) == true);
        Assert.True(declaration >= 0);
        MultimodalMessage tool = Assert.Single(values, m => m.Role == MessageRole.Tool && m.ToolCallId == input.Request.SourceToolCallId);
        Assert.Equal(response.ToolResultMessageId, tool.MessageId);
        Assert.Equal("kernel.request_external_input", tool.Name);
        int toolIndex = Array.FindIndex(values, m => m.MessageId == tool.MessageId);
        int userIndex = Array.FindIndex(values, m => m.MessageId == response.UserMessageId);
        Assert.Equal(declaration + 1, toolIndex);
        Assert.Equal(toolIndex + 1, userIndex);
        Assert.Equal(MessageRole.User, values[userIndex].Role);
        Assert.Equal(response.Submission.Text, values[userIndex].GetPrimaryText());
        Assert.Single(values, m => m.MessageId == response.UserMessageId);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}

