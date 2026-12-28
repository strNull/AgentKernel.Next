using System.Text.Json;
using System.Security.Cryptography;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class GoalContinuityPersistenceTests
{
    private static readonly AgentProfile Agent = new("a", "A", "P", new AgentExecutionPolicy());
    private static readonly DateTimeOffset Timestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AbsentPolicy_PreservesLegacyActivationGoldenVectorAndOptionsJson()
    {
        AgentRunRequest request = Request(new AgentRunOptions("r"));
        // Independently computed from HEAD's pre-policy v2 field sequence: each UTF-8
        // field is prefixed by a big-endian Int32 length (-1 for null).
        Assert.Equal("sha256:34D82D9AC91ED61AC6361E982E132C21E7B527010C9F1DCFC78B502F61E77150",
            AgentExecutionActivationPayloadIdentity.ForRun(Agent, request));
        const string legacyJson = "{\"RunId\":\"r\",\"Timeout\":null,\"ResponseFormat\":null,\"Metadata\":null,\"ExecutionAdmission\":null}";
        AgentRunOptions restored = Assert.IsType<AgentRunOptions>(JsonSerializer.Deserialize<AgentRunOptions>(legacyJson));
        Assert.Null(restored.GoalContinuity);
        Assert.Equal(legacyJson, JsonSerializer.Serialize(restored));
        Assert.Equal(legacyJson, JsonSerializer.Serialize(request.Options));
    }

    [Fact]
    public void OptedInPolicy_IsVersionedAndBoundToActivationIdentity()
    {
        AgentRunRequest legacy = Request(new AgentRunOptions("r"));
        AgentRunRequest optedIn = legacy with
        {
            Options = legacy.Options! with { GoalContinuity = new GoalContinuityOptions(2) }
        };
        string identity = AgentExecutionActivationPayloadIdentity.ForRun(Agent, optedIn);
        Assert.NotEqual(AgentExecutionActivationPayloadIdentity.ForRun(Agent, legacy), identity);
        Assert.NotEqual(identity, AgentExecutionActivationPayloadIdentity.ForRun(Agent, optedIn with
        {
            Options = optedIn.Options! with { GoalContinuity = new GoalContinuityOptions(3) }
        }));
        AgentRunJobPayload payload = new("r", AgentRunJobKind.Run, Agent, optedIn);
        ExecutionContinuationPayload roundTrip = JsonSerializer.Deserialize<ExecutionContinuationPayload>(
            JsonSerializer.Serialize(new ExecutionContinuationPayload("request", payload)))!;
        Assert.Equal(identity, AgentExecutionActivationPayloadIdentity.ForRun(
            roundTrip.Payload.Agent, roundTrip.Payload.RunRequest!));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(9)]
    public async Task InvalidStartPolicy_IsRejectedBeforeBindingOrSubmitting(int maxAssessments)
    {
        InMemoryAgentRuntimeStore store = new();
        await using AgentKernel kernel = await AgentKernelBuilder.Create().WithRuntimeStore(store)
            .WithModelClient(new NeverModel())
            .WithToolExecutor(new AgentExecutionStartCoordinatorTests.NeverTool())
            .WithToolCatalog(new StaticToolCatalog([])).BuildAsync();
        AgentExecutionScope scope = new("s", "a");
        AgentExecutionStartResult result = await kernel.StartAgentExecutionAsync(new(scope,
            "execution", "start", 1, Agent, Request(new AgentRunOptions { GoalContinuity = new(maxAssessments) })));
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
        Assert.Contains("start.request_invalid", result.Issues);
        Assert.Null(await kernel.GetAgentExecutionAsync(scope, "execution"));
        Assert.Empty(await ((IAgentRunJobStore)store).QueryAsync(new("s", "t", "a")));
    }

    [Fact]
    public void ContinuationSourceValidation_UsesExactUniqueRecordAndOriginalFingerprint()
    {
        AgentExecutionScope scope = new("s", "a");
        AgentExecutionContinuationRequest request = new(scope, "execution", "continue", 10, "previous-exit",
            ExecutionContinuationIntent.NormalResume, Agent, Request(new AgentRunOptions { GoalContinuity = new(2) }));
        ExecutionContinuationPayload source = new(request.ContinuationRequestId,
            new(request.ContinuationRequestId, AgentRunJobKind.Run, Agent, request.RunRequest));
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            request.Scope, request.AgentExecutionId, request.ContinuationRequestId,
            request.ExpectedExecutionVersion, request.PredecessorExitReceiptId, request.Intent, Payload = source
        }));
        using MemoryStream bytes = new();
        using (Utf8JsonWriter writer = new(bytes))
            AgentExecutionContinuationCoordinator.WriteCanonical(writer, document.RootElement);
        ExecutionContinuationRecord operation = new(request.ContinuationRequestId, scope, "execution", 10,
            "previous-exit", Convert.ToHexString(SHA256.HashData(bytes.ToArray())), "execution-continuation-v1",
            request.Intent, new("admission", "activation", "run") { ActivationPayloadIdentity = "sha256:identity" },
            11, Timestamp);
        AgentExecutionSnapshot snapshot = new(new("execution", 11, "goal", "t", null,
            AgentExecutionLifecycleState.Active, Timestamp, Timestamp), scope, AgentExecutionReferences.Empty)
        {
            Continuations = [operation], ContinuationPayloads = [source]
        };
        Assert.True(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, operation));
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { ContinuationPayloads = [source, source] }, operation));
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { Continuations = [operation, operation] }, operation));
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { Scope = new("other", "a") }, operation));
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { Record = snapshot.Record with { AgentExecutionId = "other" } }, operation));
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, operation with { Schema = "other" }));
        ExecutionContinuationPayload changed = source with
        {
            Payload = source.Payload with
            {
                RunRequest = request.RunRequest! with { UserMessage = MultimodalMessageFactory.Text(MessageRole.User, "changed") }
            }
        };
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { ContinuationPayloads = [changed] }, operation));
        ExecutionContinuationPayload bodyOnlyChanged = source with
        {
            Payload = source.Payload with
            {
                RunRequest = request.RunRequest! with { UserMessage = ReplaceOnlyGoalBody(request.RunRequest!.UserMessage) }
            }
        };
        Assert.False(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { ContinuationPayloads = [bodyOnlyChanged] }, operation));
        Assert.True(AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot with
            { ContinuationPayloads = [source, changed with { RequestId = "unrelated-reservation" }] }, operation));
    }

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("file", false)]
    [InlineData("file", true)]
    public async Task StartAndJobOptions_ReopenRetainsPolicyAndExactRetry(string backend, bool optedIn)
    {
        string root = CreateRoot();
        try
        {
            AgentExecutionScope scope = new("s", "a");
            AgentRunOptions? options = optedIn ? new() { GoalContinuity = new(2) } : null;
            AgentExecutionStartRequest request = new(scope, "execution", "start", 1, Agent, Request(options));
            ExecutionStartRecord bound;
            await using (AgentKernel first = await OpenKernelAsync())
            {
                SessionDescriptor session = await first.ConversationStore.GetOrCreateSessionAsync("s", Agent);
                await first.ThreadStateStore.GetOrCreateAsync(session, "t");
                await first.CreateAgentExecutionAsync(new(scope, "execution", "goal-anchor", "t"));
                first.ExecutionStartCoordinator!.Observer = stage =>
                {
                    if (stage == ExecutionContinuationStage.Bound) throw new IOException("Injected response loss after bind");
                    return Task.CompletedTask;
                };
                await first.StartAgentExecutionAsync(request);
                AgentExecutionSnapshot snapshot = Assert.IsType<AgentExecutionSnapshot>(
                    await first.GetAgentExecutionAsync(scope, "execution"));
                bound = Assert.IsType<ExecutionStartRecord>(snapshot.Start);
                Assert.Equal(options?.GoalContinuity, snapshot.StartPayload?.Payload.RunRequest?.Options?.GoalContinuity);
                Assert.True(AgentExecutionStartCoordinator.PayloadIsValid(snapshot, bound));
                ExecutionContinuationPayload originalSource = Assert.IsType<ExecutionContinuationPayload>(snapshot.StartPayload);
                AgentRunRequest originalRun = Assert.IsType<AgentRunRequest>(originalSource.Payload.RunRequest);
                ExecutionContinuationPayload bodyOnlyChanged = originalSource with
                {
                    Payload = originalSource.Payload with
                    {
                        RunRequest = originalRun with { UserMessage = ReplaceOnlyGoalBody(originalRun.UserMessage) }
                    }
                };
                Assert.False(AgentExecutionStartCoordinator.PayloadIsValid(snapshot with
                    { StartPayload = bodyOnlyChanged }, bound));
            }
            await using (AgentKernel reopened = await OpenKernelAsync())
            {
                AgentExecutionStartResult submitted = await reopened.StartAgentExecutionAsync(request);
                Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition);
                Assert.Equal(bound.Plan, submitted.Request!.Plan);
                AgentRunJobPayload payload = Assert.IsType<AgentRunJobPayload>(
                    await reopened.AgentExecutionJobStore!.GetPayloadAsync(submitted.Job!.JobId));
                Assert.Equal(options?.GoalContinuity, payload.RunRequest?.Options?.GoalContinuity);
                AgentExecutionStartResult retry = await reopened.StartAgentExecutionAsync(request);
                Assert.Equal(AgentExecutionContinuationDisposition.JobSubmitted, retry.Disposition);
                Assert.Equal(submitted.Job.JobId, retry.Job!.JobId);
                Assert.Single(await reopened.AgentExecutionJobStore.QueryAsync(new("s", "t", "a")));
            }

            Task<AgentKernel> OpenKernelAsync()
            {
                IAgentRuntimeStore runtime = OpenStore(backend, root);
                return AgentKernelBuilder.Create().WithRuntimeStore(runtime)
                    .WithRunJobStore(new AgentExecutionStartCoordinatorTests.HeldJobs((IAgentRunJobStore)runtime))
                    .WithModelClient(new NeverModel())
                    .WithToolExecutor(new AgentExecutionStartCoordinatorTests.NeverTool())
                    .WithToolCatalog(new StaticToolCatalog([])).BuildAsync();
            }
        }
        finally { DeleteRoot(root); }
    }

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("file", false)]
    [InlineData("file", true)]
    public async Task JobResult_ReopenRetainsTypedNonSuccessWithoutClaimingCompletion(string backend, bool optedIn)
    {
        string root = CreateRoot();
        try
        {
            IAgentRuntimeStore runtime = OpenStore(backend, root);
            IAgentRunJobStore jobs = (IAgentRunJobStore)runtime;
            SessionDescriptor session = await runtime.GetOrCreateSessionAsync("s", Agent);
            ConversationThread thread = await runtime.GetOrCreateAsync(session, "t");
            GoalContinuityOptions? policy = optedIn ? new(2) : null;
            AgentRunRequest request = Request(new AgentRunOptions("r") { GoalContinuity = policy });
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentRunJobDescriptor job = new("r", AgentRunJobKind.Run, AgentRunJobStatus.Queued, "a", "s", "t", now);
            Assert.True(await jobs.CreateAsync(job, new("r", AgentRunJobKind.Run, Agent, request)));
            AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(
                await jobs.TryAcquireAsync("r", "worker", TimeSpan.FromMinutes(5), now));
            GoalContinuityResult? continuity = optedIn ? new(GoalContinuityStopReason.NeedVerification,
                "goal.need_verification", 1,
                new(GoalContinuityRecommendation.ReturnCandidate, ["observed-tool"], "", "candidate.return")) : null;
            AgentRunResult result = new(session, thread with { Status = ConversationThreadStatus.Completed },
                null, [], null, null, false) { GoalContinuity = continuity };
            Assert.NotNull(await jobs.TryFinalizeAttemptAsync(AgentRunJobLeaseIdentity.FromDescriptor(acquired),
                acquired with { Status = AgentRunJobStatus.Failed, CompletedAtUtc = now.AddSeconds(1) },
                result, now.AddSeconds(1)));

            IAgentRunJobStore reopened = (IAgentRunJobStore)OpenStore(backend, root);
            AgentRunJobPayload payload = Assert.IsType<AgentRunJobPayload>(await reopened.GetPayloadAsync("r"));
            Assert.Equal(policy, payload.RunRequest?.Options?.GoalContinuity);
            AgentRunResult restored = Assert.IsType<AgentRunResult>(await reopened.GetResultAsync("r"));
            Assert.False(restored.IsCompleted);
            Assert.Equal(AgentRunJobStatus.Failed, (await reopened.GetAsync("r"))!.Status);
            Assert.Equal(JsonSerializer.Serialize(continuity), JsonSerializer.Serialize(restored.GoalContinuity));
            if (!optedIn) Assert.DoesNotContain("GoalContinuity", JsonSerializer.Serialize(restored));
        }
        finally { DeleteRoot(root); }
    }

    private static AgentRunRequest Request(AgentRunOptions? options) => new("s",
        new MultimodalMessage("m", MessageRole.User, [new TextMessagePart("goal")], Timestamp), "t", Options: options);

    private static MultimodalMessage ReplaceOnlyGoalBody(MultimodalMessage original)
    {
        // Equal-length text is the sole mutation: identity, timestamp, role and shape
        // must not let a fingerprint omission hide behind another changed field.
        Assert.Equal("goal", original.GetPrimaryText());
        MultimodalMessage changed = original with { Parts = [new TextMessagePart("plan")] };
        Assert.Equal(original.MessageId, changed.MessageId);
        Assert.Equal(original.CreatedAtUtc, changed.CreatedAtUtc);
        Assert.Equal(original.Role, changed.Role);
        Assert.Equal(original.Name, changed.Name);
        Assert.Equal(original.ToolCallId, changed.ToolCallId);
        Assert.Equal(original.ToolCalls, changed.ToolCalls);
        Assert.Equal(original.Parts.Count, changed.Parts.Count);
        Assert.Equal(original.GetPrimaryText().Length, changed.GetPrimaryText().Length);
        Assert.NotEqual(original.GetPrimaryText(), changed.GetPrimaryText());
        return changed;
    }

    private static IAgentRuntimeStore OpenStore(string backend, string root) => backend == "sqlite"
        ? new SqliteAgentStore(Path.Combine(root, "kernel.db"))
        : new FileSystemAgentStore(Path.Combine(root, "files"));

    private static string CreateRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "goal-continuity-persistence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private sealed class NeverModel : IModelClient
    {
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Persistence/re-entry must not invoke a model.");
    }
}
