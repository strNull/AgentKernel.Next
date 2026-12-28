using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private const int ToolCallBatchApprovalQueryLimit = 1000;

    private sealed record ToolCallBatchApprovalDecision(
        int ToolOrdinal,
        ApprovalRequest Approval,
        ApprovalResolution Resolution);

    private sealed record ToolCallBatchResumeState(
        MultimodalMessage AssistantMessage,
        IReadOnlyList<ToolCall> ToolCalls,
        int CurrentOrdinal,
        string RunId,
        int Iteration,
        IReadOnlyList<ToolCallBatchApprovalDecision> ApprovalDecisions);

    private sealed record ToolCallBatchProcessingResult(
        AgentRunResult? Result,
        WorkflowCheckpoint? LatestCheckpoint);

    private async Task<ToolCallBatchResumeState> ReconcileToolCallBatchForApprovalAsync(
        AgentProfile agent,
        ApprovalRequest currentApproval,
        ApprovalResolution currentResolution,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MultimodalMessage> messages = await _conversationStore.GetMessagesAsync(
            currentApproval.Thread.ThreadId,
            int.MaxValue,
            cancellationToken);
        MultimodalMessage[] matchingAssistants = messages
            .Where(message =>
                string.Equals(
                    message.MessageId,
                    currentApproval.Checkpoint.LastAssistantMessageId,
                    StringComparison.Ordinal))
            .ToArray();
        if (matchingAssistants.Length != 1)
        {
            throw BatchInconsistent(
                "The approval batch anchor does not identify exactly one raw Assistant message.");
        }

        MultimodalMessage assistant = matchingAssistants[0];
        IReadOnlyList<ToolCall> calls = assistant.ToolCalls ?? Array.Empty<ToolCall>();
        if (assistant.Role != MessageRole.Assistant || calls.Count == 0 ||
            calls.Any(call => string.IsNullOrWhiteSpace(call.CallId)) ||
            calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Count)
        {
            throw BatchInconsistent("The approval batch anchor has an invalid ordered ToolCall list.");
        }

        int[] currentOrdinals = calls
            .Select((call, ordinal) => (call, ordinal))
            .Where(item => SameToolCall(item.call, currentApproval.ToolCall))
            .Select(item => item.ordinal)
            .ToArray();
        if (currentOrdinals.Length != 1 || currentApproval.ToolDefinition is null)
        {
            throw BatchInconsistent("The approval does not exactly match one ToolCall in its batch.");
        }

        int currentOrdinal = currentOrdinals[0];
        string runId = ReadRequiredBatchMetadata(
            currentApproval.Checkpoint.Metadata,
            OrchestrationEventMetadataKeys.RunId);
        if (!string.Equals(
                runId,
                ReadRequiredBatchMetadata(
                    currentApproval.Metadata,
                    OrchestrationEventMetadataKeys.RunId),
                StringComparison.Ordinal))
        {
            throw BatchInconsistent("The approval and checkpoint source Run identities differ.");
        }

        int assistantIndex = messages
            .Select((message, index) => (message, index))
            .Single(item => string.Equals(
                item.message.MessageId,
                assistant.MessageId,
                StringComparison.Ordinal))
            .index;
        Dictionary<int, MultimodalMessage> rawResults = new();
        int nextMessageIndex = assistantIndex + 1;
        int lastResultOrdinal = -1;
        while (nextMessageIndex < messages.Count && messages[nextMessageIndex].Role == MessageRole.Tool)
        {
            MultimodalMessage resultMessage = messages[nextMessageIndex];
            int[] resultOrdinals = calls
                .Select((call, ordinal) => (call, ordinal))
                .Where(item => string.Equals(
                    item.call.CallId,
                    resultMessage.ToolCallId,
                    StringComparison.Ordinal))
                .Select(item => item.ordinal)
                .ToArray();
            if (resultOrdinals.Length != 1 || resultOrdinals[0] <= lastResultOrdinal ||
                !rawResults.TryAdd(resultOrdinals[0], resultMessage))
            {
                throw BatchInconsistent(
                    "Raw Tool results do not preserve the declared ToolCall order.");
            }

            lastResultOrdinal = resultOrdinals[0];
            nextMessageIndex++;
        }

        // An active Approval is the durable pause cursor. No later ordinary message may have
        // entered the raw transcript while that exact batch is still open.
        if (nextMessageIndex != messages.Count)
        {
            throw BatchInconsistent(
                "The active ToolCall batch is followed by non-Tool history before its approval cursor.");
        }

        IReadOnlyList<ApprovalRequest> scopedApprovals;
        try
        {
            scopedApprovals = await _approvalStore.QueryAsync(
                new ApprovalQuery(
                    currentApproval.Session.SessionId,
                    currentApproval.Thread.ThreadId,
                    agent.AgentId,
                    SubjectKind: ApprovalSubjectKind.ToolCall,
                    Take: ToolCallBatchApprovalQueryLimit),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw BatchUnavailable("Approval authority could not be read for the ToolCall batch.", exception);
        }

        if (scopedApprovals.Count >= ToolCallBatchApprovalQueryLimit)
        {
            throw BatchInconsistent(
                "Approval authority reached its bounded query limit, so batch uniqueness cannot be proven.");
        }

        Dictionary<int, List<ApprovalRequest>> approvalsByOrdinal = new();
        foreach (ApprovalRequest approval in scopedApprovals)
        {
            if (!string.Equals(
                    approval.Checkpoint.LastAssistantMessageId,
                    assistant.MessageId,
                    StringComparison.Ordinal) ||
                approval.ToolCall is null)
            {
                continue;
            }

            int[] ordinals = calls
                .Select((call, index) => (call, index))
                .Where(item => SameToolCall(item.call, approval.ToolCall))
                .Select(item => item.index)
                .ToArray();
            if (ordinals.Length != 1)
            {
                throw BatchInconsistent(
                    "An Approval linked to the batch does not match exactly one declared ToolCall.");
            }

            if (!approvalsByOrdinal.TryGetValue(ordinals[0], out List<ApprovalRequest>? matching))
            {
                matching = new List<ApprovalRequest>();
                approvalsByOrdinal.Add(ordinals[0], matching);
            }

            matching.Add(approval);
        }

        List<ToolCallBatchApprovalDecision> decisions = new();
        MemoryContextRequest authorityRequest = new(
            currentApproval.Session,
            currentApproval.Thread,
            agent,
            assistant,
            int.MaxValue,
            Checkpoint: currentApproval.Checkpoint);
        AuthorityDerivedToolCallProtocolCompletionComposer authorityComposer = new(
            _approvalStore,
            _toolExecutionStateStore);

        for (int ordinal = 0; ordinal < calls.Count; ordinal++)
        {
            ToolCall call = calls[ordinal];
            rawResults.TryGetValue(ordinal, out MultimodalMessage? rawResult);
            approvalsByOrdinal.TryGetValue(ordinal, out List<ApprovalRequest>? matchingApprovals);
            if (matchingApprovals is { Count: > 1 })
            {
                throw BatchInconsistent("Multiple Approval authorities match one batch ToolCall.");
            }

            ApprovalRequest? approval = matchingApprovals?.SingleOrDefault();
            IReadOnlyList<ToolExecutionState> executions = await ReadBatchExecutionsAsync(
                currentApproval,
                runId,
                call,
                cancellationToken);

            if (ordinal < currentOrdinal)
            {
                if (approval is null)
                {
                    if (rawResult is null)
                    {
                        throw BatchInconsistent(
                            "A preceding sibling is missing both a raw result and Approval authority.");
                    }

                    string executionId = ToolExecutionIdentity.Create(
                        currentApproval.Thread.ThreadId,
                        runId,
                        currentApproval.Checkpoint.Iteration,
                        ordinal,
                        approvalClaim: null);
                    ToolExecutionState? state = await _toolExecutionStateStore.GetToolExecutionStateAsync(
                        executionId,
                        cancellationToken);
                    _toolCatalog.TryGetDefinition(call.ToolId, out ToolDefinition? projectionDefinition);
                    ValidateAccountedToolExecution(
                        state,
                        executions,
                        call,
                        rawResult,
                        currentApproval.Session.SessionId,
                        currentApproval.Thread.ThreadId,
                        currentApproval.Thread.AgentId,
                        runId,
                        currentApproval.Checkpoint.Iteration,
                        ordinal,
                        approvalClaim: null,
                        projectionDefinition: projectionDefinition);
                    continue;
                }

                ValidateApprovalBatchIdentity(
                    authorityRequest,
                    assistant,
                    call,
                    approval);
                ValidateApprovalBatchSource(
                    approval,
                    runId,
                    currentApproval.Checkpoint.Iteration);
                ApprovalResolution resolution = await ReadRequiredBatchResolutionAsync(
                    approval,
                    cancellationToken);
                if (resolution.Decision is ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled)
                {
                    if (rawResult is not null)
                    {
                        throw BatchInconsistent(
                            "A rejected or cancelled sibling has a persisted raw Tool result.");
                    }

                    AuthoritativeToolCallProtocolCompletion? completion =
                        await authorityComposer.ResolveCompletionAsync(
                            authorityRequest,
                            assistant,
                            call,
                            approval,
                            cancellationToken);
                    if (completion is null)
                    {
                        throw BatchInconsistent(
                            "A preceding sibling is not authoritatively protocol-complete.");
                    }

                    decisions.Add(new ToolCallBatchApprovalDecision(ordinal, approval, resolution));
                    continue;
                }

                if (resolution.Decision != ApprovalDecisionKind.Approved || rawResult is null)
                {
                    throw BatchInconsistent(
                        "A preceding approved sibling does not have its raw ToolResult projection.");
                }

                ApprovalContinuation continuation = await ReadRequiredAppliedContinuationAsync(
                    approval,
                    runId,
                    cancellationToken);
                string approvedExecutionId = ToolExecutionIdentity.Create(
                    currentApproval.Thread.ThreadId,
                    runId,
                    currentApproval.Checkpoint.Iteration,
                    ordinal,
                    continuation.Identity);
                ToolExecutionState? approvedState = await _toolExecutionStateStore.GetToolExecutionStateAsync(
                    approvedExecutionId,
                    cancellationToken);
                ValidateAccountedToolExecution(
                    approvedState,
                    executions,
                    call,
                    rawResult,
                    currentApproval.Session.SessionId,
                    currentApproval.Thread.ThreadId,
                    currentApproval.Thread.AgentId,
                    runId,
                    currentApproval.Checkpoint.Iteration,
                    ordinal,
                    continuation.Identity,
                    approval.ToolDefinition);
                decisions.Add(new ToolCallBatchApprovalDecision(ordinal, approval, resolution));
                continue;
            }

            if (ordinal == currentOrdinal)
            {
                if (approval is null ||
                    !string.Equals(approval.ApprovalId, currentApproval.ApprovalId, StringComparison.Ordinal))
                {
                    throw BatchInconsistent("The current Approval is not the batch cursor authority.");
                }

                ValidateApprovalBatchIdentity(
                    authorityRequest,
                    assistant,
                    call,
                    approval);
                ValidateApprovalBatchSource(
                    approval,
                    runId,
                    currentApproval.Checkpoint.Iteration);
                ValidateBatchResolutionIdentity(authorityRequest, call, approval, currentResolution);
                if (rawResult is not null || executions.Count != 0 ||
                    await _approvalStore.GetContinuationAsync(approval.ApprovalId, cancellationToken) is not null)
                {
                    throw BatchInconsistent(
                        "The current Approval cursor already has continuation, execution, or raw-result evidence.");
                }

                decisions.Add(new ToolCallBatchApprovalDecision(ordinal, approval, currentResolution));
                continue;
            }

            if (rawResult is not null || approval is not null || executions.Count != 0)
            {
                throw BatchInconsistent(
                    "A sibling after the current Approval cursor already has authoritative activity.");
            }
        }

        return new ToolCallBatchResumeState(
            assistant,
            calls,
            currentOrdinal,
            runId,
            currentApproval.Checkpoint.Iteration,
            decisions.OrderBy(decision => decision.ToolOrdinal).ToArray());
    }

    private async Task<ToolCallBatchProcessingResult> ProcessToolCallBatchAsync(
        AgentReasoningLoopOptions loopOptions,
        AgentProfile agent,
        SessionDescriptor session,
        ConversationThread thread,
        MultimodalMessage? assistantMessage,
        IReadOnlyList<ToolCall> calls,
        List<ToolResult> toolResults,
        WorkflowCheckpoint? latestCheckpoint,
        int iteration,
        IReadOnlyDictionary<string, string> iterationMetadata,
        ContextRuntimeState? contextState,
        bool isContextAcquisitionTurn,
        int startOrdinal,
        ToolCallBatchApprovalDecision? resumedDecision,
        ApprovalContinuationClaimIdentity? continuationClaim,
        EphemeralObservationBatch? ephemeralObservations,
        IProgress<OrchestrationEvent>? progress,
        CancellationToken cancellationToken)
    {
        for (int toolOrdinal = startOrdinal; toolOrdinal < calls.Count; toolOrdinal++)
        {
            ToolCall toolCall = calls[toolOrdinal];
            bool isResumedCall = resumedDecision?.ToolOrdinal == toolOrdinal;
            AgentRunResult? toolControlledResult = await TryStopForControlSignalAsync(
                agent,
                session,
                thread,
                assistantMessage,
                toolResults,
                latestCheckpoint,
                iteration,
                iterationMetadata,
                progress,
                cancellationToken);
            if (toolControlledResult is not null)
            {
                return new ToolCallBatchProcessingResult(toolControlledResult, latestCheckpoint);
            }

            if (!isResumedCall)
            {
                _logger.LogInformation(
                    "Tool planned by model. AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}, Iteration={Iteration}, ToolId={ToolId}, CallId={CallId}",
                    agent.AgentId,
                    session.SessionId,
                    thread.ThreadId,
                    iteration,
                    toolCall.ToolId,
                    toolCall.CallId);
                await ReportEventAsync(progress, CreateEvent(
                    OrchestrationEventType.ToolPlanned,
                    session.SessionId,
                    $"Tool '{toolCall.ToolId}' planned.",
                    thread.ThreadId,
                    MergeMetadata(
                        iterationMetadata,
                        CreateToolTraceMetadata(toolCall, "planned"))), cancellationToken);
            }

            if (isResumedCall &&
                resumedDecision!.Resolution.Decision is ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled)
            {
                // Exact durable decision supplies provider-only completion, not Tool execution state.
                continue;
            }

            ToolDefinition? toolDefinition;
            ToolPolicyDecision? policyDecision = null;
            if (isResumedCall)
            {
                toolDefinition = resumedDecision!.Approval.ToolDefinition;
                if (toolDefinition is null || !SameToolCall(toolCall, resumedDecision.Approval.ToolCall))
                {
                    throw BatchInconsistent("The resumed Approval payload changed from its batch ToolCall.");
                }
            }
            else if (!_toolCatalog.TryGetDefinition(toolCall.ToolId, out toolDefinition) || toolDefinition is null)
            {
                ToolResult missingTool = new(
                    toolCall.CallId,
                    toolCall.ToolId,
                    false,
                    string.Empty,
                    "Tool was not registered in the catalog.",
                    Metadata: MergeMetadata(iterationMetadata, CreateToolTraceMetadata(toolCall, "failed")),
                    FailureKind: ToolExecutionFailureKind.Unsupported,
                    Code: ToolExecutionResultCodes.Unsupported);
                missingTool = await RecordKnownNotExecutedToolAsync(
                    session, thread, agent, toolCall, null, ReadRequiredRunId(iterationMetadata),
                    iteration, toolOrdinal, null, missingTool, cancellationToken);
                toolResults.Add(missingTool);
                RecordContextToolResult(contextState, missingTool);
                if (!isContextAcquisitionTurn)
                {
                    await _conversationStore.AppendMessageAsync(
                        thread.ThreadId,
                        ToolResultModelProjection.CreateMessage(missingTool),
                        cancellationToken);
                }

                latestCheckpoint = await PersistToolCallBatchCheckpointAsync(
                    loopOptions, agent, session, thread, assistantMessage, iteration, toolCall,
                    missingTool, ephemeralObservations, progress, cancellationToken);
                continue;
            }

            if (!isResumedCall)
            {
                policyDecision = _policyEvaluator.EvaluateToolUse(
                    new ToolPolicyEvaluationRequest(agent, toolDefinition, toolCall, session, thread,
                        Metadata: CreateToolPolicyRequestMetadata(iterationMetadata)));
                if (!policyDecision.IsAllowed)
                {
                    ToolResult deniedTool = new(
                        toolCall.CallId,
                        toolDefinition.ToolId,
                        false,
                        string.Empty,
                        policyDecision.Reason ?? "Tool call was denied by the agent policy.",
                        Metadata: MergeMetadata(
                            iterationMetadata,
                            CreateToolPolicyMetadata(policyDecision),
                            CreatePolicyTraceMetadata(policyDecision),
                            CreateToolTraceMetadata(toolCall, "denied")),
                        FailureKind: ToolExecutionFailureKind.PermissionDenied,
                        Code: ToolExecutionResultCodes.PermissionDenied);
                    deniedTool = await RecordKnownNotExecutedToolAsync(
                        session, thread, agent, toolCall, null, ReadRequiredRunId(iterationMetadata),
                        iteration, toolOrdinal, null, deniedTool, cancellationToken);
                    toolResults.Add(deniedTool);
                    RecordContextToolResult(contextState, deniedTool);
                    if (!isContextAcquisitionTurn)
                    {
                        await _conversationStore.AppendMessageAsync(
                            thread.ThreadId,
                            ToolResultModelProjection.CreateMessage(deniedTool, toolDefinition),
                            cancellationToken);
                    }

                    latestCheckpoint = await PersistToolCallBatchCheckpointAsync(
                        loopOptions, agent, session, thread, assistantMessage, iteration, toolCall,
                        deniedTool, ephemeralObservations, progress, cancellationToken);
                    continue;
                }
            }

            ToolArgumentValidationResult validation = _toolArgumentValidator.Validate(toolDefinition, toolCall);
            if (!validation.IsValid)
            {
                ToolResult invalidTool = new(
                    toolCall.CallId,
                    toolDefinition.ToolId,
                    false,
                    string.Empty,
                    $"Tool call arguments are invalid: {validation.Error}",
                    Metadata: MergeMetadata(
                        iterationMetadata,
                        CreateToolArgumentValidationMetadata(validation),
                        CreateToolTraceMetadata(toolCall, "failed")),
                    FailureKind: ToolExecutionFailureKind.InvalidArguments,
                    Code: validation.Code ?? ToolExecutionResultCodes.InvalidArguments);
                invalidTool = await RecordKnownNotExecutedToolAsync(
                    session, thread, agent, toolCall,
                    isResumedCall ? resumedDecision!.Approval.ApprovalId : null,
                    ReadRequiredRunId(iterationMetadata), iteration, toolOrdinal,
                    isResumedCall ? continuationClaim : null,
                    invalidTool, cancellationToken);
                toolResults.Add(invalidTool);
                RecordContextToolResult(contextState, invalidTool);
                if (!isContextAcquisitionTurn)
                {
                    await _conversationStore.AppendMessageAsync(
                        thread.ThreadId,
                        ToolResultModelProjection.CreateMessage(invalidTool, toolDefinition),
                        cancellationToken);
                }

                latestCheckpoint = await PersistToolCallBatchCheckpointAsync(
                    loopOptions, agent, session, thread, assistantMessage, iteration, toolCall,
                    invalidTool, ephemeralObservations, progress, cancellationToken);
                if (isResumedCall)
                {
                    await MarkApprovalContinuationAppliedAsync(continuationClaim!, cancellationToken);
                    iterationMetadata = RemovePerCallContinuationMetadata(iterationMetadata);
                    loopOptions = loopOptions with
                    {
                        Metadata = RemovePerCallContinuationMetadata(loopOptions.Metadata)
                    };
                }

                continue;
            }

            if (!isResumedCall && policyDecision!.RequiresApproval)
            {
                string approvalId = Guid.NewGuid().ToString("N");
                IReadOnlyDictionary<string, string> approvalMetadata = MergeMetadata(
                    iterationMetadata,
                    CreateToolPolicyMetadata(policyDecision),
                    CreatePolicyTraceMetadata(policyDecision),
                    CreateToolTraceMetadata(toolCall, "waiting"),
                    CreateContextContinuationMetadata(contextState, toolCall),
                    new Dictionary<string, string>
                    {
                        [OrchestrationEventMetadataKeys.ApprovalId] = approvalId,
                        [OrchestrationEventMetadataKeys.WaitingReason] = "approval"
                    });
                ToolRiskSummary toolRiskSummary = _toolRiskExplainer.Explain(
                    new ToolRiskExplainRequest(
                        toolDefinition.ToolId, agent, toolCall, session, thread),
                    toolDefinition,
                    policyDecision);
                latestCheckpoint = CreateCheckpoint(
                    iteration,
                    WorkflowCheckpointKind.AwaitingApproval,
                    session,
                    thread.ThreadId,
                    agent.AgentId,
                    assistantMessage?.MessageId,
                    approvalId,
                    metadata: CreateCheckpointMetadata(loopOptions, approvalMetadata));
                ApprovalRequest approval = new(
                    approvalId,
                    session,
                    thread,
                    ApprovalSubjectKind.ToolCall,
                    toolDefinition.DisplayName,
                    $"Approval required before executing tool '{toolDefinition.DisplayName}'.",
                    DateTimeOffset.UtcNow,
                    latestCheckpoint,
                    toolDefinition,
                    toolCall,
                    approvalMetadata,
                    ToolRiskSummary: toolRiskSummary);
                latestCheckpoint = latestCheckpoint with
                {
                    ApprovalId = approval.ApprovalId,
                    Metadata = MergeMetadata(
                        latestCheckpoint.Metadata,
                        new Dictionary<string, string>
                        {
                            [OrchestrationEventMetadataKeys.CheckpointId] = latestCheckpoint.CheckpointId
                        })
                };
                approval = approval with
                {
                    Checkpoint = latestCheckpoint,
                    Metadata = MergeMetadata(
                        approval.Metadata,
                        new Dictionary<string, string>
                        {
                            [OrchestrationEventMetadataKeys.CheckpointId] = latestCheckpoint.CheckpointId
                        })
                };
                await SaveExecutionCheckpointAsync(latestCheckpoint, cancellationToken);
                await SavePlanCheckpointIfPresentAsync(
                    latestCheckpoint,
                    AgentPlanStatus.WaitingForApproval,
                    cancellationToken);
                await SaveExecutionApprovalAsync(approval, cancellationToken);
                ConversationThread waitingThread = await _threadStateStore.UpdateStatusAsync(
                    thread.ThreadId,
                    ConversationThreadStatus.WaitingForApproval,
                    cancellationToken);
                await ReportEventAsync(progress, CreateEvent(
                    OrchestrationEventType.CheckpointSaved,
                    session.SessionId,
                    "Approval checkpoint saved.",
                    thread.ThreadId,
                    MergeMetadata(
                        approvalMetadata,
                        new Dictionary<string, string>
                        {
                            [OrchestrationEventMetadataKeys.CheckpointId] = latestCheckpoint.CheckpointId
                        })), cancellationToken);
                await ReportEventAsync(progress, CreateEvent(
                    OrchestrationEventType.ToolConfirmationRequired,
                    session.SessionId,
                    $"Tool '{toolDefinition.DisplayName}' requires approval.",
                    thread.ThreadId,
                    MergeMetadata(
                        approvalMetadata,
                        new Dictionary<string, string>
                        {
                            [OrchestrationEventMetadataKeys.CheckpointId] = latestCheckpoint.CheckpointId
                        })), cancellationToken);
                return new ToolCallBatchProcessingResult(
                    new AgentRunResult(
                        session, waitingThread, assistantMessage, toolResults, approval,
                        latestCheckpoint, false),
                    latestCheckpoint);
            }

            ToolResult executionResult = await ExecuteToolWithEvidenceAsync(
                new ToolExecutionPipelineContext(
                    toolCall,
                    toolDefinition,
                    new ToolExecutionContext(session, thread, agent, latestCheckpoint),
                    isResumedCall ? resumedDecision!.Approval.ApprovalId : null,
                    MergeMetadata(
                        iterationMetadata,
                        isResumedCall ? resumedDecision!.Approval.Metadata : CreateToolPolicyMetadata(policyDecision!),
                        isResumedCall ? null : CreatePolicyTraceMetadata(policyDecision!),
                        CreateToolTraceMetadata(toolCall, "executing")),
                    Progress: progress),
                ReadRequiredRunId(iterationMetadata),
                iteration,
                toolOrdinal,
                isResumedCall ? continuationClaim : null,
                cancellationToken);
            executionResult = ephemeralObservations is null
                ? executionResult
                : ephemeralObservations.Capture(executionResult);
            toolResults.Add(executionResult);
            RecordContextToolResult(contextState, executionResult);
            if (!isContextAcquisitionTurn)
            {
                await _conversationStore.AppendMessageAsync(
                    thread.ThreadId,
                    ToolResultModelProjection.CreateMessage(executionResult, toolDefinition),
                    cancellationToken);
            }

            latestCheckpoint = await PersistToolCallBatchCheckpointAsync(
                loopOptions, agent, session, thread, assistantMessage, iteration, toolCall,
                executionResult, ephemeralObservations, progress, cancellationToken);
            if (isResumedCall)
            {
                await MarkApprovalContinuationAppliedAsync(continuationClaim!, cancellationToken);
                iterationMetadata = RemovePerCallContinuationMetadata(iterationMetadata);
                loopOptions = loopOptions with
                {
                    Metadata = RemovePerCallContinuationMetadata(loopOptions.Metadata)
                };
            }
        }

        return new ToolCallBatchProcessingResult(null, latestCheckpoint);
    }

    private async Task<WorkflowCheckpoint> PersistToolCallBatchCheckpointAsync(
        AgentReasoningLoopOptions loopOptions,
        AgentProfile agent,
        SessionDescriptor session,
        ConversationThread thread,
        MultimodalMessage? assistantMessage,
        int iteration,
        ToolCall toolCall,
        ToolResult result,
        EphemeralObservationBatch? ephemeralObservations,
        IProgress<OrchestrationEvent>? progress,
        CancellationToken cancellationToken)
    {
        WorkflowCheckpoint checkpoint = CreateCheckpoint(
            iteration,
            WorkflowCheckpointKind.ToolExecuted,
            session,
            thread.ThreadId,
            agent.AgentId,
            assistantMessage?.MessageId,
            metadata: CreateCheckpointMetadata(
                loopOptions,
                MergeMetadata(
                    result.Metadata,
                    ephemeralObservations?.CreateCheckpointMetadata(),
                    new Dictionary<string, string>
                    {
                        [OrchestrationEventMetadataKeys.CompletedAction] = toolCall.CallId
                    })));
        await SaveExecutionCheckpointAsync(checkpoint, cancellationToken);
        await SavePlanCheckpointIfPresentAsync(checkpoint, AgentPlanStatus.Running, cancellationToken);
        await ReportEventAsync(progress, CreateEvent(
            OrchestrationEventType.CheckpointSaved,
            session.SessionId,
            "Tool execution checkpoint saved.",
            thread.ThreadId,
            MergeMetadata(
                result.Metadata,
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.CheckpointId] = checkpoint.CheckpointId,
                    [OrchestrationEventMetadataKeys.CompletedAction] = toolCall.CallId
                })), cancellationToken);
        return checkpoint;
    }

    private async Task<AgentRunResult> ResumeToolCallBatchApprovalAsync(
        AgentProfile agent,
        ApprovalRequest approval,
        ApprovalResolution resolution,
        ConversationThread thread,
        IReadOnlyDictionary<string, string> traceMetadata,
        List<ToolResult> producedToolResults,
        IProgress<OrchestrationEvent>? progress,
        CancellationToken cancellationToken)
    {
        ApprovalContinuation? existingContinuation = await _approvalStore.GetContinuationAsync(
            approval.ApprovalId,
            cancellationToken);
        if (existingContinuation is not null)
        {
            string reconciliation = await DescribeContinuationReconciliationAsync(
                approval,
                resolution,
                existingContinuation,
                cancellationToken);
            throw new InvalidOperationException(
                $"Approval '{approval.ApprovalId}' continuation could not be claimed: " +
                $"{ApprovalContinuationClaimOutcome.AlreadyClaimed}.{reconciliation}");
        }

        ToolCallBatchResumeState batch = await ReconcileToolCallBatchForApprovalAsync(
            agent,
            approval,
            resolution,
            cancellationToken);
        ToolCallBatchApprovalDecision resumedDecision = batch.ApprovalDecisions
            .Single(decision => decision.ToolOrdinal == batch.CurrentOrdinal);

        ApprovalContinuationClaimIdentity? continuationClaim = null;
        IReadOnlyDictionary<string, string> batchTraceMetadata = traceMetadata;
        if (resolution.Decision == ApprovalDecisionKind.Approved)
        {
            string claimId = Guid.NewGuid().ToString("N");
            ApprovalContinuationClaimResult claimResult = await AgentExecutionWorkContext.DispatchAsync(
                ExecutionWorkKind.ApprovalContinuation, () => _approvalStore.TryClaimContinuationAsync(
                new ApprovalContinuationClaimRequest(
                    approval.ApprovalId,
                    claimId,
                    approval.Session.SessionId,
                    approval.Thread.ThreadId,
                    approval.Thread.AgentId,
                    approval.Checkpoint.CheckpointId,
                    batch.RunId,
                    approval.ToolCall?.CallId,
                    DateTimeOffset.UtcNow),
                cancellationToken), cancellationToken);
            if (claimResult.Outcome != ApprovalContinuationClaimOutcome.Claimed ||
                claimResult.Continuation is null)
            {
                string reconciliation = await DescribeContinuationReconciliationAsync(
                    approval,
                    resolution,
                    claimResult.Continuation,
                    cancellationToken);
                throw new InvalidOperationException(
                    $"Approval '{approval.ApprovalId}' continuation could not be claimed: " +
                    $"{claimResult.Outcome}.{reconciliation}");
            }

            continuationClaim = claimResult.Continuation.Identity;
            batchTraceMetadata = MergeMetadata(
                traceMetadata,
                new Dictionary<string, string>
                {
                    [ApprovalMetadataKeys.ContinuationClaimId] = continuationClaim.ClaimId,
                    [ApprovalMetadataKeys.ContinuationState] = ApprovalContinuationState.Claimed.ToString()
                });
        }

        thread = await _threadStateStore.UpdateStatusAsync(
            thread.ThreadId,
            ConversationThreadStatus.Active,
            cancellationToken);
        await ReportEventAsync(progress, CreateEvent(
            OrchestrationEventType.Resumed,
            approval.Session.SessionId,
            $"Workflow resumed for thread '{thread.ThreadId}'.",
            thread.ThreadId,
            MergeMetadata(
                batchTraceMetadata,
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ExecutionStatus] = "running",
                    [OrchestrationEventMetadataKeys.ApprovalId] = approval.ApprovalId
                })), cancellationToken);

        AgentReasoningLoopOptions loopOptions = new(Metadata: batchTraceMetadata);
        ToolCallBatchProcessingResult processing = await ProcessToolCallBatchAsync(
            loopOptions,
            agent,
            approval.Session,
            thread,
            batch.AssistantMessage,
            batch.ToolCalls,
            producedToolResults,
            approval.Checkpoint,
            batch.Iteration,
            batchTraceMetadata,
            contextState: null,
            isContextAcquisitionTurn: false,
            batch.CurrentOrdinal,
            resumedDecision,
            continuationClaim,
            ephemeralObservations: null,
            progress,
            cancellationToken);
        if (processing.Result is not null)
        {
            return processing.Result;
        }

        IReadOnlyDictionary<string, string> postBatchTraceMetadata =
            RemovePerCallContinuationMetadata(batchTraceMetadata);
        await AppendDeferredBatchApprovalMessagesAsync(
            thread,
            batch,
            cancellationToken);

        MultimodalMessage turnAnchor = batch.ApprovalDecisions
            .OrderBy(decision => decision.ToolOrdinal)
            .Select(decision => decision.Resolution.UserMessage)
            .LastOrDefault(message => message is not null)
            ?? MultimodalMessageFactory.Text(MessageRole.User, "Resume workflow.", agent.DisplayName);
        return await ContinueWorkflowAsync(
            agent,
            approval.Session,
            thread,
            turnAnchor,
            batch.Iteration + 1,
            processing.LatestCheckpoint ?? approval.Checkpoint,
            producedToolResults,
            responseFormat: null,
            postBatchTraceMetadata,
            contextState: null,
            progress,
            cancellationToken);
    }

    private async Task MarkApprovalContinuationAppliedAsync(
        ApprovalContinuationClaimIdentity claim,
        CancellationToken cancellationToken)
    {
        ApprovalContinuationCompletionOutcome completion =
            await _approvalStore.TryMarkContinuationAppliedAsync(
                claim,
                DateTimeOffset.UtcNow,
                cancellationToken);
        if (completion != ApprovalContinuationCompletionOutcome.Applied)
        {
            throw new InvalidOperationException(
                $"Approval '{claim.ApprovalId}' continuation completion was rejected: {completion}.");
        }
    }

    private async Task AppendDeferredBatchApprovalMessagesAsync(
        ConversationThread thread,
        ToolCallBatchResumeState batch,
        CancellationToken cancellationToken)
    {
        foreach (ToolCallBatchApprovalDecision decision in batch.ApprovalDecisions.OrderBy(x => x.ToolOrdinal))
        {
            if (decision.Resolution.UserMessage is not null)
            {
                await _conversationStore.AppendMessageAsync(
                    thread.ThreadId,
                    decision.Resolution.UserMessage,
                    cancellationToken);
            }

            if (decision.Resolution.Decision == ApprovalDecisionKind.Approved)
            {
                continue;
            }

            MultimodalMessage dispositionMessage =
                CreateDeterministicApprovalDispositionMessage(batch, decision);
            await _conversationStore.AppendMessageAsync(
                thread.ThreadId,
                dispositionMessage,
                cancellationToken);
        }
    }

    private static MultimodalMessage CreateDeterministicApprovalDispositionMessage(
        ToolCallBatchResumeState batch,
        ToolCallBatchApprovalDecision decision)
    {
        ApprovalDispositionMessageProvenance provenance = new(
            batch.AssistantMessage.MessageId,
            batch.ToolCalls.Select(call => call.CallId).ToArray(),
            decision.Approval.ApprovalId,
            decision.Resolution.Decision);
        return ApprovalDispositionConversationMessage.Create(
            provenance,
            decision.Resolution.ResolvedAtUtc,
            decision.Approval.Thread.AgentId);
    }

    private async Task<IReadOnlyList<ToolExecutionState>> ReadBatchExecutionsAsync(
        ApprovalRequest approval,
        string runId,
        ToolCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<ToolExecutionState> states =
                await _toolExecutionStateStore.QueryToolExecutionStatesAsync(
                    new ToolExecutionStateQuery(
                        approval.Session.SessionId,
                        approval.Thread.ThreadId,
                        approval.Thread.AgentId,
                        runId,
                        CallId: call.CallId,
                        Take: 2),
                    cancellationToken);
            if (states.Count > 1)
            {
                throw BatchInconsistent("Multiple ToolExecution states match one batch ToolCall.");
            }

            return states;
        }
        catch (ToolCallBatchException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw BatchUnavailable("ToolExecution authority could not be read for the batch.", exception);
        }
    }

    private async Task<ApprovalResolution> ReadRequiredBatchResolutionAsync(
        ApprovalRequest approval,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _approvalStore.GetResolutionAsync(approval.ApprovalId, cancellationToken)
                ?? throw BatchInconsistent("A preceding Approval has no authoritative decision.");
        }
        catch (ToolCallBatchException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw BatchUnavailable("Approval decision authority could not be read for the batch.", exception);
        }
    }

    private async Task<ApprovalContinuation> ReadRequiredAppliedContinuationAsync(
        ApprovalRequest approval,
        string runId,
        CancellationToken cancellationToken)
    {
        ApprovalContinuation? continuation;
        try
        {
            continuation = await _approvalStore.GetContinuationAsync(
                approval.ApprovalId,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw BatchUnavailable("Approval continuation authority could not be read for the batch.", exception);
        }

        if (continuation is null ||
            continuation.State != ApprovalContinuationState.Applied ||
            continuation.AppliedAtUtc is null ||
            string.IsNullOrWhiteSpace(continuation.ClaimId) ||
            !string.Equals(continuation.ApprovalId, approval.ApprovalId, StringComparison.Ordinal) ||
            !string.Equals(continuation.SessionId, approval.Session.SessionId, StringComparison.Ordinal) ||
            !string.Equals(continuation.ThreadId, approval.Thread.ThreadId, StringComparison.Ordinal) ||
            !string.Equals(continuation.AgentId, approval.Thread.AgentId, StringComparison.Ordinal) ||
            !string.Equals(continuation.CheckpointId, approval.Checkpoint.CheckpointId, StringComparison.Ordinal) ||
            !string.Equals(continuation.SourceRunId, runId, StringComparison.Ordinal) ||
            !string.Equals(continuation.ToolCallId, approval.ToolCall?.CallId, StringComparison.Ordinal))
        {
            throw BatchInconsistent(
                "A preceding approved sibling does not have an exact applied continuation cursor.");
        }

        return continuation;
    }

    private static void ValidateAccountedToolExecution(
        ToolExecutionState? state,
        IReadOnlyList<ToolExecutionState> scopedStates,
        ToolCall call,
        MultimodalMessage rawResult,
        string sessionId,
        string threadId,
        string agentId,
        string runId,
        int iteration,
        int ordinal,
        ApprovalContinuationClaimIdentity? approvalClaim,
        ToolDefinition? projectionDefinition)
    {
        if (state is null || scopedStates.Count != 1 ||
            !string.Equals(scopedStates[0].ExecutionId, state.ExecutionId, StringComparison.Ordinal) ||
            state.Lifecycle != ToolExecutionLifecycleState.Terminal ||
            state.Result is null ||
            state.CompletedAtUtc is null ||
            !ToolExecutionStateRules.IsCoherentTerminal(state) ||
            state.Preparation.SourceKind != (approvalClaim is null
                ? ToolExecutionSourceKind.Direct
                : ToolExecutionSourceKind.ApprovedContinuation) ||
            !string.Equals(state.Preparation.SessionId, sessionId, StringComparison.Ordinal) ||
            !string.Equals(state.Preparation.ThreadId, threadId, StringComparison.Ordinal) ||
            !string.Equals(state.Preparation.AgentId, agentId, StringComparison.Ordinal) ||
            !string.Equals(state.Preparation.RunId, runId, StringComparison.Ordinal) ||
            state.Preparation.Iteration != iteration ||
            state.Preparation.ToolOrdinal != ordinal ||
            !SameToolCall(call, state.Preparation) ||
            !SameApprovalClaim(approvalClaim, state.Preparation.ApprovalClaim) ||
            !string.Equals(state.Result.CallId, call.CallId, StringComparison.Ordinal) ||
            !string.Equals(state.Result.ToolId, call.ToolId, StringComparison.Ordinal) ||
            !string.Equals(rawResult.ToolCallId, call.CallId, StringComparison.Ordinal) ||
            !string.Equals(rawResult.Name, call.ToolId, StringComparison.Ordinal) ||
            !HasExactRawToolResultProjection(rawResult, state.Result, projectionDefinition))
        {
            throw BatchInconsistent(
                "A preceding sibling's raw result and canonical ToolExecution authority disagree.");
        }
    }

    private static bool HasExactRawToolResultProjection(
        MultimodalMessage rawResult,
        ToolResult canonicalResult,
        ToolDefinition? projectionDefinition)
    {
        MultimodalMessage expected = ToolResultModelProjection.CreateMessage(
            canonicalResult,
            projectionDefinition);
        return rawResult.Role == MessageRole.Tool &&
               rawResult.ToolCalls is null or { Count: 0 } &&
               rawResult.Parts.SequenceEqual(expected.Parts);
    }

    private static IReadOnlyDictionary<string, string> RemovePerCallContinuationMetadata(
        IReadOnlyDictionary<string, string>? metadata)
    {
        Dictionary<string, string> batchMetadata = new(
            metadata ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);
        batchMetadata.Remove(ApprovalMetadataKeys.ContinuationClaimId);
        batchMetadata.Remove(ApprovalMetadataKeys.ContinuationState);
        return batchMetadata;
    }

    private static void ValidateApprovalBatchIdentity(
        MemoryContextRequest request,
        MultimodalMessage assistant,
        ToolCall call,
        ApprovalRequest approval) =>
        AuthorityDerivedToolCallProtocolCompletionComposer.ValidateApprovalIdentity(
            request, assistant, call, approval);

    private static void ValidateApprovalBatchSource(
        ApprovalRequest approval,
        string runId,
        int iteration)
    {
        string approvalRunId = ReadRequiredBatchMetadata(
            approval.Metadata,
            OrchestrationEventMetadataKeys.RunId);
        string checkpointRunId = ReadRequiredBatchMetadata(
            approval.Checkpoint.Metadata,
            OrchestrationEventMetadataKeys.RunId);
        if (!string.Equals(approvalRunId, runId, StringComparison.Ordinal) ||
            !string.Equals(checkpointRunId, runId, StringComparison.Ordinal) ||
            approval.Checkpoint.Iteration != iteration)
        {
            throw BatchInconsistent(
                "Approval authority belongs to a different source Run or batch iteration.");
        }
    }

    private static void ValidateBatchResolutionIdentity(
        MemoryContextRequest request,
        ToolCall call,
        ApprovalRequest approval,
        ApprovalResolution resolution) =>
        AuthorityDerivedToolCallProtocolCompletionComposer.ValidateResolutionIdentity(
            request, call, approval, resolution);

    private static bool SameToolCall(ToolCall left, ToolCall? right) =>
        right is not null &&
        string.Equals(left.CallId, right.CallId, StringComparison.Ordinal) &&
        string.Equals(left.ToolId, right.ToolId, StringComparison.Ordinal) &&
        string.Equals(left.ArgumentsJson, right.ArgumentsJson, StringComparison.Ordinal) &&
        string.Equals(left.Reasoning, right.Reasoning, StringComparison.Ordinal);

    private static bool SameToolCall(ToolCall call, ToolExecutionPreparation preparation) =>
        string.Equals(call.CallId, preparation.CallId, StringComparison.Ordinal) &&
        string.Equals(call.ToolId, preparation.ToolId, StringComparison.Ordinal) &&
        string.Equals(call.ArgumentsJson, preparation.ArgumentsJson, StringComparison.Ordinal);

    private static bool SameApprovalClaim(
        ApprovalContinuationClaimIdentity? expected,
        ApprovalContinuationClaimIdentity? actual) =>
        expected is null
            ? actual is null
            : actual is not null &&
              string.Equals(expected.ApprovalId, actual.ApprovalId, StringComparison.Ordinal) &&
              string.Equals(expected.ClaimId, actual.ClaimId, StringComparison.Ordinal);

    private static string ReadRequiredBatchMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string key) =>
        metadata is not null &&
        metadata.TryGetValue(key, out string? value) &&
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw BatchInconsistent($"Required batch authority metadata '{key}' is missing.");

    private static ToolCallBatchException BatchUnavailable(string message, Exception exception) =>
        new("tool.batch.authorityUnavailable", message, exception);

    private static ToolCallBatchException BatchInconsistent(string message) =>
        new("tool.batch.authorityInconsistent", message);

    private sealed class ToolCallBatchException : InvalidOperationException
    {
        public ToolCallBatchException(string code, string message, Exception? innerException = null)
            : base($"{code}: {message}", innerException)
        {
            Code = code;
        }

        public string Code { get; }
    }
}
