using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using static AgentKernel.Next.Core.Tests.StageHandoffTestFixture;

namespace AgentKernel.Next.Core.Tests;

public sealed class StageHandoffRuntimeTests
{
    [Fact]
    public async Task ReportAndWait_BindsActualContentToAcceptedCheckpoint_WithoutExecutionOrDeliveryClaims()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        AgentRunResult result = await f.StartAsync();
        AgentExecutionSnapshot snapshot = await f.CurrentAsync();
        ExecutionStageHandoffReport report = Assert.IsType<ExecutionStageHandoffReport>(result.StageHandoff);
        WorkflowCheckpoint checkpoint = Assert.IsType<WorkflowCheckpoint>(result.Checkpoint);

        Assert.Equal(ReportText, report.ReportText);
        Assert.Equal(ConfirmationPrompt, report.ConfirmationPrompt);
        Assert.Equal(Scope, report.Scope);
        Assert.Equal(ExecutionId, report.AgentExecutionId);
        Assert.Equal(snapshot.Admission!.RunId, report.RunId);
        Assert.Equal(snapshot.Admission.AdmissionId, report.AdmissionId);
        Assert.Equal(snapshot.Admission.ActivationReceipt!.ActivationId, report.ActivationId);
        Assert.Equal(checkpoint.CheckpointId, report.CheckpointId);
        Assert.Equal(checkpoint.LastAssistantMessageId, report.SourceAssistantMessageId);
        Assert.Equal("report-0", report.SourceToolCallId);
        Assert.False(string.IsNullOrWhiteSpace(report.ReportId));
        Assert.Same(checkpoint.StageHandoff, result.StageHandoff);
        Assert.Equal(WorkflowCheckpointKind.Completed, checkpoint.Kind);
        Assert.False(result.IsCompleted);
        Assert.Equal(GoalContinuityStopReason.NeedHumanInput, result.GoalContinuity!.StopReason);
        Assert.Equal("stage_handoff.awaiting_confirmation", result.GoalContinuity.ReasonCode);
        Assert.Equal(ExecutionAdmissionPhase.Closed, snapshot.Admission.Phase);
        Assert.Equal(ExecutionExitClassification.Returned, snapshot.AcceptedExitReceipt!.Classification);
        Assert.Equal(ExecutionVerificationBoundaryKind.Other, snapshot.AcceptedExitReceipt.CheckpointBinding!.VerificationBoundary);
        Assert.Equal(ExecutionCheckpointIdentity.Compute(checkpoint), snapshot.AcceptedExitReceipt.CheckpointBinding.CanonicalDigest);
        Assert.Equal(AgentExecutionLifecycleState.Active, snapshot.Record.LifecycleState);
        Assert.Null(snapshot.Terminalization);
        Assert.Null(result.PendingApproval);
        Assert.Null(result.PendingExternalInput);
        Assert.Equal(ConversationThreadStatus.Active, result.Thread.Status);
        Assert.Empty(result.ToolResults);
        Assert.Empty(await f.EffectsAsync());
        Assert.Equal(0, f.Tool.Calls);
        Assert.Equal(1, f.Model.Calls);
        Assert.Single(await f.JobsAsync());
        Assert.Empty(snapshot.Continuations);
        Assert.All(snapshot.Admission.Boundary!.WorkItems, work => Assert.Equal(ExecutionWorkOutcome.Settled, work.Outcome));
        Assert.Contains(Assert.Single(f.Model.Requests).AvailableTools, tool => tool.ToolId == ControlToolId);

        IReadOnlyList<MultimodalMessage> history = await f.HistoryAsync();
        MultimodalMessage source = Assert.Single(history, message => message.MessageId == report.SourceAssistantMessageId);
        Assert.Equal(MessageRole.Assistant, source.Role);
        ToolCall call = Assert.Single(source.ToolCalls!);
        Assert.Equal(report.SourceToolCallId, call.CallId);
        Assert.Equal(ControlToolId, call.ToolId);
        using JsonDocument arguments = JsonDocument.Parse(call.ArgumentsJson);
        Assert.Equal(report.ReportText, arguments.RootElement.GetProperty("reportText").GetString());
        Assert.Equal(report.ConfirmationPrompt, arguments.RootElement.GetProperty("confirmationPrompt").GetString());
        AssertProtocolPair(history, call.CallId);
        ProviderMessageProtocol.Validate(history);

