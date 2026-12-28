using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using Xunit.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationFeedbackRuntimeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SatisfiedAfterApproval_CommitsOriginalPreparedRequest_WithOrWithoutFeedbackRun(bool throughFeedback)
    {
        await using Fixture f = await Fixture.CreateAsync();
        ApprovalRequest firstApproval = Assert.IsType<ApprovalRequest>((await f.StartAsync(requestApproval: true)).PendingApproval);
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
        AgentRunResult firstReturn = await f.ContinueApprovalAsync(firstApproval, ApprovalDecisionKind.Approved,
            requestId: "first-approved-continuation");
        Assert.Equal(GoalContinuityStopReason.NeedVerification, firstReturn.GoalContinuity!.StopReason);
        AgentExecutionSnapshot firstBoundary = await f.CurrentAsync();
        string originalRun = firstBoundary.Admission!.RunId;

        if (throughFeedback)
        {
            f.Model.Enqueue(Step.HighTool);
            ExecutionVerificationAdvanceResult corrective = await f.Kernel.TryAdvanceVerificationFeedbackAsync(new(Fixture.Scope,
                Fixture.ExecutionId, firstBoundary.Record.Version, firstBoundary.AcceptedExitReceipt!.ExitReceiptId));
            string correctiveDiagnostic = DescribeAdvance("not-satisfied", corrective, f.Verifier);
            output.WriteLine(correctiveDiagnostic);
            Assert.True(corrective.Disposition == ExecutionVerificationAdvanceDisposition.JobSubmitted, correctiveDiagnostic);
            ApprovalRequest secondApproval = Assert.IsType<ApprovalRequest>((await f.WaitResultAsync(corrective.Job!.JobId)).PendingApproval);
            Assert.NotEqual(firstApproval.ApprovalId, secondApproval.ApprovalId);
            Assert.NotEqual(originalRun, (await f.CurrentAsync()).Admission!.RunId);
            f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
            AgentRunResult secondReturn = await f.ContinueApprovalAsync(secondApproval, ApprovalDecisionKind.Approved,
                requestId: "second-approved-continuation");
            Assert.Equal(GoalContinuityStopReason.NeedVerification, secondReturn.GoalContinuity!.StopReason);
        }

        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionAdmissionPhase.Closed, before.Admission!.Phase);
        Assert.Equal(ExecutionActivationKind.ApprovalResume, before.Admission.ActivationReceipt!.Kind);
        Assert.Equal(throughFeedback ? 2 : 1, before.References.ApprovalIds.Count);
        Assert.Equal(throughFeedback ? 16 : 8, ExecutionIterationBudgetRules.ReservedIterationSlots(before.IterationBudget!));
        string budget = JsonSerializer.Serialize(before.IterationBudget);
        IReadOnlyList<AgentRunJobDescriptor> originalJobs = await f.JobsAsync();
        string jobs = JsonSerializer.Serialize(originalJobs);
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        string tools = JsonSerializer.Serialize(await f.ToolStatesAsync());
        int modelCalls = f.Model.Requests.Count, toolCalls = f.Tool.Calls;
        f.Sources.StrictStoredInspection = true;
        f.Verifier.Conclusion = ExecutionVerificationConclusion.Satisfied;
        ExecutionVerificationRequest expectedVerification = Assert.IsType<ExecutionVerificationRequest>(
            ExecutionVerificationFeedbackRules.CreateRequest(before));

        // This is deliberately one attempt. A failure must expose the original submit result,
        // rather than being hidden by a successful recovery call.
        ExecutionVerificationAdvanceResult result = await f.Kernel.TryAdvanceVerificationFeedbackAsync(new(Fixture.Scope,
            Fixture.ExecutionId, before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId));
        AgentExecutionSnapshot after = await f.CurrentAsync();
        string diagnostic = DescribeAdvance(throughFeedback ? "feedback-and-second-approval" : "initial-approval", result, f.Verifier);
        output.WriteLine(diagnostic);
        output.WriteLine("Durable terminalization: " + JsonSerializer.Serialize(after.Terminalization));
        Assert.True(result.Disposition == ExecutionVerificationAdvanceDisposition.Succeeded, diagnostic);

        ExecutionVerificationPreparedOutcome prepared = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Verifier.Prepared);
        Assert.Equal(expectedVerification, prepared.Feedback.Request);
        Assert.Equal(before.Record.Version, prepared.Request.ExpectedExecutionVersion);
        Assert.Equal(before.AcceptedExitReceipt.ExitReceiptId, prepared.Request.AcceptedExitReceiptId);
        Assert.Equal(Fixture.Scope, prepared.Request.Scope);
        Assert.Equal(Fixture.ExecutionId, prepared.Request.AgentExecutionId);
        Assert.Equal(before.Record.GoalAnchorRef, prepared.Request.HostVerdict.GoalAnchorRef);
        Assert.Equal(AgentExecutionTerminalOutcome.Succeeded, prepared.Request.HostVerdict.Outcome);
        Assert.Equal(prepared.Feedback.VerificationRef, prepared.Request.HostVerdict.VerificationRef);
        Assert.Equal(prepared.Request, after.Terminalization!.Request);
        Assert.Equal(prepared.Request, result.Terminalization!.Snapshot!.Terminalization!.Request);
        Assert.Equal(JsonSerializer.Serialize(after.Terminalization), JsonSerializer.Serialize(f.Verifier.ConfirmedReceipt));
        Assert.Equal(AgentExecutionLifecycleState.Completed, after.Record.LifecycleState);
        Assert.Equal(1, f.Verifier.Prepares);
        Assert.Equal(1, f.Verifier.PreparedAuthorizations);
        Assert.Equal(1, f.Verifier.Confirms);
        Assert.Equal(0, f.Sources.GenericReadsWhilePrepared);
        Assert.Equal(throughFeedback ? 2 : 1, f.Verifier.Evaluations);
        Assert.Equal(modelCalls, f.Model.Requests.Count);
        Assert.Equal(toolCalls, f.Tool.Calls);
        Assert.Equal(budget, JsonSerializer.Serialize(after.IterationBudget));
        Assert.Equal(jobs, JsonSerializer.Serialize(await f.JobsAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(tools, JsonSerializer.Serialize(await f.ToolStatesAsync()));
        if (throughFeedback)
        {
            // Exercise the shared historical Job proof as a pure rule only. The original
            // nonterminal snapshot is retained above; no Abandon API or store write occurs.
            ExecutionContinuationRecord feedbackOwner = Assert.Single(before.Continuations, operation =>
                operation.Intent == ExecutionContinuationIntent.VerificationFeedback);
            AgentRunJobDescriptor feedbackJob = Assert.Single(originalJobs, job => job.JobId == feedbackOwner.Plan.RunId);
            Assert.Equal(AgentRunJobKind.Run, feedbackJob.Kind);
            AgentExecutionAbandonRequest proofCheck = new(Fixture.Scope, Fixture.ExecutionId, "pure-historical-job-proof",
                before.Record.Version, "fixture.proof_check");
            AgentExecutionAbandonResult valid = AgentExecutionAbandonRules.Apply(before, proofCheck, originalJobs);
            Assert.Equal(AgentExecutionAbandonDisposition.Abandoned, valid.Disposition);
            Assert.Empty(valid.Issues);

            AgentExecutionAbandonResult wrongJobKind = AgentExecutionAbandonRules.Apply(before, proofCheck,
                originalJobs.Select(job => job.JobId == feedbackJob.JobId ? job with { Kind = AgentRunJobKind.ResumeApproval } : job).ToArray());
            Assert.Equal(AgentExecutionAbandonDisposition.Unknown, wrongJobKind.Disposition);
            Assert.Contains("abandon.job_exit_unproven", wrongJobKind.Issues);
            AgentExecutionSnapshot wrongActivation = before with
            {
                Continuations = before.Continuations.Select(operation => operation.RequestId == feedbackOwner.RequestId
                    ? operation with { Plan = operation.Plan with { ActivationId = "unrelated-feedback-activation" } } : operation).ToArray()
            };
            AgentExecutionAbandonResult wrongOwner = AgentExecutionAbandonRules.Apply(wrongActivation, proofCheck, originalJobs);
            Assert.Equal(AgentExecutionAbandonDisposition.Unknown, wrongOwner.Disposition);
            Assert.Contains("abandon.job_exit_unproven", wrongOwner.Issues);
            output.WriteLine("Pure proof checks: " + JsonSerializer.Serialize(new
            {
                valid = valid.Disposition.ToString(), wrongJobKind = wrongJobKind.Disposition.ToString(),
                wrongJobKindIssues = wrongJobKind.Issues, wrongActivation = wrongOwner.Disposition.ToString(),
                wrongActivationIssues = wrongOwner.Issues
            }));

            AgentExecutionSnapshot stillTerminal = await f.CurrentAsync();
            Assert.Equal(after.Record.Version, stillTerminal.Record.Version);
            Assert.Equal(JsonSerializer.Serialize(after.Terminalization), JsonSerializer.Serialize(stillTerminal.Terminalization));
            Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(stillTerminal));
            Assert.Null(stillTerminal.Abandon);
            Assert.Equal(jobs, JsonSerializer.Serialize(originalJobs));
        }
    }

    private static string DescribeAdvance(string stage, ExecutionVerificationAdvanceResult result, StoredVerifier verifier) =>
        JsonSerializer.Serialize(new
        {
            stage, disposition = result.Disposition.ToString(), result.Issues,
            terminalizationDisposition = result.Terminalization?.Disposition.ToString(),
            terminalizationIssues = result.Terminalization?.Issues,
            preparedRequest = verifier.Prepared?.Request,
            verifier.Prepares, verifier.PreparedAuthorizations, verifier.Confirms
        });

    [Theory]
    [InlineData("initial", false)]
    [InlineData("normal", false)]
    [InlineData("feedback", false)]
    [InlineData("approval", false)]
    [InlineData("approval", true)]
    [InlineData("feedback-approval", false)]
    [InlineData("feedback-approval", true)]
    public async Task StoredInspection_UsesExactDurableActivation_WithoutDispatchingWork(string boundary, bool approvalMessage)
    {
        await using Fixture f = await Fixture.CreateAsync();
        AgentRunResult initial = await f.StartAsync(requestApproval: boundary == "approval");
        ApprovalRequest? approval = initial.PendingApproval;
        if (boundary == "normal") await f.NormalAsync();
        if (boundary.StartsWith("feedback", StringComparison.Ordinal))
        {
            if (boundary == "feedback-approval") f.Model.Enqueue(Step.HighTool);
            else f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
            ExecutionVerificationAdvanceResult advanced = await f.AdvanceAsync(await f.CurrentAsync());
            approval = (await f.WaitResultAsync(advanced.Job!.JobId)).PendingApproval;
        }
        MultimodalMessage? decisionMessage = approvalMessage
            ? MultimodalMessageFactory.Text(MessageRole.User, "Approve this adjustment under the existing criteria.") : null;
        if (approval is not null)
        {
            f.Model.Enqueue(Step.Candidate, Step.AssessReturn);
            AgentRunResult resumed = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved, decisionMessage);
            Assert.Equal(GoalContinuityStopReason.NeedVerification, resumed.GoalContinuity!.StopReason);
        }

        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(ExecutionAdmissionPhase.Closed, before.Admission!.Phase);
        Assert.Equal(ExecutionExitClassification.Returned, before.AcceptedExitReceipt!.Classification);
        string aggregate = JsonSerializer.Serialize(before);
        string budget = JsonSerializer.Serialize(before.IterationBudget);
        string jobs = JsonSerializer.Serialize(await f.JobsAsync());
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        string tools = JsonSerializer.Serialize(await f.ToolStatesAsync());
        int modelCalls = f.Model.Requests.Count, toolCalls = f.Tool.Calls;
        int verifierCalls = f.Verifier.Evaluations;
        int authorizations = f.Sources.Authorizations.Count;
        f.Sources.StrictStoredInspection = true;
        f.Verifier.Conclusion = ExecutionVerificationConclusion.Indeterminate;

        ExecutionVerificationAdvanceResult inspected = await f.Kernel.TryAdvanceVerificationFeedbackAsync(new(Fixture.Scope,
            Fixture.ExecutionId, before.Record.Version, before.AcceptedExitReceipt.ExitReceiptId));

        Assert.True(inspected.Disposition == ExecutionVerificationAdvanceDisposition.Indeterminate,
            inspected.Disposition + ":" + string.Join(",", inspected.Issues ?? []));
        Assert.Null(inspected.Job);
        Assert.Null(inspected.Feedback);
        Assert.Null(inspected.Terminalization);
        Assert.Equal(verifierCalls + 1, f.Verifier.Evaluations);
        Assert.Equal(modelCalls, f.Model.Requests.Count);
        Assert.Equal(toolCalls, f.Tool.Calls);
        Assert.Equal(aggregate, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(budget, JsonSerializer.Serialize((await f.CurrentAsync()).IterationBudget));
        Assert.Equal(jobs, JsonSerializer.Serialize(await f.JobsAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(tools, JsonSerializer.Serialize(await f.ToolStatesAsync()));
        ExecutionContinuationAuthorizationRequest[] inspections = f.Sources.Authorizations.Skip(authorizations).ToArray();
        Assert.Equal(2, inspections.Length); // The exact source is reread before and after stored evaluation.
        Assert.All(inspections, request =>
        {
            Assert.NotNull(request.VerificationInspection);
            Assert.NotEqual(request.RequestId, request.GoalContext.ActivationRequestId);
            Assert.Equal(approval is null ? ExecutionActivationKind.Run : ExecutionActivationKind.ApprovalResume,
                request.GoalContext.ActivationKind);
            if (approval is not null) AssertMessage(decisionMessage, request.GoalContext.ActivationUserMessage);
        });
        HashSet<string> operationIds = before.Continuations.Select(operation => operation.RequestId)
            .Append(before.Start!.RequestId).ToHashSet(StringComparer.Ordinal);
        ExecutionContinuationAuthorizationRequest[] ordinary = f.Sources.Authorizations
            .Where(request => operationIds.Contains(request.RequestId)).ToArray();
        Assert.NotEmpty(ordinary);
        Assert.All(ordinary, request =>
        {
            Assert.Null(request.VerificationInspection);
            Assert.Equal(request.RequestId, request.GoalContext.ActivationRequestId);
            Assert.DoesNotContain("\"VerificationInspection\"", JsonSerializer.Serialize(request));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRun_ProjectsDurableObservation_AndKeepsLatestRealControl(bool normalResume)
    {
        await using Fixture f = await Fixture.CreateAsync();
        await f.StartAsync();
        string startPayload = JsonSerializer.Serialize((await f.CurrentAsync()).StartPayload);
        if (normalResume) await f.NormalAsync();
        AgentExecutionSnapshot predecessor = await f.CurrentAsync();
        f.Model.Enqueue(Step.Candidate, Step.AssessReturn);

        ExecutionVerificationAdvanceResult advanced = await f.AdvanceAsync(predecessor);
        AgentRunResult result = await f.WaitResultAsync(advanced.Job!.JobId);

        Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(normalResume ? 24 : 16, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget!));
        Assert.Equal(startPayload, JsonSerializer.Serialize(final.StartPayload));
        Assert.Equal(normalResume ? 2 : 1, (await f.HistoryAsync()).Count(message => message.Role == MessageRole.User));
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.GetPrimaryText().Contains(Fixture.Gap, StringComparison.Ordinal));
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        ModelCompletionRequest[] requests = f.Model.Requests.Where(request =>
            request.Messages.Any(message => message.GetPrimaryText().Contains(Fixture.Gap, StringComparison.Ordinal))).ToArray();
        Assert.Equal(2, requests.Length); // action and assessment both see the durable observation
        Assert.All(requests, request =>
        {
            Assert.Equal(JsonSerializer.Serialize(f.Agent), JsonSerializer.Serialize(request.Agent));
            MultimodalMessage observation = Assert.Single(request.Messages, message =>
                message.GetPrimaryText().Contains(Fixture.Gap, StringComparison.Ordinal));
            Assert.Equal(MessageRole.System, observation.Role);
            Assert.Contains("execution_verification_feedback_v1", observation.GetPrimaryText());
            Assert.Contains("grants no permissions", observation.GetPrimaryText());
        });
        GoalContinuityContextRequest[] contexts = f.Sources.Contexts.Where(context => context.VerificationFeedback is not null).ToArray();
        Assert.NotEmpty(contexts);
        Assert.All(contexts, context =>
        {
            Assert.Null(context.ActivationUserMessage);
            Assert.Null(context.BudgetSegment);
            Assert.Equal(normalResume ? "real-control" : f.Start.StartRequestId, context.ControlSources[^1].RequestId);
            Assert.Equal(context.ControlSources[^1].RequestId, context.VerificationFeedback!.RealControl.SourceRequestId);
            Assert.Equal(context.RunId, context.VerificationFeedback.RunId);
        });
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Approved)]
    [InlineData(ApprovalDecisionKind.Rejected)]
    public async Task ApprovalInFeedbackRun_PreservesAllocationAndDeliveryProof(ApprovalDecisionKind decision)
    {
        await using Fixture f = await Fixture.CreateAsync();
        await f.StartAsync();
        f.Model.Enqueue(Step.HighTool);
        ExecutionVerificationAdvanceResult advanced = await f.AdvanceAsync(await f.CurrentAsync());
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.WaitResultAsync(advanced.Job!.JobId)).PendingApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        string allocation = JsonSerializer.Serialize(waiting.IterationBudget);
        int modelCalls = f.Model.Requests.Count;
        if (decision == ApprovalDecisionKind.Approved) f.Model.Enqueue(Step.Candidate, Step.AssessReturn);

        AgentRunResult result = await f.ContinueApprovalAsync(approval, decision);

        AgentExecutionSnapshot final = await f.CurrentAsync();
        Assert.Equal(allocation, JsonSerializer.Serialize(final.IterationBudget));
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(final.IterationBudget!));
        ExecutionContinuationRecord resumed = final.Continuations.Single(operation => operation.RequestId == "feedback-approval");
        Assert.Equal(waiting.Admission!.RunId, resumed.Plan.RunId);
        Assert.Single((await f.HistoryAsync()), message => message.Role == MessageRole.User);
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.GetPrimaryText().Contains(Fixture.Gap, StringComparison.Ordinal));
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, f.Tool.Calls);
        Assert.Equal(decision == ApprovalDecisionKind.Approved ? 1 : 0, (await f.ToolStatesAsync()).Count);
        if (decision == ApprovalDecisionKind.Rejected)
        {
            Assert.Equal(modelCalls, f.Model.Requests.Count);
            Assert.Empty(result.ToolResults);
            Assert.DoesNotContain(await f.HistoryAsync(), message => message.Role == MessageRole.Tool);
        }
        GoalContinuityContextRequest[] contexts = f.Sources.Contexts.Where(context => context.ActivationRequestId == resumed.RequestId).ToArray();
        Assert.NotEmpty(contexts);
        Assert.All(contexts, context =>
        {
            VerificationFeedbackActivationProof proof = Assert.IsType<VerificationFeedbackActivationProof>(context.VerificationFeedback);
            Assert.Equal(advanced.Feedback!.SourceAdmissionId, proof.SourceAdmissionId);
            Assert.Equal(advanced.Feedback.SourceActivationId, proof.SourceActivationId);
            Assert.Equal(resumed.Plan.AdmissionId, proof.CurrentAdmissionId);
            Assert.Equal(resumed.Plan.ActivationId, proof.CurrentActivationId);
            Assert.NotEqual(proof.SourceAdmissionId, proof.CurrentAdmissionId);
            Assert.Single(context.ControlSources);
            Assert.Null(context.ActivationUserMessage);
        });
    }

    [Theory]
    [InlineData("envelope", false)]
    [InlineData("reference", false)]
    [InlineData("envelope", true)]
    [InlineData("reference", true)]
    public async Task TamperedRuntimeFeedback_FailsBeforeModelToolOrSyntheticHistory(string mutation, bool approvalResume)
    {
        await using Fixture f = await Fixture.CreateAsync();
        await f.StartAsync();
        ApprovalRequest? approval = null;
        if (approvalResume)
        {
            f.Model.Enqueue(Step.HighTool);
            ExecutionVerificationAdvanceResult original = await f.AdvanceAsync(await f.CurrentAsync());
            approval = Assert.IsType<ApprovalRequest>((await f.WaitResultAsync(original.Job!.JobId)).PendingApproval);
        }
        IAgentExecutionBoundaryStore view = DispatchProxy.Create<IAgentExecutionBoundaryStore, TamperedFeedbackView>();
        TamperedFeedbackView proxy = (TamperedFeedbackView)view;
        proxy.Inner = f.Store;
        proxy.Mutation = mutation;
        ((DefaultAgentWorkflowRuntime)f.Kernel.Runtime).ConfigureExecutionBoundaryStore(view);
        int modelCalls = f.Model.Requests.Count;
        if (approval is null)
        {
            ExecutionVerificationAdvanceResult advanced = await f.AdvanceAsync(await f.CurrentAsync());
            Assert.Equal(AgentRunJobStatus.Failed, (await f.WaitJobAsync(advanced.Job!.JobId)).Status);
        }
        else
        {
            AgentRunResult result = await f.ContinueApprovalAsync(approval, ApprovalDecisionKind.Approved);
            Assert.Equal(GoalContinuityStopReason.SourceConflict, result.GoalContinuity!.StopReason);
            Assert.Empty(result.ToolResults);
        }
        Assert.True(proxy.MaskedReads > 0);
        Assert.Equal(modelCalls, f.Model.Requests.Count);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.ToolStatesAsync());
        Assert.Single((await f.HistoryAsync()), message => message.Role == MessageRole.User);
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.GetPrimaryText().Contains(Fixture.Gap, StringComparison.Ordinal));
    }

    private enum Step { Candidate, AssessReturn, HighTool }

    private sealed class Fixture : IAsyncDisposable
    {
        internal static readonly AgentExecutionScope Scope = new("feedback-runtime-session", "feedback-runtime-agent");
        internal const string ExecutionId = "feedback-runtime-execution", ThreadId = "feedback-runtime-thread";
        internal const string ToolId = "record.adjust", Gap = "Stored record still has the wrong approved value.";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "feedback-runtime-" + Guid.NewGuid().ToString("N"));
        public FileSystemAgentStore Store { get; private set; } = null!;
        public AgentKernel Kernel { get; private set; } = null!;
        public AgentProfile Agent { get; } = AgentProfile.CreateBasic(Scope.AgentId, "Feedback agent", "Keep the original goal and constraints.", new(MaxToolIterations: 8));
        public AgentExecutionStartRequest Start { get; private set; } = null!;
        public SourceAdapter Sources { get; private set; } = null!;
        public StoredVerifier Verifier { get; } = new();
        public ScriptedModel Model { get; private set; } = null!;
        public CountingExecutor Tool { get; } = new();

        public static async Task<Fixture> CreateAsync()
        {
            Fixture f = new();
            f.Store = new(f._root);
            f.Sources = new(f.Store) { HasPreparedOutcome = () => f.Verifier.Prepared is not null };
            f.Model = new(f.Store);
            ExecutionBudgetRuntimeBinding runtime = new(f.Model.Capabilities.ProviderName, f.Model.Capabilities.ModelName,
                ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "configuration-v1", "runtime-v1");
            ExecutionBudgetStorageReadiness readiness = new(((IAgentExecutionIterationBudgetStore)f.Store).BudgetStoreDescriptor.StorageIdentity,
                "feedback-test-deployment", "isolated-feedback-test", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
            f.Kernel = await AgentKernelBuilder.Create().WithRuntimeStore(f.Store).WithModelClient(f.Model)
                .WithToolExecutor(f.Tool).WithToolCatalog(new StaticToolCatalog([new(ToolId, "Adjust", "Isolated approval-gated adjustment", ToolRiskLevel.High)]))
                .WithGoalContinuityContextProvider(f.Sources).WithExecutionContinuationAuthorizationProvider(f.Sources)
                .WithExecutionBudgetRuntimeBinding(runtime).WithExecutionBudgetStorageReadiness(readiness)
                .WithExecutionOutcomeVerificationProvider(f.Verifier).WithExecutionVerifiedOutcomeHost(f.Verifier).BuildAsync();
            SessionDescriptor session = await f.Kernel.ConversationStore.GetOrCreateSessionAsync(Scope.SessionId, f.Agent);
            await f.Kernel.ThreadStateStore.GetOrCreateAsync(session, ThreadId);
            Assert.Equal(AgentExecutionWriteOutcome.Created,
                (await f.Kernel.CreateAgentExecutionAsync(new(Scope, ExecutionId, "goal", ThreadId))).Outcome);
            ExecutionVerificationFeedbackPolicy feedbackPolicy = new("verification-consent", "v1", "criteria-owner", "approved-value",
                "v1", Hash("criteria"), "stored-verifier", "v1", "stored-observations", "v1");
            f.Start = new(Scope, ExecutionId, "start", 1, f.Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Set the approved value, subject to approval; report observations."),
                    ThreadId, Options: new AgentRunOptions { GoalContinuity = new(2),
                        ExecutionIterationBudget = new(24, "budget-consent", "v1") { VerificationFeedbackPolicy = feedbackPolicy } }));
            f.Sources.Original = f.Start.RunRequest.UserMessage;
            f.Sources.Policy = feedbackPolicy;
            return f;
        }

        public async Task<AgentRunResult> StartAsync(bool requestApproval = false)
        {
            if (requestApproval) Model.Enqueue(Step.HighTool);
            else Model.Enqueue(Step.Candidate, Step.AssessReturn);
            AgentExecutionStartResult submitted = await Kernel.StartAgentExecutionAsync(Start);
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition + ":" + string.Join(",", submitted.Issues));
            AgentRunResult result = await WaitResultAsync(submitted.Job!.JobId);
            if (!requestApproval) Assert.Equal(GoalContinuityStopReason.NeedVerification, result.GoalContinuity!.StopReason);
            return result;
        }

        public async Task NormalAsync()
        {
            AgentExecutionSnapshot current = await CurrentAsync();
            Model.Enqueue(Step.Candidate, Step.AssessReturn);
            AgentExecutionContinuationResult submitted = await Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId, "real-control",
                current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.NormalResume, Agent,
                new(Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "Keep the same criteria and use only the approved adjustment."), ThreadId)));
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition + ":" + string.Join(",", submitted.Issues));
            await WaitResultAsync(submitted.Job!.JobId);
        }

        public async Task<ExecutionVerificationAdvanceResult> AdvanceAsync(AgentExecutionSnapshot current)
        {
            ExecutionVerificationAdvanceResult advanced = await Kernel.TryAdvanceVerificationFeedbackAsync(new(Scope, ExecutionId,
                current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId));
            Assert.True(advanced.Disposition == ExecutionVerificationAdvanceDisposition.JobSubmitted,
                advanced.Disposition + ":" + string.Join(",", advanced.Issues ?? []));
            return advanced;
        }

        public async Task<AgentRunResult> ContinueApprovalAsync(ApprovalRequest approval, ApprovalDecisionKind decision,
            MultimodalMessage? userMessage = null, string requestId = "feedback-approval")
        {
            Dictionary<string, string> metadata = new(approval.Metadata!)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.FromDecision(decision),
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, (await Kernel.ApprovalStore.TryRecordDecisionAsync(approval,
                new(approval.ApprovalId, decision, DateTimeOffset.UtcNow, UserMessage: userMessage,
                    Code: ApprovalResolutionCodes.FromDecision(decision), Metadata: metadata))).Outcome);
            AgentExecutionSnapshot current = await CurrentAsync();
            AgentExecutionContinuationResult submitted = await Kernel.ContinueAgentExecutionAsync(new(Scope, ExecutionId, requestId,
                current.Record.Version, current.AcceptedExitReceipt!.ExitReceiptId, ExecutionContinuationIntent.ApprovalContinuation,
                Agent, ApprovalRequest: new(Scope.SessionId, ThreadId, approval.ApprovalId, decision, UserMessage: userMessage)));
            Assert.True(submitted.Disposition == AgentExecutionContinuationDisposition.JobSubmitted, submitted.Disposition + ":" + string.Join(",", submitted.Issues));
            return await WaitResultAsync(submitted.Job!.JobId);
        }

        public async Task<AgentExecutionSnapshot> CurrentAsync() => Assert.IsType<AgentExecutionSnapshot>(await Kernel.GetAgentExecutionAsync(Scope, ExecutionId));
        public Task<IReadOnlyList<MultimodalMessage>> HistoryAsync() => Kernel.ConversationStore.GetMessagesAsync(ThreadId, 256);
        public Task<IReadOnlyList<ToolExecutionState>> ToolStatesAsync() => ((IToolExecutionStateStore)Store).QueryToolExecutionStatesAsync(new(Scope.SessionId, ThreadId, Scope.AgentId));
        public Task<IReadOnlyList<AgentRunJobDescriptor>> JobsAsync() => ((IAgentRunJobStore)Store).QueryAsync(new(Fixture.Scope.SessionId, ThreadId, Fixture.Scope.AgentId));
        public async Task<AgentRunJobDescriptor> WaitJobAsync(string jobId)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            while (true)
            {
                AgentRunJobDescriptor job = Assert.IsType<AgentRunJobDescriptor>(await Kernel.GetJobAsync(jobId, timeout.Token));
                if (job.CompletedAtUtc is not null && job.LeaseUntilUtc is null &&
                    job.Status is AgentRunJobStatus.Completed or AgentRunJobStatus.Failed or AgentRunJobStatus.WaitingForApproval) return job;
                await Task.Delay(10, timeout.Token);
            }
        }
        public async Task<AgentRunResult> WaitResultAsync(string jobId)
        {
            Assert.Null((await WaitJobAsync(jobId)).Error);
            return Assert.IsType<AgentRunResult>(await Kernel.GetJobResultAsync(jobId));
        }
        public async ValueTask DisposeAsync()
        {
            if (Kernel is not null) await Kernel.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private sealed class SourceAdapter(FileSystemAgentStore store) : IGoalContinuityContextProvider, IExecutionContinuationAuthorizationProvider
    {
        public MultimodalMessage Original { get; set; } = null!;
        public ExecutionVerificationFeedbackPolicy Policy { get; set; } = null!;
        public bool StrictStoredInspection { get; set; }
        public Func<bool>? HasPreparedOutcome { get; init; }
        public int GenericReadsWhilePrepared;
        public ConcurrentQueue<GoalContinuityContextRequest> Contexts { get; } = new();
        public ConcurrentQueue<ExecutionContinuationAuthorizationRequest> Authorizations { get; } = new();
        public async Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default)
        {
            Contexts.Enqueue(request);
            if (HasPreparedOutcome?.Invoke() == true) { Interlocked.Increment(ref GenericReadsWhilePrepared); return null; }
            if (StrictStoredInspection) ValidateStoredContext(await SnapshotAsync(cancellationToken), request);
            return new(request.AgentExecutionId, request.GoalAnchorRef, Original.MessageId, Hash(Original),
                request.ControlSources[^1].UserMessage.MessageId, Hash(request.ControlSources), Original.GetPrimaryText(),
                request.ControlSources.Select(source => source.UserMessage.GetPrimaryText()).ToArray());
        }
        public async Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(ExecutionContinuationAuthorizationRequest request,
            CancellationToken cancellationToken = default)
        {
            Authorizations.Enqueue(request);
            if (HasPreparedOutcome?.Invoke() == true) { Interlocked.Increment(ref GenericReadsWhilePrepared); return null; }
            IReadOnlyList<GoalContinuityControlSource> controls = request.GoalContext.ControlSources;
            if (StrictStoredInspection)
            {
                AgentExecutionSnapshot snapshot = await SnapshotAsync(cancellationToken);
                controls = ValidateStoredContext(snapshot, request.GoalContext);
                ExecutionVerificationRequest inspection = Assert.IsType<ExecutionVerificationRequest>(request.VerificationInspection);
                Assert.Equal(ExecutionVerificationFeedbackRules.CreateRequest(snapshot), inspection);
                Assert.Equal(snapshot.Scope, request.Scope);
                Assert.Equal(snapshot.Record.AgentExecutionId, request.AgentExecutionId);
                Assert.Equal(snapshot.Start!.RequestId, request.StartRequestId);
                Assert.Equal(snapshot.IterationBudget!.Policy, request.Policy);
                Assert.Equal(snapshot.IterationBudget.PolicyFingerprint, request.PolicyFingerprint);
                Assert.Equal(ExecutionBudgetActivationOrigin.VerificationFeedback, request.Origin);
                Assert.Equal(inspection.VerificationRequestId, request.RequestId);
                Assert.Equal(inspection.VerificationRequestId, request.RequestFingerprint);
                Assert.Equal(snapshot.Record.Version, inspection.ExpectedExecutionVersion);
                Assert.Equal(snapshot.AcceptedExitReceipt!.ExitReceiptId, inspection.AcceptedExitReceiptId);
                Assert.Equal(snapshot.Admission!.AdmissionId, inspection.AdmissionId);
                Assert.Equal(snapshot.Admission.RunId, inspection.RunId);
                Assert.Equal(snapshot.Admission.ActivationReceipt!.ActivationId, inspection.ActivationId);
                Assert.Equal(snapshot.AcceptedExitReceipt.EntryVersion, inspection.EntryVersion);
                Assert.Equal(snapshot.AcceptedExitReceipt.EntryFingerprint, inspection.EntryFingerprint);
                Assert.Equal(ExecutionVerificationFeedbackRules.ControlChainIdentity(controls), inspection.ControlChainIdentity);
            }
            else if (request.VerificationInspection is null)
                Assert.Equal(request.RequestId, request.GoalContext.ActivationRequestId);
            ExecutionVerificationAuthorizationBinding binding = new(ExecutionVerificationFeedbackRules.PolicyIdentity(Policy),
                ExecutionVerificationFeedbackRules.ControlChainIdentity(controls));
            Assert.Equal(binding, request.VerificationFeedbackBinding);
            return new(request.Scope,
                request.AgentExecutionId, request.StartRequestId, request.Policy.AuthorizationSourceRef, request.Policy.AuthorizationRevision,
                request.PolicyFingerprint, ExecutionContinuationAuthorizationDisposition.Allowed, Original.MessageId, Hash(Original),
                controls[^1].UserMessage.MessageId, Hash(controls),
                "permission-v1", "environment-v1", "configuration-v1", "runtime-v1")
            { VerificationFeedbackBinding = binding };
        }

        private async Task<AgentExecutionSnapshot> SnapshotAsync(CancellationToken cancellationToken) =>
            Assert.IsType<AgentExecutionSnapshot>(await ((IAgentExecutionStore)store).GetAsync(Fixture.Scope, Fixture.ExecutionId, cancellationToken));

        private static IReadOnlyList<GoalContinuityControlSource> ValidateStoredContext(AgentExecutionSnapshot snapshot,
            GoalContinuityContextRequest context)
        {
            ExecutionStartRecord start = Assert.IsType<ExecutionStartRecord>(snapshot.Start);
            ExecutionAdmissionClaim admission = Assert.IsType<ExecutionAdmissionClaim>(snapshot.Admission);
            RunExitReceipt exit = Assert.IsType<RunExitReceipt>(snapshot.AcceptedExitReceipt);
            Assert.Equal(ExecutionAdmissionPhase.Closed, admission.Phase);
            Assert.Equal(ExecutionExitClassification.Returned, exit.Classification);
            Assert.Equal(exit.AdmissionId, admission.AdmissionId);
            Assert.Equal(exit.RunId, admission.RunId);
            Assert.Equal(exit.ActivationId, admission.ActivationReceipt!.ActivationId);
            Assert.Equal(snapshot.Record.Version, exit.CommittedExecutionVersion);
            Assert.Equal(snapshot.Scope, context.Scope);
            Assert.Equal(snapshot.Record.AgentExecutionId, context.AgentExecutionId);
            Assert.Equal(snapshot.Record.PrimaryThreadId, context.ThreadId);
            Assert.Equal(snapshot.Record.GoalAnchorRef, context.GoalAnchorRef);
            Assert.Equal(start.RequestId, context.StartRequestId);
            Assert.Equal(admission.RunId, context.RunId);
            AgentRunRequest original = snapshot.StartPayload!.Payload.RunRequest!;
            AssertMessage(original.UserMessage, context.OriginalGoalMessage);

            ExecutionContinuationRecord? owner = admission.AdmissionId == start.Plan.AdmissionId ? null :
                Assert.Single(snapshot.Continuations, operation => operation.Plan.AdmissionId == admission.AdmissionId);
            ExecutionContinuationPlan plan = owner?.Plan ?? start.Plan;
            AgentRunJobPayload payload = owner is null ? snapshot.StartPayload.Payload :
                Assert.Single(snapshot.ContinuationPayloads, record => record.RequestId == owner.RequestId).Payload;
            Assert.Equal(plan.AdmissionId, admission.AdmissionId);
            Assert.Equal(plan.ActivationId, admission.ActivationReceipt.ActivationId);
            Assert.Equal(plan.RunId, admission.RunId);
            Assert.Equal(owner?.RequestId ?? start.RequestId, context.ActivationRequestId);
            Assert.Equal(admission.ActivationReceipt.Kind, context.ActivationKind);
            MultimodalMessage? activationMessage = owner?.Intent switch
            {
                ExecutionContinuationIntent.ApprovalContinuation => payload.ApprovalResumeRequest!.UserMessage,
                ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback => null,
                _ => payload.RunRequest!.UserMessage
            };
            AssertMessage(activationMessage, context.ActivationUserMessage);

            List<GoalContinuityControlSource> controls = [];
            string cursor = admission.AdmissionId;
            HashSet<string> visited = new(StringComparer.Ordinal);
            while (cursor != start.Plan.AdmissionId)
            {
                Assert.True(visited.Add(cursor), "The stored control lineage must be acyclic.");
                ExecutionContinuationRecord operation = Assert.Single(snapshot.Continuations, value => value.Plan.AdmissionId == cursor);
                if (operation.Intent == ExecutionContinuationIntent.NormalResume)
                    controls.Add(new(operation.RequestId, operation.Plan.RunId,
                        Assert.Single(snapshot.ContinuationPayloads, value => value.RequestId == operation.RequestId).Payload.RunRequest!.UserMessage));
                cursor = Assert.Single(snapshot.ExitReceipts, receipt => receipt.ExitReceiptId == operation.PredecessorExitReceiptId).AdmissionId;
            }
            controls.Add(new(start.RequestId, start.Plan.RunId, original.UserMessage));
            controls.Reverse();
            Assert.Equal(controls.Count, context.ControlSources.Count);
            Assert.Equal(ExecutionVerificationFeedbackRules.ControlChainIdentity(controls),
                ExecutionVerificationFeedbackRules.ControlChainIdentity(context.ControlSources));
            Assert.Equal(JsonSerializer.Serialize(ExecutionIterationBudgetRules.CreateSegmentProof(snapshot, admission.AdmissionId)),
                JsonSerializer.Serialize(context.BudgetSegment));
            Assert.Equal(JsonSerializer.Serialize(ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(snapshot, admission.AdmissionId)),
                JsonSerializer.Serialize(context.VerificationFeedback));
            return controls;
        }
    }

    private sealed class StoredVerifier : IExecutionOutcomeVerificationProvider, IExecutionVerifiedOutcomeHost
    {
        private readonly ConcurrentDictionary<string, ExecutionVerificationFeedback> _records = new();
        private readonly object _outcomeGate = new();
        public ExecutionVerificationConclusion Conclusion { get; set; } = ExecutionVerificationConclusion.NotSatisfied;
        public int Evaluations;
        public int Prepares, PreparedAuthorizations, Confirms;
        public ExecutionVerificationPreparedOutcome? Prepared { get; private set; }
        public AgentExecutionTerminalizationRecord? ConfirmedReceipt { get; private set; }
        public Task<ExecutionVerificationPreparedOutcomeResult> GetPreparedOutcomeAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            lock (_outcomeGate)
                return Task.FromResult(Prepared is null
                    ? new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Absent)
                    : new ExecutionVerificationPreparedOutcomeResult(Prepared.Feedback.Request == request
                        ? ExecutionVerificationPreparedOutcomeDisposition.Prepared : ExecutionVerificationPreparedOutcomeDisposition.Conflict,
                        Freeze(Prepared)));
        }
        public Task<ExecutionVerificationPreparedOutcomeResult> PrepareAsync(ExecutionVerificationFeedback feedback,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Prepares);
            Assert.Equal(ExecutionVerificationConclusion.Satisfied, feedback.Conclusion);
            Assert.True(_records.TryGetValue(feedback.Request.VerificationRequestId, out ExecutionVerificationFeedback? stored));
            Assert.Equal(JsonSerializer.Serialize(stored), JsonSerializer.Serialize(feedback));
            lock (_outcomeGate)
            {
                if (Prepared is not null && JsonSerializer.Serialize(Prepared.Feedback) != JsonSerializer.Serialize(feedback))
                    return Task.FromResult(new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Conflict));
                Prepared ??= Freeze(new ExecutionVerificationPreparedOutcome("runtime-host-outcome", Hash(feedback), feedback,
                    new(feedback.Request.Scope, feedback.Request.AgentExecutionId, "runtime-host-terminal-request",
                        feedback.Request.ExpectedExecutionVersion, feedback.Request.AcceptedExitReceiptId,
                        new(AgentExecutionTerminalOutcome.Succeeded, "goal", feedback.VerificationRef, "fixture.verified"))));
                return Task.FromResult(new ExecutionVerificationPreparedOutcomeResult(ExecutionVerificationPreparedOutcomeDisposition.Prepared,
                    Freeze(Prepared)));
            }
        }
        public Task<PreparedTerminalizationAuthorizationResult> AuthorizePreparedSubmissionAsync(PreparedTerminalizationAuthorizationContext context,
            CancellationToken cancellationToken = default)
        {
            lock (_outcomeGate)
            {
                ExecutionVerificationPreparedOutcome prepared = Assert.IsType<ExecutionVerificationPreparedOutcome>(Prepared);
                Assert.Equal(JsonSerializer.Serialize(prepared), JsonSerializer.Serialize(context.Outcome));
                string identity = ExecutionVerificationFeedbackRules.PreparedContextIdentity(new(prepared));
                Assert.Equal(identity, context.ContextIdentity);
                Interlocked.Increment(ref PreparedAuthorizations);
                return Task.FromResult(new PreparedTerminalizationAuthorizationResult(identity, PreparedTerminalizationAuthorizationDisposition.Allowed));
            }
        }
        public Task ConfirmCommittedAsync(ExecutionVerificationPreparedOutcome outcome, AgentExecutionTerminalizationRecord receipt,
            CancellationToken cancellationToken = default)
        {
            lock (_outcomeGate)
            {
                Assert.Equal(JsonSerializer.Serialize(Prepared), JsonSerializer.Serialize(outcome));
                Assert.Equal(outcome.Request, receipt.Request);
                Assert.True(receipt.CommittedExecutionVersion > outcome.Request.ExpectedExecutionVersion);
                if (ConfirmedReceipt is not null)
                    Assert.Equal(JsonSerializer.Serialize(ConfirmedReceipt), JsonSerializer.Serialize(receipt));
                ConfirmedReceipt ??= Freeze(receipt);
                Interlocked.Increment(ref Confirms);
                return Task.CompletedTask;
            }
        }
        private static T Freeze<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
        public Task<ExecutionVerificationEvaluationResult> GetOrEvaluateStoredEvidenceAsync(ExecutionVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Evaluations);
            // Synthetic durable evidence is already present; this fixture never inspects an external target.
            ExecutionVerificationFeedback feedback = _records.GetOrAdd(request.VerificationRequestId, _ => Create(request, Conclusion));
            return Task.FromResult(new ExecutionVerificationEvaluationResult(ExecutionVerificationEvaluationDisposition.Available, feedback));
        }
        private static ExecutionVerificationFeedback Create(ExecutionVerificationRequest request, ExecutionVerificationConclusion conclusion)
        {
            ExecutionVerificationEvidenceReference evidence = new("fixture-observer", "record-one", "v1", request.Scope,
                request.AgentExecutionId, request.RunId, "record-target", "source-v1",
                Hash(conclusion == ExecutionVerificationConclusion.Satisfied ? "approved value" : "wrong value"), Hash("current candidate coverage"),
                request.Policy.ObservationGrantRef, request.Policy.ObservationGrantRevision);
            ExecutionVerificationEvidenceManifest manifest = new(request.VerificationRequestId, Hash("manifest"),
                ExecutionVerificationFeedbackRules.CriteriaIdentity(request.Policy), request.ControlChainIdentity, [evidence]);
            manifest = manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };
            return new(request, conclusion,
                new(request.Policy.VerifierAuthority, request.VerificationRequestId, request.Policy.VerifierRevision, "sha256:" + Hash("stored verification")),
                manifest, Hash(conclusion == ExecutionVerificationConclusion.Satisfied ? "approved value" : "wrong approved value"),
                conclusion == ExecutionVerificationConclusion.Satisfied ? "" : Fixture.Gap);
        }
    }

    private sealed class ScriptedModel(FileSystemAgentStore store) : IModelClient, IModelClientCapabilityProvider
    {
        private readonly ConcurrentQueue<Step> _steps = new();
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public ModelClientCapabilities Capabilities { get; } = new("feedback-fixture", "model-v1", SupportsToolCalling: true, ToolCallFormat: ModelToolCallFormat.ProviderNative);
        public void Enqueue(params Step[] steps) { foreach (Step step in steps) _steps.Enqueue(step); }
        public async Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            Assert.True(_steps.TryDequeue(out Step step), "Unexpected extra model invocation.");
            Assert.Equal(step == Step.AssessReturn, request.ResponseFormat?.Name == "goal_continuity_assessment_v1");
            if (step == Step.HighTool)
            {
                ToolCall call = new("adjust-" + Requests.Count, Fixture.ToolId, "{}");
                return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: [call]), [call]);
            }
            IReadOnlyList<ToolExecutionState> tools = await ((IToolExecutionStateStore)store).QueryToolExecutionStatesAsync(
                new(Fixture.Scope.SessionId, Fixture.ThreadId, Fixture.Scope.AgentId), cancellationToken);
            string text = step == Step.AssessReturn ? JsonSerializer.Serialize(new
            {
                recommendation = "return", toolExecutionIds = tools.Select(tool => tool.ExecutionId).ToArray(), nextStep = "", reasonCode = "candidate.ready"
            }) : "Candidate requires independent verification.";
            return new(MultimodalMessageFactory.Text(MessageRole.Assistant, text), []);
        }
    }

    private sealed class CountingExecutor : IToolExecutor
    {
        public int Calls;
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, "Approved adjustment executed."));
        }
    }

    public class TamperedFeedbackView : DispatchProxy
    {
        internal IAgentExecutionBoundaryStore Inner { get; set; } = null!;
        internal string Mutation { get; set; } = "envelope";
        internal int MaskedReads;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result = targetMethod!.Invoke(Inner, args);
            return targetMethod.Name == nameof(IAgentExecutionStore.GetAsync) ? MaskAsync((Task<AgentExecutionSnapshot?>)result!) : result;
        }
        private async Task<AgentExecutionSnapshot?> MaskAsync(Task<AgentExecutionSnapshot?> read)
        {
            AgentExecutionSnapshot? snapshot = await read;
            if (snapshot is null || !snapshot.Continuations.Any(operation => operation.VerificationFeedback is not null)) return snapshot;
            Interlocked.Increment(ref MaskedReads);
            return Mutation == "envelope" ? snapshot with
            {
                Continuations = snapshot.Continuations.Select(operation => operation.VerificationFeedback is { } feedback ?
                    operation with { VerificationFeedback = feedback with { GapSummary = "Altered observation" } } : operation).ToArray()
            } : snapshot with
            {
                ContinuationPayloads = snapshot.ContinuationPayloads.Select(payload => payload.Payload.VerificationFeedbackRef is { } reference ?
                    payload with { Payload = payload.Payload with { VerificationFeedbackRef = reference with { CanonicalFeedbackIdentity = Hash("tampered") } } } : payload).ToArray()
            };
        }
    }

    private static void AssertMessage(MultimodalMessage? expected, MultimodalMessage? actual)
    {
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        Assert.Equal(expected?.GetPrimaryText(), actual?.GetPrimaryText());
    }

    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)))).ToLowerInvariant();
}
