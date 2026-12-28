using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ExecutionDriveObservationTests
{
    private static readonly AgentExecutionScope Scope = new("drive-session", "drive-agent");

    [Fact]
    public async Task SubmittedReadsExactEntryAndPreservesEverything_WithoutWorkerModelOrToolCalls()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionSnapshot snapshot = await f.SnapshotAsync();
        string before = JsonSerializer.Serialize(snapshot);
        ReadOnlyExecutions executions = new(snapshot);
        ReadOnlyJobs jobs = new(f.Store);
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(executions, jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Submitted, observed.ObservationState);
        Assert.Equal(snapshot.Admission!.EntryReceipt!.DeliveryId, observed.CurrentJob!.JobId);
        Assert.Equal(AgentRunJobStatus.Queued, observed.CurrentJob.Status);
        Assert.Null(observed.CurrentRunResult);
        Assert.Equal("start", observed.SourceRequestId);
        Assert.Equal(ExecutionBudgetActivationOrigin.InitialStart, observed.Origin);
        Assert.Null(observed.IterationBudget);
        Assert.Null(observed.BudgetSegment);
        Assert.All(jobs.ReadIds, id => Assert.Equal(observed.CurrentJob.JobId, id));
        Assert.Equal(0, jobs.QueryCalls);
        Assert.Equal(0, executions.Writes + jobs.Writes);
        Assert.Equal(0, f.Model.Calls + f.Tool.Calls);
        Assert.Equal(before, JsonSerializer.Serialize(await f.SnapshotAsync()));
    }

    [Theory]
    [InlineData((int)ExecutionContinuationStage.Bound)]
    [InlineData((int)ExecutionContinuationStage.Reserved)]
    [InlineData((int)ExecutionContinuationStage.Ready)]
    [InlineData((int)ExecutionContinuationStage.Activated)]
    [InlineData((int)ExecutionContinuationStage.Entered)]
    public async Task BoundDeliveryNeverInventsAJobOrStartsIt(int stoppedAt)
    {
        await using Fixture f = await Fixture.CreateAsync((ExecutionContinuationStage)stoppedAt);
        AgentExecutionSnapshot current = await f.SnapshotAsync();
        ReadOnlyExecutions executions = new(current);
        ReadOnlyJobs jobs = new(f.Store);
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(executions, jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Bound, observed.ObservationState);
        Assert.Null(observed.CurrentJob);
        Assert.Null(observed.CurrentRunResult);
        Assert.Equal(current.Start!.Plan.RunId, observed.RunId);
        Assert.Equal(0, executions.Writes + jobs.Writes + f.Model.Calls + f.Tool.Calls);
        Assert.Empty(await ((IAgentRunJobStore)f.Store).QueryAsync(new()));
    }

    [Theory]
    [InlineData("execution")]
    [InlineData("job")]
    [InlineData("payload")]
    public async Task MixedVersionReadsReturnUnknown_WithNoCurrentJob(string changed)
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionSnapshot current = await f.SnapshotAsync();
        ReadOnlyExecutions executions = new(current)
        { Change = (snapshot, read) => changed == "execution" && read > 1 ? snapshot with { Record = snapshot.Record with { Version = snapshot.Record.Version + 1 } } : snapshot };
        ReadOnlyJobs jobs = new(f.Store)
        {
            ChangeJob = (job, read) => changed == "job" && read > 1 ? job! with { Error = "changed" } : job,
            ChangePayload = (payload, read) => changed == "payload" && read > 1 ? payload! with
            { RunRequest = payload.RunRequest! with { UserMessage = payload.RunRequest.UserMessage with { Parts = [new TextMessagePart("changed")] } } } : payload
        };
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(executions, jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Unknown, observed.ObservationState);
        Assert.Null(observed.CurrentJob);
        Assert.Null(observed.CurrentRunResult);
        Assert.Equal(0, executions.Writes + jobs.Writes);
    }

    [Theory]
    [InlineData("missing-payload")]
    [InlineData("wrong-fence")]
    [InlineData("completed-without-result")]
    [InlineData("failed-without-error-or-result")]
    [InlineData("unreadable")]
    public async Task PartialOrWrongDeliveryIsUnknown_AndDiagnosticsDoNotEchoExceptionText(string fault)
    {
        await using Fixture f = await Fixture.CreateAsync();
        ReadOnlyJobs jobs = new(f.Store)
        {
            ChangePayload = (payload, _) => fault switch
            {
                "missing-payload" => null,
                "wrong-fence" => payload! with { RunRequest = payload.RunRequest! with { Options = payload.RunRequest.Options! with
                { ExecutionAdmission = payload.RunRequest.Options.ExecutionAdmission! with { AdmissionId = "unrelated" } } } },
                "unreadable" => throw new IOException("PRIVATE_USER_CONTENT_AND_PATH"),
                _ => payload
            },
            ChangeJob = (job, _) => fault switch
            {
                "completed-without-result" => job! with { Status = AgentRunJobStatus.Completed },
                "failed-without-error-or-result" => job! with { Status = AgentRunJobStatus.Failed, Error = null },
                _ => job
            }
        };
        ReadOnlyExecutions executions = new(await f.SnapshotAsync());
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(executions, jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Unknown, observed.ObservationState);
        Assert.Null(observed.CurrentJob);
        Assert.DoesNotContain("PRIVATE", string.Join(" ", observed.Issues), StringComparison.Ordinal);
        Assert.Equal(0, executions.Writes + jobs.Writes + f.Model.Calls + f.Tool.Calls);
    }

    [Fact]
    public async Task LegacyUnownedJobEntryCanBeObserved_WithoutPretendingItHasBudgetProvenance()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionSnapshot current = (await f.SnapshotAsync()) with { Start = null, StartPayload = null };
        ReadOnlyJobs jobs = new(f.Store) { ChangePayload = (payload, _) => payload! with
        { RunRequest = payload.RunRequest! with { Options = payload.RunRequest.Options! with
        { ExecutionAdmission = payload.RunRequest.Options.ExecutionAdmission! with { StartRequestId = null } } } } };
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(new ReadOnlyExecutions(current), jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Submitted, observed.ObservationState);
        Assert.Null(observed.SourceRequestId);
        Assert.Null(observed.Origin);
        Assert.Null(observed.BudgetSegment);
    }

    [Fact]
    public async Task MissingExecutionIsAbsent_WhileUnreadableStoreIsUnknown()
    {
        ReadOnlyExecutions store = new(null);
        Assert.Null(await new ExecutionDriveObservation(store, null, null).ReadAsync(Scope, "execution"));
        store.FailReads = true;
        AgentExecutionDriveSnapshot unavailable = (await new ExecutionDriveObservation(store, null, null).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Unknown, unavailable.ObservationState);
        Assert.Equal(0, unavailable.ExecutionVersion);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task MissingAdmissionWithExistingDeliveryReferencesCannotBecomeNoDelivery()
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentExecutionSnapshot current = (await f.SnapshotAsync()) with { Start = null, StartPayload = null, Admission = null };
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(new ReadOnlyExecutions(current),
            new ReadOnlyJobs(f.Store), f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Unknown, observed.ObservationState);
        Assert.Null(observed.CurrentJob);
    }

    [Fact]
    public async Task NewlyBoundSuccessorDoesNotExposeThePreviousSettledJobAsCurrent()
    {
        await using Fixture f = await Fixture.CreateAsync(completeSetup: true);
        await f.CompleteSetupRunAsync();
        AgentExecutionSnapshot previous = await f.SnapshotAsync();
        Assert.NotNull(previous.AcceptedExitReceipt);
        f.Kernel.ExecutionContinuationCoordinator!.Observer = stage => stage == ExecutionContinuationStage.Bound
            ? throw new IOException("test lost response after successor binding") : Task.CompletedTask;
        await f.Kernel.ContinueAgentExecutionAsync(new(Scope, "execution", "next-request", previous.Record.Version,
            previous.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "continue"), "thread")));
        AgentExecutionSnapshot bound = await f.SnapshotAsync();
        ExecutionContinuationRecord operation = Assert.Single(bound.Continuations);
        Assert.Equal(previous.Admission!.AdmissionId, bound.Admission!.AdmissionId);
        ReadOnlyJobs jobs = new(f.Store);
        ReadOnlyExecutions executions = new(bound);
        int modelCalls = f.Model.Calls;
        AgentExecutionDriveSnapshot observed = (await new ExecutionDriveObservation(executions, jobs, f.Store).ReadAsync(Scope, "execution"))!;
        Assert.Equal(AgentExecutionDriveObservationState.Bound, observed.ObservationState);
        Assert.Equal(operation.Plan.RunId, observed.RunId);
        Assert.NotEqual(previous.Admission.RunId, observed.RunId);
        Assert.Equal(JsonSerializer.Serialize(previous.AcceptedExitReceipt), JsonSerializer.Serialize(observed.PreviousSettledBoundary));
        Assert.Null(observed.CurrentJob);
        Assert.Null(observed.CurrentRunResult);
        Assert.Null(observed.EntryReceipt);
        Assert.All(jobs.ReadIds, id => Assert.Equal(operation.Plan.RunId, id));
        Assert.Equal(modelCalls, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls + jobs.Writes + executions.Writes);
        Assert.Single(await ((IAgentRunJobStore)f.Store).QueryAsync(new()));
    }

    private sealed class ReadOnlyExecutions(AgentExecutionSnapshot? snapshot) : IAgentExecutionStore
    {
        public int Writes { get; private set; }
        private int _reads;
        public bool FailReads { get; set; }
        public Func<AgentExecutionSnapshot, int, AgentExecutionSnapshot>? Change { get; init; }
        public Task<AgentExecutionSnapshot?> GetAsync(AgentExecutionScope scope, string id, CancellationToken ct = default)
        {
            if (FailReads) throw new IOException("PRIVATE_STORE_PATH");
            int read = ++_reads;
            return Task.FromResult(snapshot is null ? null : Change?.Invoke(snapshot, read) ?? snapshot);
        }
        public Task<AgentExecutionWriteResult> CreateAsync(AgentExecutionCreateRequest request, CancellationToken ct = default) { Writes++; throw new InvalidOperationException("Read mutated execution"); }
        public Task<AgentExecutionWriteResult> UpdateCasAsync(AgentExecutionUpdateRequest request, CancellationToken ct = default) { Writes++; throw new InvalidOperationException("Read mutated execution"); }
        public Task<IReadOnlyList<AgentExecutionSnapshot>> ListByCorrelationAsync(AgentExecutionScope scope, AgentExecutionCorrelation correlation, int take = 100, CancellationToken ct = default) => throw new InvalidOperationException("Must use exact identity");
    }

    private sealed class ReadOnlyJobs(IAgentRunJobStore inner) : IAgentRunJobStore
    {
        public int Writes { get; private set; }
        public int QueryCalls { get; private set; }
        public List<string> ReadIds { get; } = [];
        private int _jobReads, _payloadReads;
        public Func<AgentRunJobDescriptor?, int, AgentRunJobDescriptor?>? ChangeJob { get; init; }
        public Func<AgentRunJobPayload?, int, AgentRunJobPayload?>? ChangePayload { get; init; }
        public async Task<AgentRunJobDescriptor?> GetAsync(string id, CancellationToken ct = default)
        { ReadIds.Add(id); AgentRunJobDescriptor? job = await inner.GetAsync(id, ct); return ChangeJob is null ? job : ChangeJob(job, ++_jobReads); }
        public async Task<AgentRunJobPayload?> GetPayloadAsync(string id, CancellationToken ct = default)
        { ReadIds.Add(id); AgentRunJobPayload? payload = await inner.GetPayloadAsync(id, ct); return ChangePayload is null ? payload : ChangePayload(payload, ++_payloadReads); }
        public Task<AgentRunResult?> GetResultAsync(string id, CancellationToken ct = default) { ReadIds.Add(id); return inner.GetResultAsync(id, ct); }
        public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(AgentRunJobQuery query, CancellationToken ct = default) { QueryCalls++; return inner.QueryAsync(query, ct); }
        private Exception Mutation() { Writes++; return new InvalidOperationException("Read mutated Job"); }
        public Task<bool> CreateAsync(AgentRunJobDescriptor job, AgentRunJobPayload payload, CancellationToken ct = default) => throw Mutation();
        public Task<AgentRunJobDescriptor?> TryAcquireAsync(string id, string owner, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => throw Mutation();
        public Task<AgentRunJobDescriptor> RenewLeaseAsync(AgentRunJobLeaseIdentity lease, TimeSpan duration, DateTimeOffset now, CancellationToken ct = default) => throw Mutation();
        public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity lease, AgentRunJobDescriptor job, AgentRunResult? result, DateTimeOffset now, CancellationToken ct = default) => throw Mutation();
        public Task<AgentRunJobDescriptor?> TryRecoverAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor recovered, DateTimeOffset now, CancellationToken ct = default) => throw Mutation();
        public Task<AgentRunJobDescriptor?> TryRequestControlAsync(AgentRunJobDescriptor observed, AgentRunJobDescriptor requested, CancellationToken ct = default) => throw Mutation();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public InMemoryAgentRuntimeStore Store { get; } = new();
        public CountingModel Model { get; } = new();
        public CountingTool Tool { get; } = new();
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Drive", "Test");
        private AgentExecutionStartCoordinatorTests.HeldJobs _jobs = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public static async Task<Fixture> CreateAsync(ExecutionContinuationStage? stop = null, bool completeSetup = false)
        {
            Fixture f = new();
            f._jobs = new(f.Store);
            f.Model.AllowSetupCompletion = completeSetup;
            f.Kernel = await AgentKernelBuilder.Create().WithInMemoryRuntimeStore(f.Store)
                .WithRunJobStore(completeSetup ? f.Store : f._jobs)
                .WithModelClient(f.Model).WithToolExecutor(f.Tool).WithToolCatalog(new StaticToolCatalog([])).BuildAsync();
            SessionDescriptor session = await f.Store.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Store.GetOrCreateAsync(session, "thread");
            await ((IAgentExecutionStore)f.Store).CreateAsync(new(Scope, "execution", "goal", "thread"));
            if (stop is not null)
                f.Kernel.ExecutionStartCoordinator!.Observer = stage => stage == stop ? throw new IOException("test interrupted after durable state") : Task.CompletedTask;
            await f.Kernel.StartAgentExecutionAsync(new(Scope, "execution", "start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "initial"), "thread")));
            return f;
        }
        public async Task CompleteSetupRunAsync()
        {
            // This fixture enabled the real initial delivery before Start. Generic recovery
            // dispatch intentionally cannot reacquire an already bound managed entry.
            string jobId = (await SnapshotAsync()).Admission!.EntryReceipt!.DeliveryId;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            while (true)
            {
                AgentRunJobDescriptor job = (await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token))!;
                if (job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed)
                {
                    Assert.True(job.Status == AgentRunJobStatus.Completed, "Synthetic setup failed: " + job.Error);
                    break;
                }
                await Task.Delay(10, timeout.Token);
            }
            Model.AllowSetupCompletion = false;
        }
        public async Task<AgentExecutionSnapshot> SnapshotAsync() => (await ((IAgentExecutionStore)Store).GetAsync(Scope, "execution"))!;
        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }

    private sealed class CountingModel : IModelClient
    {
        public int Calls { get; private set; }
        public bool AllowSetupCompletion { get; set; }
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken ct = default)
        {
            Calls++;
            if (AllowSetupCompletion) return Task.FromResult(new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "done"), []));
            throw new InvalidOperationException("Read called model");
        }
    }
    private sealed class CountingTool : IToolExecutor
    {
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken ct = default)
        { Calls++; throw new InvalidOperationException("Read called Tool"); }
    }
}
