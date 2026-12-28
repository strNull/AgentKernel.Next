using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationFeedbackCoordinatorTests
{
    [Fact]
    public async Task Satisfied_UsesHostRequestAndDurableReceipt_WithoutAnotherRun()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, result.Disposition);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(1, f.Host.Confirms);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Equal(f.Host.Prepared!.Request, (await f.CurrentAsync()).Terminalization!.Request);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task DurableIndeterminate_StopsWithoutAnotherJobOrTerminalVerdict()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Null(f.Host.Prepared);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task NotSatisfied_ReusesOriginalOperation_AndSemanticRepeatStopsAtNoProgress()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        AgentExecutionSnapshot first = await f.StartAsync();
        ExecutionVerificationAdvanceResult next = await f.AdvanceAsync(first);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.JobSubmitted, next.Disposition);
        await f.WaitAsync(next.Job!.JobId);
        ExecutionVerificationAdvanceResult replay = await f.AdvanceAsync(first);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.JobSubmitted, replay.Disposition);
        Assert.Equal(next.Job.JobId, replay.Job!.JobId);
        Assert.Equal(1, f.Host.Evaluations);
        AgentExecutionSnapshot second = await f.CurrentAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.NoProgress, (await f.AdvanceAsync(second)).Disposition);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(second.IterationBudget!));
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100)), m => m.Role == MessageRole.User);
    }

    [Fact]
    public async Task PrepareResponseLost_ReopenFindsOriginalPendingBeforeGenericGate()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        ExecutionVerificationPreparedOutcome original = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(original, f.Host.Prepared);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task ConfirmResponseLost_ReentryConfirmsHistoricalReceiptWithoutReauthorizing()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterConfirm = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        Assert.NotNull((await f.CurrentAsync()).Terminalization);
        f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        f.Host.PreparedAuthorization = PreparedTerminalizationAuthorizationDisposition.Denied;
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(2, f.Host.Confirms);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
    }

    [Fact]
    public async Task RevokedDuringStoredEvaluation_DoesNotPrepareOrContinue()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.AfterEvaluate = () => f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, (await f.AdvanceAsync(before)).Disposition);
        Assert.Null(f.Host.Prepared);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparedRequestOrPurposeAuthorizationMismatch_NeverSubmits(bool requestMismatch)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        if (requestMismatch) f.Host.TamperPreparedRequest = true;
        else f.Host.TamperPreparedAuthorization = true;
        Assert.NotEqual(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Equal(0, f.Host.Confirms);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task EvidenceWithoutCausalCoverage_IsRejectedEvenWithSatisfiedLabel()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.OmitCausalCoverage = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Null(f.Host.Prepared);
    }

    [Theory]
    [InlineData(ExecutionVerificationConclusion.Satisfied, ExecutionVerificationAdvanceDisposition.Succeeded)]
    [InlineData(ExecutionVerificationConclusion.NotSatisfied, ExecutionVerificationAdvanceDisposition.BudgetLimitReached)]
    [InlineData(ExecutionVerificationConclusion.Indeterminate, ExecutionVerificationAdvanceDisposition.Indeterminate)]
    public async Task FullBudget_OnlyStoredSatisfiedEvidenceCanClose(ExecutionVerificationConclusion conclusion,
        ExecutionVerificationAdvanceDisposition expected)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 8);
        f.Host.Conclusion = conclusion;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(expected, (await f.AdvanceAsync(before)).Disposition);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots((await f.CurrentAsync()).IterationBudget!));
    }

    [Fact]
    public async Task InputManifestResponseLost_ReentryRetainsOriginalInputAfterNewEvidence()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterManifest = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        f.Host.EvidenceVersion = "source-version-new";
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal("source-version-1", Assert.Single(f.Host.Prepared!.Feedback.Manifest.Evidence).SourceVersion);
        Assert.Equal(2, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task PreparedLookupUnavailable_DoesNotPretendAbsentOrEvaluate()
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync();
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.LookupUnavailable = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(0, f.Host.Prepares);
        Assert.Single(await f.JobsAsync());
    }
}

