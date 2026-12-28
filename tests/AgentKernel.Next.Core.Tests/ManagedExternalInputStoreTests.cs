using System.Diagnostics;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ManagedExternalInputStoreTests
{
    [Fact]
    public async Task DurableInput_ReopensWithExactIdentityAndScopeIsolation()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ManagedExternalInputRecord original = await f.PendingAsync();
        FileSystemAgentStore reopened = new(f.Root);
        ManagedExternalInputRecord? restored = await reopened.GetManagedExternalInputAsync(
            ManagedExternalInputTestFixture.Scope, ManagedExternalInputTestFixture.ExecutionId, original.Request.RequestId);
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(restored));
        Assert.Null(await reopened.GetManagedExternalInputAsync(
            ManagedExternalInputTestFixture.Scope with { SessionId = "other-session" },
            ManagedExternalInputTestFixture.ExecutionId, original.Request.RequestId));
        Assert.Null(await reopened.GetManagedExternalInputAsync(
            ManagedExternalInputTestFixture.Scope, "other-execution", original.Request.RequestId));
        AgentRunResult result = Assert.IsType<AgentRunResult>(await ((IAgentRunJobStore)reopened).GetResultAsync(f.LastJobId!));
        Assert.Equal(JsonSerializer.Serialize(original.Request), JsonSerializer.Serialize(result.PendingExternalInput));
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ResponseBind_AtomicDurableReceipt_ReopenRetryAndDifferentPayloadConflict()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        ExecutionContinuationBindRequest request = await BindRequestAsync(f, "first");
        FileSystemAgentStore first = new(f.Root);
        first.ManagedExternalInputStageObserver = stage => stage == "bind.after_commit"
            ? throw new IOException("Lost acknowledgement") : Task.CompletedTask;
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await first.TryBindManagedExternalInputContinuationAsync(request)).Outcome);
        FileSystemAgentStore reopened = new(f.Root);
        ExecutionContinuationWriteResult retry = await reopened.TryBindManagedExternalInputContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, retry.Outcome);
        Assert.Single(retry.Snapshot!.Continuations);
        ManagedExternalInputResponse response = Assert.Single(retry.Snapshot.ManagedExternalInputs!.Requests).Response!;
        Assert.Equal("first", response.ContinuationRequestId);
        Assert.False(response.InputApplied);
        Assert.Equal(waiting.Record.Version + 2, retry.Snapshot.Record.Version);
        Assert.Equal(ExecutionAdmissionPhase.Closed, retry.Snapshot.Admission!.Phase);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await reopened.TryBindManagedExternalInputContinuationAsync(request with
            {
                Payload = request.Payload with
                {
                    ExternalInputResumeRequest = request.Payload.ExternalInputResumeRequest! with
                    { Submission = request.Payload.ExternalInputResumeRequest.Submission with { Text = "different" } }
                }
            })).Outcome);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ResponseBind_ExactRetryAfterSuccessorReservation_IsReadOnlyIdempotent()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ExecutionContinuationBindRequest request = await BindRequestAsync(f, "reserved-successor");
        ExecutionContinuationWriteResult bound = await f.Store.TryBindManagedExternalInputContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound, bound.Outcome);
        ExecutionAdmissionWriteResult reserved = await f.Store.TryReserveAdmissionAsync(new(
            request.Scope, request.AgentExecutionId, bound.Snapshot!.Record.Version,
            request.Plan.AdmissionId, request.Plan.RunId)
        {
            ContinuationRequestId = request.RequestId,
            PredecessorExitReceiptId = request.PredecessorExitReceiptId
        });
        Assert.Equal(ExecutionAdmissionWriteOutcome.Reserved, reserved.Outcome);
        Assert.Null(reserved.Claim!.EntryReceipt);
        ExecutionContinuationWriteResult retry = await new FileSystemAgentStore(f.Root)
            .TryBindManagedExternalInputContinuationAsync(request);
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, retry.Outcome);
        Assert.Equal(reserved.Snapshot!.Record.Version, retry.Snapshot!.Record.Version);
        Assert.Equal(JsonSerializer.Serialize(reserved.Snapshot), JsonSerializer.Serialize(retry.Snapshot));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ResponseBind_DifferentProcessesRace_OnlyOneOwnsInput()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ExecutionContinuationBindRequest first = await BindRequestAsync(f, "process-a");
        ExecutionContinuationBindRequest second = await BindRequestAsync(f, "process-b");
        string[] outcomes = await RaceProcessesAsync(f.Root, first, second);
        Assert.Single(outcomes, value => value == "Bound");
        Assert.Single(outcomes, value => value == "Conflict");
        AgentExecutionSnapshot final = await f.CurrentAsync();
        ExecutionContinuationRecord operation = Assert.Single(final.Continuations);
        Assert.Equal(operation.RequestId, Assert.Single(final.ManagedExternalInputs!.Requests).Response!.ContinuationRequestId);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Requests.Count);
    }

    [Fact]
    public async Task ResponseBind_SameRequestDifferentProcesses_ReturnsOriginalReceipt()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ExecutionContinuationBindRequest request = await BindRequestAsync(f, "same");
        string[] outcomes = await RaceProcessesAsync(f.Root, request, request);
        Assert.Single(outcomes, value => value == "Bound");
        Assert.Single(outcomes, value => value == "Idempotent");
        Assert.Single((await f.CurrentAsync()).Continuations);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task GenericBindCannotConsumeManagedResponse_StaleVersionCannotBind()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        await f.RunToWaitAsync();
        ExecutionContinuationBindRequest request = await BindRequestAsync(f, "request");
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindContinuationAsync(request)).Outcome);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.Store.TryBindManagedExternalInputContinuationAsync(request with
            { ExpectedExecutionVersion = request.ExpectedExecutionVersion - 1 })).Outcome);
        Assert.Null((await f.PendingAsync()).Response);
    }

    [Fact]
    public async Task GenericAcceptCannotReleasePendingManagedInput_ExactFenceAndControlRemainReadOnly()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        AgentExecutionSnapshot waiting = await f.RunToWaitAsync();
        ExecutionHandoffAcceptRequest request = new(ExecutionBoundaryRules.CreateFence(waiting),
            waiting.AcceptedExitReceipt!.ExitReceiptId, waiting.AcceptedExitReceipt.ControlReference!);
        Assert.Null(request.ContinuationRequestId);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, ExecutionBoundaryRules.Accept(waiting, request).Outcome);
        Assert.Equal(ExecutionAdmissionWriteOutcome.Conflict, (await f.Store.AcceptHandoffAsync(request)).Outcome);
        AgentExecutionSnapshot unchanged = await ((IAgentExecutionStore)new FileSystemAgentStore(f.Root)).GetAsync(
            ManagedExternalInputTestFixture.Scope, ManagedExternalInputTestFixture.ExecutionId)
            ?? throw new InvalidOperationException("Expected waiting execution.");
        Assert.Equal(JsonSerializer.Serialize(waiting), JsonSerializer.Serialize(unchanged));
        Assert.Null(Assert.Single(unchanged.ManagedExternalInputs!.Requests).Response);
        Assert.Empty(unchanged.Continuations);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(ExecutionContinuationWriteOutcome.Bound,
            (await f.Store.TryBindManagedExternalInputContinuationAsync(await BindRequestAsync(f, "legitimate-response"))).Outcome);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task UnsupportedBackendCannotEnrollThroughStoreBypass(string backend)
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        AgentExecutionSnapshot source = await f.RunToWaitAsync();
        IAgentExecutionStartStore target = backend == "memory" ? new InMemoryAgentExecutionStore()
            : new SqliteAgentStore(Path.Combine(f.Root, "unsupported.db"));
        try
        {
            await target.CreateAsync(new(ManagedExternalInputTestFixture.Scope, ManagedExternalInputTestFixture.ExecutionId,
                "goal", ManagedExternalInputTestFixture.ThreadId));
            ExecutionStartRecord original = source.Start!;
            ExecutionStartBindRequest request = new(original.RequestId, original.Scope, original.AgentExecutionId,
                1, original.Fingerprint, original.Schema, original.Plan, source.StartPayload!.Payload);
            Assert.Equal(ExecutionStartWriteOutcome.Conflict, (await target.TryBindStartAsync(request)).Outcome);
            Assert.Null((await target.GetAsync(original.Scope, original.AgentExecutionId))!.Start);
        }
        finally { if (target is IAsyncDisposable disposable) await disposable.DisposeAsync(); }
    }

    [Fact]
    public async Task ConcurrentOrdinaryHistoryWritersSharePublicationGuard()
    {
        await using ManagedExternalInputTestFixture f = await ManagedExternalInputTestFixture.CreateAsync();
        FileSystemAgentStore other = new(f.Root);
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => (i % 2 == 0 ? f.Store : other)
            .AppendMessageAsync(ManagedExternalInputTestFixture.ThreadId,
                MultimodalMessageFactory.Text(MessageRole.User, "synthetic-" + i))));
        IReadOnlyList<MultimodalMessage> history = await f.HistoryAsync();
        Assert.Equal(24, history.Count);
        Assert.Equal(24, history.Select(m => m.MessageId).Distinct().Count());
    }

    private static async Task<ExecutionContinuationBindRequest> BindRequestAsync(ManagedExternalInputTestFixture f, string id)
    {
        AgentExecutionSnapshot current = await f.CurrentAsync();
        ManagedExternalInputRecord input = await f.PendingAsync();
        ManagedExternalInputSubmission submission = new(input.Request.RequestId, input.Request.Checkpoint.CheckpointId,
            input.CheckpointDigest, input.Request.SourceToolCallId, "The explicit response.");
        ManagedExternalInputResumeRequest resume = new(current.Scope.SessionId, current.Record.PrimaryThreadId, submission);
        ExecutionContinuationPlan plan = new("admission-" + id, "activation-" + id, input.Request.RunId)
        { ActivationPayloadIdentity = AgentExecutionActivationPayloadIdentity.ForExternalInputResume(f.Agent, resume) };
        return new(id, current.Scope, current.Record.AgentExecutionId, current.Record.Version,
            current.AcceptedExitReceipt!.ExitReceiptId, "fingerprint-" + id,
            ManagedExternalInputRules.ContinuationSchema("execution-continuation-v1", ManagedExternalInputPolicy.TextV1),
            ExecutionContinuationIntent.ExternalInputContinuation, plan,
            new(id, AgentRunJobKind.ResumeExternalInput, f.Agent) { ExternalInputResumeRequest = resume });
    }

    private static async Task<string[]> RaceProcessesAsync(string path,
        ExecutionContinuationBindRequest first, ExecutionContinuationBindRequest second)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        string firstPath = Path.Combine(path, "input-a.json"), secondPath = Path.Combine(path, "input-b.json");
        JsonSerializerOptions options = new();
        options.Converters.Add(new ExecutionContinuationPayloadConverter());
        await File.WriteAllTextAsync(firstPath, JsonSerializer.Serialize(first, options));
        await File.WriteAllTextAsync(secondPath, JsonSerializer.Serialize(second, options));
        using Process a = Start(helper, path, firstPath), b = Start(helper, path, secondPath);
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(a.ExitCode == 0, await a.StandardError.ReadToEndAsync());
            Assert.True(b.ExitCode == 0, await b.StandardError.ReadToEndAsync());
            return [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
        }
        finally { if (!a.HasExited) a.Kill(true); if (!b.HasExited) b.Kill(true); }
    }

    private static Process Start(string helper, string root, string input)
    {
        ProcessStartInfo start = new("dotnet")
        { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { helper, root, "input", "managed-input-bind", input }) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }
}

