using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerifiedContinuationProcessTests
{
    [Theory]
    [InlineData("same-request")]
    [InlineData("different-request")]
    [InlineData("normal-resume")]
    [InlineData("budget-segment")]
    public async Task ExhaustedBoundary_RealProcessesPersistOneVerifiedReservationAndRejectBypasses(string competitorKind)
    {
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(total: 16,
            configureBudget: policy => policy with
            {
                VerificationFeedbackPolicy = policy.VerificationFeedbackPolicy! with
                { BudgetExhaustedVerification = ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 }
            }, budgetExhaustion: true);
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        f.Host.TransformFeedback = feedback => feedback with
        { ContinuationReadiness = ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue };
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationBoundaryKind.BudgetExhausted, before.AcceptedExitReceipt!.CheckpointBinding!.VerificationBoundary);
        string originalJobs = JsonSerializer.Serialize(await f.JobsAsync());
        string originalTools = await ToolStateAsync(f);
        int originalModelCalls = f.Model.Calls, originalToolCalls = f.Tool.Calls;
        ExecutionContinuationBindRequest request = await CreateVerifiedRequestAsync(f, before);
        ExecutionContinuationBindRequest competitor = CompetingRequest(before, request, competitorKind);

        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.NotEmpty(request.BudgetBinding!.PredecessorObservationFingerprints);
        // Exercise the aggregate gate before either process can win; this rules out a mere stale-version rejection.
        if (competitorKind != "same-request")
            Assert.Equal(ExecutionContinuationWriteOutcome.Conflict, ExecutionContinuationRules.Bind(before, competitor).Outcome);

        string[] outcomes = await RaceProcessesAsync(f.Root, request, competitor);
        Assert.Single(outcomes, outcome => outcome == "Bound");
        Assert.Single(outcomes, outcome => outcome == (competitorKind == "same-request" ? "Idempotent" : "Conflict"));
        if (competitorKind != "same-request")
            Assert.Equal(new[] { "Bound", "Conflict" }, outcomes);

        AgentExecutionSnapshot reopened = (await ((IAgentExecutionStore)f.OpenAdditionalStore()).GetAsync(before.Scope, before.Record.AgentExecutionId))!;
        Assert.Equal(before.Record.Version + 1, reopened.Record.Version);
        ExecutionContinuationRecord owner = Assert.Single(reopened.Continuations);
        Assert.Equal(request.RequestId, owner.RequestId);
        Assert.Equal(request.Plan, owner.Plan);
        Assert.Equal(JsonSerializer.Serialize(request.VerificationFeedback), JsonSerializer.Serialize(owner.VerificationFeedback));
        ExecutionContinuationPayload payload = Assert.Single(reopened.ContinuationPayloads);
        Assert.Equal(JsonSerializer.Serialize(new ExecutionContinuationPayload(request.RequestId, request.Payload)), JsonSerializer.Serialize(payload));
        Assert.Equal(2, reopened.IterationBudget!.Reservations.Count);
        ExecutionRunBudgetReservation reservation = reopened.IterationBudget.Reservations[1];
        Assert.Equal(ExecutionBudgetActivationOrigin.VerificationFeedback, reservation.SourceKind);
        Assert.Equal(request.RequestId, reservation.SourceRequestId);
        Assert.Equal(request.Plan.RunId, reservation.RunId);
        Assert.Equal(request.BudgetBinding.PredecessorObservationFingerprints, reservation.PredecessorObservationFingerprints);
        Assert.Equal(16, reopened.IterationBudget.Reservations.Sum(item => item.AllocatedIterationSlots));
        Assert.Equal(JsonSerializer.Serialize(before.Admission), JsonSerializer.Serialize(reopened.Admission));
        Assert.Equal(JsonSerializer.Serialize(before.AcceptedExitReceipt), JsonSerializer.Serialize(reopened.AcceptedExitReceipt));

        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent,
            (await f.OpenAdditionalStore().TryBindContinuationAsync(request)).Outcome);
        // A retry may generate a fresh proposal; the durable request winner retains its original plan.
        ExecutionContinuationWriteResult reproposed = await f.OpenAdditionalStore().TryBindContinuationAsync(request with
        {
            Plan = request.Plan with
            { AdmissionId = "unused-admission", ActivationId = "unused-activation", RunId = "must-not-create-another-run" }
        });
        Assert.Equal(ExecutionContinuationWriteOutcome.Idempotent, reproposed.Outcome);
        Assert.Equal(request.Plan, reproposed.Continuation!.Plan);
        Assert.Equal(ExecutionContinuationWriteOutcome.Conflict,
            (await f.OpenAdditionalStore().TryBindContinuationAsync(request with { Fingerprint = "changed-request-content" })).Outcome);
        Assert.Equal(JsonSerializer.Serialize(reopened),
            JsonSerializer.Serialize(await ((IAgentExecutionStore)f.OpenAdditionalStore()).GetAsync(before.Scope, before.Record.AgentExecutionId)));
        Assert.Equal(originalJobs, JsonSerializer.Serialize(await f.JobsAsync()));
        Assert.Equal(originalTools, await ToolStateAsync(f));
        Assert.Equal(originalModelCalls, f.Model.Calls);
        Assert.Equal(originalToolCalls, f.Tool.Calls);
    }

    private static async Task<ExecutionContinuationBindRequest> CreateVerifiedRequestAsync(
        VerificationFeedbackFixture f, AgentExecutionSnapshot snapshot)
    {
        ExecutionVerificationRequest verification = ExecutionVerificationFeedbackRules.CreateRequest(snapshot)!;
        ExecutionVerificationEvaluationResult evaluated = await f.Host.GetOrEvaluateStoredEvidenceAsync(verification);
        ExecutionVerificationFeedback feedback = Assert.IsType<ExecutionVerificationFeedback>(evaluated.Feedback);
        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(feedback));
        ExecutionVerificationFeedbackRef reference = ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
        string requestId = ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(verification);
        AgentRunRequest run = snapshot.StartPayload!.Payload.RunRequest! with
        {
            Options = snapshot.StartPayload.Payload.RunRequest!.Options! with
            { RunId = null, ExecutionAdmission = null, VerificationFeedbackRef = reference }
        };
        AgentExecutionContinuationRequest operation = new(snapshot.Scope, snapshot.Record.AgentExecutionId, requestId,
            snapshot.Record.Version, snapshot.AcceptedExitReceipt!.ExitReceiptId,
            ExecutionContinuationIntent.VerificationFeedback, f.Agent, run) { VerificationFeedback = feedback };
        ExecutionContinuationPlan plan = new("process-admission", "process-activation", "process-run")
        {
            ActivationPayloadIdentity = AgentExecutionActivationPayloadIdentity.ForRun(f.Agent,
                run with { Options = run.Options! with { RunId = "process-run" } })
        };
        // Reuse the coordinator's exact request digest without adding a production API for this storage test.
        MethodInfo fingerprintMethod = typeof(AgentExecutionContinuationCoordinator).GetMethod("Fingerprint",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.NotNull(fingerprintMethod);
        string fingerprint = Assert.IsType<string>(fingerprintMethod.Invoke(null, [operation]));
        ExecutionBudgetAuthority authority = new((IAgentExecutionIterationBudgetStore)f.Store,
            (IAgentRunJobStore)f.Store, (IToolExecutionStateStore)f.Store, f.Host, f.Host, f.Model,
            f.RuntimeBinding, f.Readiness, f.Host, f.Host, verificationJointAuthorityAvailable: true);
        ExecutionBudgetBinding binding = Assert.IsType<ExecutionBudgetBinding>(
            await authority.BindContinuationAsync(snapshot, operation, plan, fingerprint, default));
        IReadOnlyList<ToolExecutionState> actualTools = await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(
            new(snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId, snapshot.Scope.AgentId));
        Assert.Equal(ExecutionBudgetObservation.Fingerprints(actualTools, snapshot.AcceptedExitReceipt.RunId),
            binding.PredecessorObservationFingerprints);
        return new(requestId, snapshot.Scope, snapshot.Record.AgentExecutionId, snapshot.Record.Version,
            snapshot.AcceptedExitReceipt.ExitReceiptId, fingerprint,
            ExecutionIterationBudgetRules.GetContinuationSchema(snapshot.IterationBudget!.Policy),
            ExecutionContinuationIntent.VerificationFeedback, plan,
            new(requestId, AgentRunJobKind.Run, f.Agent, run) { VerificationFeedbackRef = reference })
        { VerificationFeedback = feedback, BudgetBinding = binding };
    }

    private static ExecutionContinuationBindRequest CompetingRequest(AgentExecutionSnapshot snapshot,
        ExecutionContinuationBindRequest request, string kind)
    {
        if (kind == "same-request") return request;
        if (kind == "different-request") return request with { RequestId = "different-request", Fingerprint = "different-request" };
        bool manual = kind == "normal-resume";
        string requestId = manual ? "ordinary-resume" : ExecutionIterationBudgetRules.CreateSegmentRequestId(
            snapshot.Scope, snapshot.Record.AgentExecutionId, snapshot.IterationBudget!.PolicyFingerprint, request.PredecessorExitReceiptId);
        ExecutionContinuationPlan plan = new("competing-admission", "competing-activation", "competing-run")
        {
            ActivationPayloadIdentity = AgentExecutionActivationPayloadIdentity.ForRun(request.Payload.Agent,
                request.Payload.RunRequest! with
                { Options = request.Payload.RunRequest!.Options! with { RunId = "competing-run", VerificationFeedbackRef = null } })
        };
        return request with
        {
            RequestId = requestId, Fingerprint = "competing-fingerprint",
            Intent = manual ? ExecutionContinuationIntent.NormalResume : ExecutionContinuationIntent.BudgetSegment,
            Plan = plan, VerificationFeedback = null,
            BudgetBinding = request.BudgetBinding! with
            {
                RealControl = manual ? new(requestId, plan.RunId, "new-control", "v1", "new-chain") : request.BudgetBinding!.RealControl,
                PredecessorObservationFingerprints = manual ? [] : request.BudgetBinding!.PredecessorObservationFingerprints
            },
            Payload = request.Payload with
            {
                JobId = requestId, VerificationFeedbackRef = null,
                RunRequest = request.Payload.RunRequest! with
                { Options = request.Payload.RunRequest.Options! with { VerificationFeedbackRef = null } }
            }
        };
    }

    private static async Task<string[]> RaceProcessesAsync(string directory,
        ExecutionContinuationBindRequest first, ExecutionContinuationBindRequest second)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentKernel.Next.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string helper = ProcessProbePath.Resolve(root!.FullName);
        Assert.True(File.Exists(helper));
        JsonSerializerOptions options = new() { Converters = { new ExecutionContinuationPayloadConverter() } };
        string firstPath = Path.Combine(directory, "verified-a.json"), secondPath = Path.Combine(directory, "verified-b.json");
        await File.WriteAllTextAsync(firstPath, JsonSerializer.Serialize(first, options));
        await File.WriteAllTextAsync(secondPath, JsonSerializer.Serialize(second, options));
        using Process a = Start(firstPath);
        using Process b = Start(secondPath);
        try
        {
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal("READY", await a.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal("READY", await b.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(a.StandardInput.WriteLineAsync("GO"), b.StandardInput.WriteLineAsync("GO"));
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(a.ExitCode == 0, await a.StandardError.ReadToEndAsync());
            Assert.True(b.ExitCode == 0, await b.StandardError.ReadToEndAsync());
            return [(await a.StandardOutput.ReadToEndAsync()).Trim(), (await b.StandardOutput.ReadToEndAsync()).Trim()];
        }
        finally
        {
            if (!a.HasExited) a.Kill(entireProcessTree: true);
            if (!b.HasExited) b.Kill(entireProcessTree: true);
        }

        Process Start(string requestPath)
        {
            ProcessStartInfo start = new("dotnet")
            { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { helper, directory, "verified-continuation", "budget-bind", requestPath, "continuation", "file" })
                start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }
    }

    private static async Task<string> ToolStateAsync(VerificationFeedbackFixture f) => JsonSerializer.Serialize(
        (await ((IToolExecutionStateStore)f.Store).QueryToolExecutionStatesAsync(new(VerificationFeedbackFixture.Scope.SessionId,
            VerificationFeedbackFixture.ThreadId, VerificationFeedbackFixture.Scope.AgentId))).OrderBy(tool => tool.ExecutionId));
}