/// <summary>Real isolated authority domain and runtime. Host callbacks use only immutable in-memory records;
/// the execution's normal Tool path is the sole observation producer.</summary>
internal sealed class VerificationFeedbackFixture : IAsyncDisposable
{
    internal static readonly AgentExecutionScope Scope = new("verification-session", "verification-agent");
    internal const string ExecutionId = "verification-execution", ThreadId = "verification-thread", ToolId = "test.observe";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "verification-feedback-" + Guid.NewGuid().ToString("N"));
    internal string Root => _root;
    internal FileSystemAgentStore Store { get; private set; } = null!;
    internal AgentKernel Kernel { get; private set; } = null!;
    internal AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Verifier test", "Original constraints", new(MaxToolIterations: 8));
    internal StoredHost Host { get; } = new();
    internal CandidateModel Model { get; private set; } = null!;
    internal ObservationTool Tool { get; } = new();
    internal ExecutionBudgetRuntimeBinding RuntimeBinding { get; private set; } = null!;
    internal ExecutionBudgetStorageReadiness Readiness { get; private set; } = null!;
    internal AgentExecutionStartRequest Start { get; private set; } = null!;
    private Action<AgentKernelBuilder>? _configureKernel;
    private bool _budgetExhaustion;
    private bool _enableApprovalTool;

    internal static async Task<VerificationFeedbackFixture> CreateAsync(int total = 24,
        Action<AgentKernelBuilder>? configureKernel = null,
        Func<ExecutionIterationBudgetPolicy, ExecutionIterationBudgetPolicy>? configureBudget = null,
        bool budgetExhaustion = false,
        bool enableApprovalTool = false)
    {
        VerificationFeedbackFixture f = new()
        {
            _configureKernel = configureKernel, _budgetExhaustion = budgetExhaustion,
            _enableApprovalTool = enableApprovalTool
        };
        f.Model = new(() => f.Store, budgetExhaustion);
        f.RuntimeBinding = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
            ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
        await f.OpenAsync();
        SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
        await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
        Assert.Equal(AgentExecutionWriteOutcome.Created,
            (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "original-goal", ThreadId))).Outcome);
        ExecutionIterationBudgetPolicy budget = new(total, "host-authorization", "authorization-v1")
        {
            VerificationFeedbackPolicy = new("verification-consent", "consent-v1", "criteria-authority", "criteria",
                "criteria-v1", "criteria-content", "stored-verifier", "verifier-v1", "stored-grant", "grant-v1")
        };
        f.Start = new(Scope, ExecutionId, "initial-start", 1, f.Agent,
            new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Inspect the stored observation under original constraints."),
                ThreadId, Options: new AgentRunOptions
                {
                    GoalContinuity = new(2),
                    ExecutionIterationBudget = configureBudget?.Invoke(budget) ?? budget
                }));
        f.Host.Original = f.Start.RunRequest.UserMessage;
        return f;
    }

    private async Task OpenAsync()
    {
        Store = new(_root);
        Readiness = new(((IAgentExecutionIterationBudgetStore)Store).BudgetStoreDescriptor.StorageIdentity,
            "verification-test-deployment", "isolated-test-store", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
        ToolDefinition[] catalog = _enableApprovalTool
            ? [new(ToolId, "Observe", "An isolated observation", ToolRiskLevel.Low),
                new("test.approved-adjustment", "Adjust", "An isolated approval-gated adjustment", ToolRiskLevel.High)]
            : [new(ToolId, "Observe", "An isolated observation", ToolRiskLevel.Low)];
        AgentKernelBuilder builder = AgentKernelBuilder.Create().WithRuntimeStore(Store).WithModelClient(Model).WithToolExecutor(Tool)
            .WithToolCatalog(new StaticToolCatalog(catalog))
            .WithGoalContinuityContextProvider(Host).WithExecutionContinuationAuthorizationProvider(Host)
            .WithExecutionBudgetRuntimeBinding(RuntimeBinding).WithExecutionBudgetStorageReadiness(Readiness)
            .WithExecutionOutcomeVerificationProvider(Host).WithExecutionVerifiedOutcomeHost(Host);
        _configureKernel?.Invoke(builder);
        Kernel = await builder.BuildAsync();
    }

    internal async Task ReopenAsync() { await Kernel.DisposeAsync(); await OpenAsync(); }
    internal async Task ReopenWithoutAdditionalConfigurationAsync()
    {
        _configureKernel = null;
        await ReopenAsync();
    }
    internal FileSystemAgentStore OpenAdditionalStore() => new(_root);
    internal async Task<AgentExecutionSnapshot> StartAsync()
    {
        AgentExecutionStartResult result = await Kernel.StartAgentExecutionAsync(Start);
        Assert.True(result.Disposition == AgentExecutionContinuationDisposition.JobSubmitted,
            result.Disposition + ": " + string.Join(",", result.Issues));
        await WaitAsync(result.Job!.JobId);
        return await CurrentAsync();
    }
    internal async Task<AgentExecutionSnapshot> CurrentAsync() =>
        Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
    internal ExecutionVerificationAdvanceRequest Request(AgentExecutionSnapshot snapshot) =>
        new(Scope, ExecutionId, snapshot.AcceptedExitReceipt!.CommittedExecutionVersion, snapshot.AcceptedExitReceipt.ExitReceiptId);
    internal Task<ExecutionVerificationAdvanceResult> AdvanceAsync(AgentExecutionSnapshot snapshot) =>
        Kernel.TryAdvanceVerificationFeedbackAsync(Request(snapshot));
    internal Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() => ((IAgentRunJobStore)Store).QueryAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
    internal async Task WaitAsync(string jobId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        while (true)
        {
            AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await ((IAgentRunJobStore)Store).GetAsync(jobId, timeout.Token));
            if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null && job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed)
            {
                Assert.Null(job.Error);
                AgentRunResult result = Assert.IsType<AgentRunResult>(await ((IAgentRunJobStore)Store).GetResultAsync(jobId, timeout.Token));
                GoalContinuityStopReason expected = _budgetExhaustion
                    ? Tool.UnknownEffect ? GoalContinuityStopReason.NeedReconciliation : GoalContinuityStopReason.BudgetExhausted
                    : GoalContinuityStopReason.NeedVerification;
                if (result.GoalContinuity?.StopReason != expected)
                {
                    IReadOnlyList<ToolExecutionState> effects = await ((IToolExecutionStateStore)Store)
                        .QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId), timeout.Token);
                    AgentExecutionSnapshot? execution = await Kernel.GetAgentExecutionAsync(Scope, ExecutionId, timeout.Token);
                    string diagnostic = JsonSerializer.Serialize(new
                    {
                        expected,
                        actual = result.GoalContinuity?.StopReason,
                        reasonCode = result.GoalContinuity?.ReasonCode,
                        modelCalls = Model.Calls,
                        toolCalls = Tool.Calls,
                        lifecycle = execution?.Record.LifecycleState,
                        exitClassification = execution?.AcceptedExitReceipt?.Classification,
                        blockingReferences = execution?.AcceptedExitReceipt?.AuthoritySeal.BlockingReferenceIds,
                        effects = effects.Select(effect => new
                        {
                            effect.Preparation.ToolId,
                            effect.Preparation.Iteration,
                            effect.Lifecycle,
                            effect.EffectKnowledge,
                            coherent = ToolExecutionStateRules.IsCoherentTerminal(effect),
                            success = effect.Result?.Success,
                            failureKind = effect.Result?.FailureKind
                        }).ToArray()
                    });
                    Assert.True(result.GoalContinuity?.StopReason == expected, diagnostic);
                }
                return;
            }
            await Task.Delay(10, timeout.Token);
        }
    }
    public async ValueTask DisposeAsync()
    {
        await Kernel.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    internal sealed class StoredHost : IGoalContinuityContextProvider, IExecutionContinuationAuthorizationProvider,
        IExecutionOutcomeVerificationProvider, IExecutionVerifiedOutcomeHost
    {
        private readonly ConcurrentDictionary<string, ExecutionVerificationFeedback> _records = new();
        private readonly ConcurrentDictionary<string, ExecutionVerificationEvidenceManifest> _manifests = new();
        internal MultimodalMessage Original { get; set; } = null!;
        internal ExecutionVerificationConclusion Conclusion { get; set; } = ExecutionVerificationConclusion.Satisfied;
        internal ExecutionContinuationAuthorizationDisposition Authorization { get; set; } = ExecutionContinuationAuthorizationDisposition.Allowed;
        internal PreparedTerminalizationAuthorizationDisposition PreparedAuthorization { get; set; } = PreparedTerminalizationAuthorizationDisposition.Allowed;
        internal ExecutionVerificationPreparedOutcome? Prepared { get; private set; }
        internal int Evaluations, Prepares, PreparedAuthorizations, Confirms, GenericReadsWhilePrepared;
        internal bool ThrowAfterPrepare, ThrowAfterConfirm, ThrowAfterManifest, LookupUnavailable,
            TamperPreparedRequest, TamperPreparedAuthorization, OmitCausalCoverage;
        internal string EvidenceVersion = "source-version-1";
        internal Action? AfterEvaluate;
        internal Func<ExecutionVerificationRequest, CancellationToken, Task>? BeforeEvaluate;
        internal Func<ExecutionVerificationFeedback, ExecutionVerificationFeedback>? TransformFeedback;
        internal Func<PreparedTerminalizationAuthorizationContext, CancellationToken, Task>? BeforePreparedAuthorization;

        internal void ReplacePreparedFeedbackForTest(Func<ExecutionVerificationFeedback, ExecutionVerificationFeedback> transform) =>
            Prepared = Prepared! with { Feedback = transform(Prepared!.Feedback) };

        internal bool HasEvaluation(ExecutionVerificationRequest request) =>
            _records.ContainsKey(request.VerificationRequestId);

        internal ExecutionVerificationEvidenceManifest GetManifest(ExecutionVerificationRequest request) =>
            _manifests.GetOrAdd(request.VerificationRequestId, _ =>
            {
                ExecutionVerificationEvidenceManifest input = new(request.VerificationRequestId, "", ExecutionVerificationFeedbackRules.CriteriaIdentity(request.Policy),
                    request.ControlChainIdentity, [new("stored-observation", "immutable-observation-" + request.RunId, "1", request.Scope,
                        request.AgentExecutionId, request.RunId, "test-target", EvidenceVersion, "stored-content-digest",
                        OmitCausalCoverage ? "" : "covers-candidate-version-1", request.Policy.ObservationGrantRef, request.Policy.ObservationGrantRevision)]);
                return input with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(input) };
            });

        public Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(ExecutionContinuationAuthorizationRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Prepared is not null) { GenericReadsWhilePrepared++; return Task.FromResult<ExecutionContinuationAuthorizationSnapshot?>(null); }
            return Task.FromResult<ExecutionContinuationAuthorizationSnapshot?>(new(request.Scope, request.AgentExecutionId, request.StartRequestId,
                request.Policy.AuthorizationSourceRef, request.Policy.AuthorizationRevision, request.PolicyFingerprint, Authorization,
                Original.MessageId, Hash(Original), request.GoalContext.ControlSources[^1].UserMessage.MessageId,
                Hash(request.GoalContext.ControlSources), "permission-v1", "environment-v1", "configuration-v1", "runtime-v1")
                { VerificationFeedbackBinding = request.VerificationFeedbackBinding });
        }
        public Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default)
        {
            if (Prepared is not null) { GenericReadsWhilePrepared++; return Task.FromResult<GoalContinuityContext?>(null); }
            return Task.FromResult<GoalContinuityContext?>(new(request.AgentExecutionId, request.GoalAnchorRef, Original.MessageId,
                Hash(Original), request.ControlSources[^1].UserMessage.MessageId, Hash(request.ControlSources), Original.GetPrimaryText(),
                request.ControlSources.Select(c => c.UserMessage.GetPrimaryText()).ToArray()));
        }
        public async Task<ExecutionVerificationEvaluationResult> GetOrEvaluateStoredEvidenceAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            Evaluations++;
            if (BeforeEvaluate is not null) await BeforeEvaluate(request, cancellationToken);
            ExecutionVerificationEvidenceManifest manifest = GetManifest(request);
            if (ThrowAfterManifest) { ThrowAfterManifest = false; throw new IOException("Injected loss after immutable input commit."); }
            ExecutionVerificationFeedback feedback = _records.GetOrAdd(request.VerificationRequestId, _ => new(request, Conclusion,
                new(request.Policy.VerifierAuthority, request.VerificationRequestId, "result-v1", "sha256:" + new string('a', 64)),
                manifest, "same-semantic-observation", Conclusion == ExecutionVerificationConclusion.NotSatisfied ? "The stored assertion differs from the criterion." : ""));
            AfterEvaluate?.Invoke();
            return new ExecutionVerificationEvaluationResult(ExecutionVerificationEvaluationDisposition.Available,
                TransformFeedback?.Invoke(feedback) ?? feedback);
        }
        public Task<ExecutionVerificationPreparedOutcomeResult> GetPreparedOutcomeAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(LookupUnavailable
                ? new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Unavailable) : Prepared is null
                ? new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Absent)
                : new(Prepared.Feedback.Request == request ? ExecutionVerificationPreparedOutcomeDisposition.Prepared :
                    ExecutionVerificationPreparedOutcomeDisposition.Conflict, Prepared));
        public Task<ExecutionVerificationPreparedOutcomeResult> PrepareAsync(ExecutionVerificationFeedback feedback,
            CancellationToken cancellationToken = default)
        {
            Prepares++;
            Prepared ??= new("host-operation", "exact-binding-generation-one", feedback,
                new(feedback.Request.Scope, feedback.Request.AgentExecutionId, "host-owned-terminal-request", feedback.Request.ExpectedExecutionVersion,
                    feedback.Request.AcceptedExitReceiptId, new(AgentExecutionTerminalOutcome.Succeeded, "original-goal", feedback.VerificationRef, "host.verified")));
            if (ThrowAfterPrepare) { ThrowAfterPrepare = false; throw new IOException("Injected response loss after durable prepare."); }
            return Task.FromResult(new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Prepared,
                TamperPreparedRequest ? Prepared with { Request = Prepared.Request with { ExpectedExecutionVersion = Prepared.Request.ExpectedExecutionVersion + 1 } } : Prepared));
        }
        public async Task<PreparedTerminalizationAuthorizationResult> AuthorizePreparedSubmissionAsync(PreparedTerminalizationAuthorizationContext context,
            CancellationToken cancellationToken = default)
        {
            PreparedAuthorizations++;
            Assert.Equal(JsonSerializer.Serialize(Prepared), JsonSerializer.Serialize(context.Outcome));
            if (BeforePreparedAuthorization is not null) await BeforePreparedAuthorization(context, cancellationToken);
            return new PreparedTerminalizationAuthorizationResult(TamperPreparedAuthorization ? "other-context" : context.ContextIdentity,
                PreparedAuthorization);
        }
        public Task ConfirmCommittedAsync(ExecutionVerificationPreparedOutcome outcome, AgentExecutionTerminalizationRecord receipt,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(JsonSerializer.Serialize(Prepared), JsonSerializer.Serialize(outcome));
            Assert.Equal(outcome.Request, receipt.Request);
            Confirms++;
            if (ThrowAfterConfirm) { ThrowAfterConfirm = false; throw new IOException("Injected response loss after Host confirm."); }
            return Task.CompletedTask;
        }
        private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    }

    internal sealed class CandidateModel(Func<FileSystemAgentStore> store, bool budgetExhaustion = false) : IModelClient, IModelClientCapabilityProvider
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        internal string? NextToolId { get; set; }
        public ModelClientCapabilities Capabilities { get; } = new("verification-test-provider", "verification-test-model", SupportsToolCalling: true,
            ToolCallFormat: ModelToolCallFormat.ProviderNative);
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Requests.Enqueue(request);
            if (request.ResponseFormat?.Name == "goal_continuity_assessment_v1")
            {
                Assert.False(budgetExhaustion, "The exhaustion scenario must reach the actual Run iteration limit without an assessment.");
                AgentExecutionSnapshot snapshot = (await ((IAgentExecutionStore)store()).GetAsync(Scope, ExecutionId, cancellationToken))!;
                IReadOnlyList<ToolExecutionState> states = await ((IToolExecutionStateStore)store()).QueryToolExecutionStatesAsync(
                    new(Scope.SessionId, ThreadId, Scope.AgentId), cancellationToken);
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, JsonSerializer.Serialize(new
                {
                    recommendation = "return", toolExecutionIds = states.Where(x => x.Preparation.RunId == snapshot.Admission!.RunId).Select(x => x.ExecutionId).ToArray(),
                    nextStep = "", reasonCode = "goal.stored_observation"
                })), []);
            }
            if (budgetExhaustion || request.Iteration == 0)
            {
                string toolId = NextToolId ?? ToolId;
                NextToolId = null;
                ToolCall call = new("observe-" + Calls, toolId, "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
            }
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "Candidate based on the recorded observation."), []);
        }
    }

    internal sealed class ObservationTool : IToolExecutor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool UnknownEffect { get; set; }
        internal string? ObservationContent { get; set; }
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            int ordinal = Interlocked.Increment(ref _calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, !UnknownEffect,
                ObservationContent ?? "Independent stored observation " + ordinal,
                Error: UnknownEffect ? "Synthetic effect not confirmed." : null));
        }
    }
}
