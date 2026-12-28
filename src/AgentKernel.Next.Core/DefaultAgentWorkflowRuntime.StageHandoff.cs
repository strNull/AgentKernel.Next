using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private readonly AsyncLocal<ExecutionStageHandoffPolicy?> _stageHandoffPolicy = new();

    private async Task<ExecutionStageHandoffPolicy?> ReadStageHandoffPolicyAsync(
        AgentExecutionScope scope, AgentExecutionActivationFence fence, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot snapshot = await RequireBoundaryStore().GetAsync(scope, fence.AgentExecutionId, cancellationToken)
            ?? throw new InvalidOperationException("Stage handoff enrollment is unavailable.");
        if (snapshot.Scope != scope || snapshot.Record.AgentExecutionId != fence.AgentExecutionId ||
            snapshot.Record.PrimaryThreadId != fence.PrimaryThreadId || !ExecutionStageHandoffRules.ValidateEnrollment(snapshot))
            throw new InvalidOperationException("Stage handoff enrollment is invalid.");
        ExecutionStageHandoffPolicy? policy = ExecutionStageHandoffRules.GetPolicy(snapshot);
        if (policy is null) return null;
        if (snapshot.Start is not { } start || !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, start) ||
            AgentExecutionWorkContext.Current is not { ProjectsVerificationBoundary: true } context ||
            !ExecutionBoundaryRules.Matches(snapshot, context.Fence) ||
            snapshot.Admission is not { Phase: ExecutionAdmissionPhase.Activated } admission ||
            admission.Boundary?.HandoffIntent is not null || admission.Boundary?.ExitReceipt is not null)
            throw new InvalidOperationException("Stage handoff source or execution owner is unavailable.");
        return policy;
    }

    private IReadOnlyList<ToolDefinition> AddStageHandoffControlToolIfEnabled(IReadOnlyList<ToolDefinition> tools)
    {
        if (_stageHandoffPolicy.Value != ExecutionStageHandoffPolicy.ReportAndWaitV1 ||
            AgentExecutionWorkContext.Current is null) return tools;
        if (tools.Any(tool => string.Equals(tool.ToolId, StageHandoffControlTool.ToolId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The stage handoff control tool identity is reserved.");
        return tools.Append(StageHandoffControlTool.Definition).ToArray();
    }

    private async Task<AgentRunResult?> HandleStageHandoffBatchAsync(
        AgentProfile agent, SessionDescriptor session, ConversationThread thread,
        MultimodalMessage? sourceAssistant, IReadOnlyList<ToolCall> calls, IReadOnlyList<ToolResult> toolResults,
        int iteration, IReadOnlyDictionary<string, string> metadata,
        IProgress<OrchestrationEvent>? progress, CancellationToken cancellationToken)
    {
        if (!calls.Any(StageHandoffControlTool.IsControlCall)) return null;
        AgentExecutionWorkContext? work = AgentExecutionWorkContext.Current;
        GoalContinuitySession continuity = _goalContinuitySession.Value ?? new(new());
        bool enrolled = _stageHandoffPolicy.Value == ExecutionStageHandoffPolicy.ReportAndWaitV1 &&
            work is { ProjectsVerificationBoundary: true } && _goalContinuitySession.Value is not null &&
            _runtimeBudgetContext.Value is not null;
        string reportText = string.Empty;
        string confirmationPrompt = string.Empty;
        bool declared = sourceAssistant is { Role: MessageRole.Assistant, ToolCalls: { } declaredCalls } &&
            declaredCalls.SequenceEqual(calls);
        bool valid = enrolled && declared && calls.Count == 1 &&
            StageHandoffControlTool.TryParse(calls[0], out reportText, out confirmationPrompt);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (enrolled)
                await RecheckStageHandoffAuthorityAsync(agent, continuity, cancellationToken);
            valid &= continuity.Stop is null;
            string? reportId = valid
                ? ExecutionStageHandoffIdentity.CreateReportId(work!.Fence.Scope, _runtimeBudgetContext.Value!.Fence,
                    sourceAssistant!.MessageId, calls[0].CallId)
                : null;

            if (declared)
            {
                // Every declared call is closed, but none is dispatched or recorded as ToolExecution.
                // A mixed batch is rejected as a whole; its ordinary calls are not partially executed.
                foreach (ToolCall call in calls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await _conversationStore.AppendMessageAsync(thread.ThreadId,
                        StageHandoffControlTool.CreateCompletion(call, reportId), cancellationToken);
                }
            }

            // Raw protocol publication is not a handoff acceptance. A stop, revoked source or
            // changed authority observed here prevents the typed report from entering its checkpoint.
            cancellationToken.ThrowIfCancellationRequested();
            if (enrolled && continuity.Stop is null)
                await RecheckStageHandoffAuthorityAsync(agent, continuity, cancellationToken);
            if (continuity.Stop is not null)
                return await ReturnGoalContinuityAsync(continuity, agent, session, thread, sourceAssistant,
                    toolResults, iteration, metadata, progress, cancellationToken);
            if (!valid)
            {
                StopContinuity(continuity, GoalContinuityStopReason.Indeterminate, StageHandoffControlTool.InvalidCode);
                return await ReturnGoalContinuityAsync(continuity, agent, session, thread, sourceAssistant,
                    toolResults, iteration, metadata, progress, cancellationToken);
            }

            StopContinuity(continuity, GoalContinuityStopReason.NeedHumanInput, StageHandoffControlTool.AwaitingConfirmationCode);
            ExecutionBoundaryFence fence = work!.Fence;
            return await ReturnGoalContinuityAsync(continuity, agent, session, thread, sourceAssistant,
                toolResults, iteration, metadata, progress, cancellationToken,
                checkpoint => new ExecutionStageHandoffReport(reportId!, fence.Scope, fence.AgentExecutionId,
                    fence.RunId, fence.AdmissionId, fence.ActivationId, checkpoint.CheckpointId,
                    sourceAssistant!.MessageId, calls[0].CallId, reportText, confirmationPrompt));
        }
        catch
        {
            // No append or model retry: incomplete publication must retain the original uncertain boundary.
            work?.MarkUncertain();
            throw;
        }
    }

    private async Task RecheckStageHandoffAuthorityAsync(AgentProfile agent, GoalContinuitySession continuity,
        CancellationToken cancellationToken)
    {
        await RefreshGoalContinuityContextAsync(continuity, cancellationToken);
        await ReadGoalContinuityAuthorityAsync(continuity, cancellationToken);
        if (continuity.Stop is not null) return;
        RuntimeBudgetContext context = _runtimeBudgetContext.Value
            ?? throw new InvalidOperationException("Stage handoff execution budget is unavailable.");
        if (await ReadStageHandoffPolicyAsync(context.Scope, context.Fence, cancellationToken) !=
            ExecutionStageHandoffPolicy.ReportAndWaitV1)
            throw new InvalidOperationException("Stage handoff enrollment changed.");
        await VerifyCurrentExecutionBudgetAsync(agent, cancellationToken);
    }
}