        string before = JsonSerializer.Serialize(snapshot);
        string rawBefore = JsonSerializer.Serialize(history);
        var query = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Equal(snapshot.Record.Version, query.ExecutionVersion);
        Assert.Equal(snapshot.AcceptedExitReceipt.ExitReceiptId, query.ExitReceiptId);
        Assert.Equal(snapshot.AcceptedExitReceipt.CheckpointBinding.CanonicalDigest, query.CheckpointDigest);
        Assert.Equal(report, query.Report);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(rawBefore, JsonSerializer.Serialize(await f.HistoryAsync()));

        await f.ReopenAsync();
        var restored = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId, query.ExitReceiptId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, restored.Disposition);
        Assert.Equal(report, restored.Report);
        AgentRunResult storedResult = Assert.IsType<AgentRunResult>(await f.Kernel.GetJobResultAsync(f.LastJobId!));
        Assert.Equal(report, storedResult.StageHandoff);
        Assert.Equal(before, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(rawBefore, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task BackendWithoutJointVerificationCapability_RejectsEnrollmentBeforeReservation(string backend)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(backend);
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionStartResult result = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.Equal(AgentExecutionContinuationDisposition.Conflict, result.Disposition);
        Assert.Contains("start.operation_unproven", result.Issues);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(1, after.Record.Version);
        Assert.Null(after.Start);
        Assert.Null(after.Admission);
        Assert.Null(after.IterationBudget);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
        Assert.Empty(await f.JobsAsync());
        Assert.Equal(0, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task LastBudgetedIteration_CanReturnReportWithoutAnotherModelCallOrNewRun(int runLimit)
    {
        string[] script = Enumerable.Repeat("observe", runLimit - 1).Append("report").ToArray();
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: script, runLimit: runLimit);
        AgentRunResult result = await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.Equal(runLimit - 1, result.Checkpoint!.Iteration);
        Assert.Equal(GoalContinuityStopReason.NeedHumanInput, result.GoalContinuity!.StopReason);
        Assert.NotNull(result.StageHandoff);
        Assert.Equal(runLimit, f.Model.Calls);
        Assert.Equal(runLimit - 1, f.Tool.Calls);
        Assert.Equal(runLimit - 1, (await f.EffectsAsync()).Count);
        Assert.Single(before.IterationBudget!.Reservations);
        Assert.Equal(runLimit, ExecutionIterationBudgetRules.ReservedIterationSlots(before.IterationBudget));
        Assert.Equal(25, before.IterationBudget.Policy.MaxTotalIterationSlots);

        ExecutionBudgetAdvanceResult budget = await f.Kernel.TryAdvanceBudgetSegmentAsync(new(Scope, ExecutionId,
            before.Record.Version, before.AcceptedExitReceipt!.ExitReceiptId));
        Assert.NotEqual(ExecutionBudgetAdvanceDisposition.JobSubmitted, budget.Disposition);
        ExecutionVerificationAdvanceResult verification = await f.Kernel.TryAdvanceVerificationFeedbackAsync(new(Scope, ExecutionId,
            before.Record.Version, before.AcceptedExitReceipt.ExitReceiptId));
        Assert.Equal(ExecutionVerificationAdvanceDisposition.IneligibleBoundary, verification.Disposition);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(runLimit, f.Model.Calls);
    }

    [Fact]
    public async Task ExplicitNextStage_UsesFreshControlAndBudget_AndRetryDoesNotReplayReport()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["report", "report"]);
        ExecutionStageHandoffReport firstReport = (await f.StartAsync()).StageHandoff!;
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionContinuationRequest request = f.Resume(before);

        AgentExecutionContinuationResult submitted = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        AgentRunResult second = await f.WaitForResultAsync(submitted.Job!.JobId);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.NotEqual(firstReport.RunId, second.StageHandoff!.RunId);
        Assert.NotEqual(firstReport.ReportId, second.StageHandoff.ReportId);
        Assert.Equal(2, after.IterationBudget!.Reservations.Count);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget));
        Assert.Equal(25, after.IterationBudget.Policy.MaxTotalIterationSlots);
        ExecutionRunBudgetReservation successor = after.IterationBudget.Reservations[1];
        Assert.Equal(ExecutionBudgetActivationOrigin.ExplicitNormalResume, successor.SourceKind);
        Assert.Equal(request.ContinuationRequestId, successor.RealControl.SourceRequestId);
        Assert.NotEqual(before.IterationBudget!.Reservations[0].RealControl, successor.RealControl);
        Assert.Equal(ExecutionStageHandoffPolicy.ReportAndWaitV1,
            Assert.Single(after.ContinuationPayloads).Payload.RunRequest!.Options!.StageHandoff);
        ProviderMessageProtocol.Validate(f.Model.Requests.Last().Messages);
        AssertProtocolPair(f.Model.Requests.Last().Messages, firstReport.SourceToolCallId);

        string state = JsonSerializer.Serialize(after);
        string history = JsonSerializer.Serialize(await f.HistoryAsync());
        await f.ReopenAsync();
        AgentExecutionContinuationResult retry = await f.Kernel.ContinueAgentExecutionAsync(request);
        AssertSubmitted(retry.Disposition, retry.Issues);
        Assert.Equal(submitted.Job.JobId, retry.Job!.JobId);
        Assert.Equal(state, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(history, JsonSerializer.Serialize(await f.HistoryAsync()));
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Empty(await f.EffectsAsync());
        var historical = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId, before.AcceptedExitReceipt!.ExitReceiptId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.Historical, historical.Disposition);
        Assert.Equal(firstReport, historical.Report);
    }

    [Theory]
    [InlineData(ExecutionContinuationAuthorizationDisposition.NeedHumanInput)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Revoked)]
    public async Task ReportDoesNotOverrideCurrentAuthorization(ExecutionContinuationAuthorizationDisposition authority)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        f.Host.Authorization = authority;

        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(f.Resume(before))).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Model.Calls);
        Assert.Empty(await f.EffectsAsync());
    }

    [Fact]
    public async Task BudgetDoesNotRefillJustBecauseAReportWasSubmitted()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(total: 8);
        await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        Assert.NotEqual(AgentExecutionContinuationDisposition.JobSubmitted,
            (await f.Kernel.ContinueAgentExecutionAsync(f.Resume(before))).Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Model.Calls);
    }

    [Theory]
    [InlineData("{\"reportText\":")]
    [InlineData("{\"arguments\":\"{\\\"reportText\\\":\\\"report\\\",\\\"confirmationPrompt\\\":\\\"question\\\"}\"}")]
    [InlineData("{\"reportText\":\"\",\"confirmationPrompt\":\"question\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":\"  \"}")]
    [InlineData("{\"reportText\":\"report\"}")]
    [InlineData("{\"reportText\":\"report\",\"confirmationPrompt\":\"question\",\"extra\":true}")]
    [InlineData("{\"reportText\":\"report\",\"reportText\":\"different\",\"confirmationPrompt\":\"question\"}")]
    [InlineData("{\"reportText\":{},\"confirmationPrompt\":\"question\"}")]
    public async Task InvalidReport_ReturnsWithoutPublishableReceiptOrAutomaticRepair(string arguments)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        f.Model.ReportArguments = arguments;
        AgentRunResult result = await f.StartAsync();
        Assert.Null(result.StageHandoff);
        Assert.Equal(GoalContinuityStopReason.Indeterminate, result.GoalContinuity!.StopReason);
        Assert.Equal("stage_handoff.invalid", result.GoalContinuity.ReasonCode);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Empty(result.ToolResults);
        AssertProtocolPair(await f.HistoryAsync(), "report-0");
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task MixedControlAndRealToolBatch_IsRejectedAsAWhole_WithProtocolClosureAndZeroEffects()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["mixed"]);
        AgentRunResult result = await f.StartAsync();
        Assert.Null(result.StageHandoff);
        Assert.Equal("stage_handoff.invalid", result.GoalContinuity!.ReasonCode);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Empty(result.ToolResults);
        IReadOnlyList<MultimodalMessage> history = await f.HistoryAsync();
        Assert.Equal(2, history.Count(message => message.Role == MessageRole.Tool));
        AssertProtocolPair(history, "report-0");
        Assert.Single(history, message => message.Role == MessageRole.Tool && message.ToolCallId == "read-0");
        ProviderMessageProtocol.Validate(history);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InvalidStructuredAssistantWithReport_DoesNotEnterOrEscapeConfiguredFormatRepair(bool schema, bool introducedDuringRepair)
    {
        ModelResponseFormat format = schema
            ? ModelResponseFormat.ForJsonSchema("stage-envelope", "{\"type\":\"object\",\"properties\":{\"status\":{\"type\":\"string\"}},\"required\":[\"status\"]}", maxRepairAttempts: 2)
            : ModelResponseFormat.JsonObject(maxRepairAttempts: 2);
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(responseFormat: format,
            script: introducedDuringRepair ? ["invalid", "report"] : ["report"]);
        f.Model.AssistantText = introducedDuringRepair ? "{\"status\":\"reported\"}" :
            "This is prose and deliberately not the requested JSON envelope.";
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        AgentRunJobDescriptor job = await f.WaitForTerminalJobAsync(submitted.Job!.JobId);

        Assert.Equal(AgentRunJobStatus.Failed, job.Status);
        Assert.Contains("stage_handoff.invalid", job.Error!, StringComparison.Ordinal);
        Assert.Equal(introducedDuringRepair ? 2 : 1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Single(await f.JobsAsync());
        Assert.Empty((await f.CurrentAsync()).Continuations);
        var query = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Null(query.Report);
        AgentRunResult? result = await f.Kernel.GetJobResultAsync(submitted.Job!.JobId);
        Assert.Null(result?.StageHandoff);
    }

    [Theory]
    [InlineData("missing-outer")]
    [InlineData("different-outer")]
    [InlineData("wrong-role")]
    [InlineData("empty-call-id")]
    [InlineData("duplicate-call-id")]
    public async Task InconsistentStageEnvelope_IsRejectedBeforePublicationAssessmentOrToolDispatch(string variant)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        f.Model.TransformResponse = response =>
        {
            ToolCall[] calls = variant switch
            {
                "empty-call-id" => [response.ToolCalls[0] with { CallId = "" }],
                "duplicate-call-id" => [response.ToolCalls[0], new(response.ToolCalls[0].CallId, ReadToolId, "{}")],
                _ => response.ToolCalls.ToArray()
            };
            return variant switch
            {
                "missing-outer" => response with { ToolCalls = [] },
                "different-outer" => response with { ToolCalls = [new("foreign-call", ReadToolId, "{}")] },
                "wrong-role" => response with { AssistantMessage = response.AssistantMessage! with { Role = MessageRole.User } },
                _ => response with { ToolCalls = calls, AssistantMessage = response.AssistantMessage! with { ToolCalls = calls } }
            };
        };
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        AgentRunJobDescriptor job = await f.WaitForTerminalJobAsync(submitted.Job!.JobId);
        Assert.Equal(AgentRunJobStatus.Failed, job.Status);
        Assert.Contains("stage_handoff.invalid", job.Error!, StringComparison.Ordinal);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.ToolCalls?.Any(call => call.ToolId == ControlToolId) == true);
        Assert.Null((await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Report);
    }

    [Fact]
    public async Task OuterOnlyStageCall_IsNormalizedIntoOriginalAssistantDeclaration()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        f.Model.TransformResponse = response => response with
        { AssistantMessage = response.AssistantMessage! with { ToolCalls = null } };
        AgentRunResult result = await f.StartAsync();
        Assert.NotNull(result.StageHandoff);
        Assert.Equal(1, f.Model.Calls);
        AssertProtocolPair(await f.HistoryAsync(), result.StageHandoff.SourceToolCallId);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation,
            (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
    }

    [Fact]
    public async Task ApprovedTool_ThenReport_UsesOriginalRunAndApprovalAuthorityWithoutAnotherReservation()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["risky", "report"]);
        AgentRunResult pending = await f.StartAsync();
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        Assert.Equal(AgentExecutionLifecycleState.WaitingForApproval, waiting.Record.LifecycleState);
        Assert.Null(pending.StageHandoff);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());

        AgentExecutionContinuationResult resumed = await f.DecideApprovalAsync(ApprovalDecisionKind.Approved, "approve");
        AgentRunResult reportResult = await f.WaitForResultAsync(resumed.Job!.JobId);
        AgentExecutionSnapshot returned = await f.CurrentAsync();
        ExecutionStageHandoffReport report = Assert.IsType<ExecutionStageHandoffReport>(reportResult.StageHandoff);
        Assert.Equal(waiting.Admission!.RunId, report.RunId);
        Assert.NotEqual(waiting.Admission.ActivationReceipt!.ActivationId, report.ActivationId);
        Assert.Single(returned.IterationBudget!.Reservations);
        Assert.Equal(8, ExecutionIterationBudgetRules.ReservedIterationSlots(returned.IterationBudget));
        Assert.Equal(25, returned.IterationBudget.Policy.MaxTotalIterationSlots);
        Assert.Equal(1, f.Tool.Calls);
        ToolExecutionState effect = Assert.Single(await f.EffectsAsync());
        Assert.Equal(HighToolId, effect.Preparation.ToolId);
        Assert.Equal(ToolEffectKnowledge.OutcomeObserved, effect.EffectKnowledge);
        Assert.Equal(ApprovalDecisionKind.Approved, (await f.Kernel.ApprovalStore.GetResolutionAsync(approval.ApprovalId))!.Decision);
        Assert.Equal(ApprovalContinuationState.Applied, (await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId))!.State);
        Assert.Equal(2, f.Model.Calls);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation,
            (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
        ProviderMessageProtocol.Validate(f.Model.Requests.Last().Messages);
    }

    [Fact]
    public async Task RejectedTool_StopsWithoutReportOrEffect_ExplicitNormalResumeCanReportInNewRun()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["risky", "report"]);
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>((await f.StartAsync()).PendingApproval);
        AgentExecutionSnapshot waiting = await f.CurrentAsync();
        AgentExecutionContinuationResult rejection = await f.DecideApprovalAsync(ApprovalDecisionKind.Rejected, "reject");
        AgentRunResult rejected = await f.WaitForResultAsync(rejection.Job!.JobId);
        AgentExecutionSnapshot stopped = await f.CurrentAsync();
        Assert.Null(rejected.StageHandoff);
        Assert.Empty(rejected.ToolResults);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Null(await f.Kernel.ApprovalStore.GetContinuationAsync(approval.ApprovalId));
        Assert.Equal(ApprovalDecisionKind.Rejected, (await f.Kernel.ApprovalStore.GetResolutionAsync(approval.ApprovalId))!.Decision);
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.Role == MessageRole.Tool && message.ToolCallId == approval.ToolCall!.CallId);
        Assert.Equal(1, f.Model.Calls);
        Assert.Single(stopped.IterationBudget!.Reservations);

        AgentExecutionContinuationResult next = await f.Kernel.ContinueAgentExecutionAsync(f.Resume(stopped));
        AssertSubmitted(next.Disposition, next.Issues);
        AgentRunResult result = await f.WaitForResultAsync(next.Job!.JobId);
        AgentExecutionSnapshot returned = await f.CurrentAsync();
        Assert.NotNull(result.StageHandoff);
        Assert.NotEqual(waiting.Admission!.RunId, result.StageHandoff.RunId);
        Assert.Equal(2, returned.IterationBudget!.Reservations.Count);
        Assert.Equal(16, ExecutionIterationBudgetRules.ReservedIterationSlots(returned.IterationBudget));
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.Equal(2, f.Model.Calls);
        ProviderMessageProtocol.Validate(f.Model.Requests.Last().Messages);
        Assert.Equal(AgentExecutionStageHandoffDisposition.AwaitingConfirmation,
            (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
    }

    [Theory]
    [InlineData(GoalContinuityControl.WaitForHuman, GoalContinuityStopReason.NeedHumanInput)]
    [InlineData(GoalContinuityControl.Cancel, GoalContinuityStopReason.CancelRequested)]
    public async Task FreshHostStopWhileModelInFlight_PreventsReportPublicationAndExecution(
        GoalContinuityControl control, GoalContinuityStopReason reason)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        f.Model.HoldAtIndex = 0;
        Task<AgentRunResult> running = f.StartAsync();
        try
        {
            await f.Model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            f.Control = control;
        }
        finally { f.Model.Release.TrySetResult(); }
        AgentRunResult result = await running;
        Assert.Null(result.StageHandoff);
        Assert.Equal(reason, result.GoalContinuity!.StopReason);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(0, f.Tool.Calls);
        Assert.Empty(await f.EffectsAsync());
        Assert.DoesNotContain(await f.HistoryAsync(), message => message.ToolCalls?.Any(call => call.ToolId == ControlToolId) == true);
        Assert.Single(await f.JobsAsync());
        Assert.Null((await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Report);
    }

    [Fact]
    public async Task OptOut_DoesNotExposeControlOrCreateReport()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["done"], runLimit: 1, enrolled: false);
        AgentRunResult result = await f.StartAsync();
        Assert.Null(result.StageHandoff);
        Assert.DoesNotContain(Assert.Single(f.Model.Requests).AvailableTools, tool => tool.ToolId == ControlToolId);
        Assert.Null((await f.CurrentAsync()).StartPayload!.Payload.RunRequest!.Options!.StageHandoff);
        Assert.Empty(await f.EffectsAsync());
    }

    [Fact]
    public async Task UnknownPriorEffect_StopsBeforeReportAndCannotBeErasedByReportText()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync(script: ["observe", "report"]);
        f.Tool.Unknown = true;
        AgentRunResult result = await f.StartAsync();
        Assert.Null(result.StageHandoff);
        Assert.Equal(GoalContinuityStopReason.NeedReconciliation, result.GoalContinuity!.StopReason);
        Assert.Equal(1, f.Model.Calls);
        Assert.Equal(ToolEffectKnowledge.Unknown, Assert.Single(await f.EffectsAsync()).EffectKnowledge);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, (await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId)).Disposition);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("execution")]
    [InlineData("exit")]
    public async Task Query_DoesNotReturnReportAcrossIdentityBoundaries(string changed)
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        await f.StartAsync();
        AgentExecutionSnapshot before = await f.CurrentAsync();
        AgentExecutionScope scope = changed switch
        {
            "session" => Scope with { SessionId = "other" },
            "agent" => Scope with { AgentId = "other" },
            _ => Scope
        };
        var query = await f.Kernel.GetAgentExecutionStageHandoffAsync(scope,
            changed == "execution" ? "other" : ExecutionId,
            changed == "exit" ? "other" : before.AcceptedExitReceipt!.ExitReceiptId);
        Assert.Null(query.Report);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(1, f.Model.Calls);
    }

    [Fact]
    public async Task ChangedCheckpointReport_DoesNotMatchAcceptedReceipt()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        AgentRunResult result = await f.StartAsync();
        WorkflowCheckpoint checkpoint = result.Checkpoint!;
        WorkflowCheckpoint changed = checkpoint with { StageHandoff = checkpoint.StageHandoff! with { ReportText = "Different report." } };
        Assert.NotEqual(ExecutionCheckpointIdentity.Compute(checkpoint), ExecutionCheckpointIdentity.Compute(changed));
        await f.Kernel.ThreadStateStore.SaveCheckpointAsync(changed);
        var query = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Null(query.Report);
        Assert.Equal(1, f.Model.Calls);
    }

    [Fact]
    public async Task CheckpointWithoutAcceptedExit_IsNotPublishable_AndExactRetryDoesNotReplayModel()
    {
        await using StageHandoffTestFixture f = await StageHandoffTestFixture.CreateAsync();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Kernel.ExecutionBoundaryCoordinator!.ManagedExitStageObserver = stage =>
        {
            if (stage == "BeforeCommit")
            {
                reached.TrySetResult();
                throw new IOException("Injected loss before accepted exit.");
            }
            return Task.CompletedTask;
        };
        AgentExecutionStartResult submitted = await f.Kernel.StartAgentExecutionAsync(f.Start);
        AssertSubmitted(submitted.Disposition, submitted.Issues);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        AgentExecutionSnapshot interrupted = await f.CurrentAsync();
        Assert.NotNull(interrupted.Admission!.Boundary!.ObservedCheckpoint);
        Assert.Null(interrupted.AcceptedExitReceipt);
        var query = await f.Kernel.GetAgentExecutionStageHandoffAsync(Scope, ExecutionId);
        Assert.NotEqual(AgentExecutionStageHandoffDisposition.AwaitingConfirmation, query.Disposition);
        Assert.Null(query.Report);
        AgentExecutionStartResult retry = await f.Kernel.StartAgentExecutionAsync(f.Start);
        Assert.True(retry.Job is null || retry.Job.JobId == submitted.Job!.JobId);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Model.Calls);
        Assert.Empty(await f.EffectsAsync());
    }

    private static void AssertProtocolPair(IReadOnlyList<MultimodalMessage> history, string callId)
    {
        int declaration = Array.FindIndex(history.ToArray(), message => message.Role == MessageRole.Assistant &&
            message.ToolCalls?.Any(call => call.CallId == callId) == true);
        Assert.True(declaration >= 0);
        MultimodalMessage completion = Assert.Single(history, message => message.Role == MessageRole.Tool && message.ToolCallId == callId);
        Assert.Equal(ControlToolId, completion.Name);
        Assert.True(Array.IndexOf(history.ToArray(), completion) > declaration);
    }
}
