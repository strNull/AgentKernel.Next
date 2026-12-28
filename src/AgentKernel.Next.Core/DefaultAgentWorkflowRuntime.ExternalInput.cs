using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    public DefaultAgentWorkflowRuntime(
        IConversationStore conversationStore,
        IThreadStateStore threadStateStore,
        IModelClient modelClient,
        ISkillRegistry skillRegistry,
        IToolCatalog toolCatalog,
        IToolExecutor toolExecutor,
        IApprovalStore approvalStore,
        IMemoryContextPipeline memoryContextPipeline,
        IExternalInputStore externalInputStore,
        ILogger<DefaultAgentWorkflowRuntime>? logger = null,
        IToolExecutionRecorder? toolExecutionRecorder = null,
        IOrchestrationEventRecorder? orchestrationEventRecorder = null,
        IToolExecutionPipeline? toolExecutionPipeline = null,
        IAgentPolicyEvaluator? policyEvaluator = null,
        IAgentRunControlStore? runControlStore = null,
        IModelInvocationExecutor? modelInvocationExecutor = null,
        IModelResponseValidator? modelResponseValidator = null,
        IToolArgumentValidator? toolArgumentValidator = null,
        IToolRiskExplainer? toolRiskExplainer = null,
        ITemplateRenderer? templateRenderer = null,
        IModelPromptComposer? modelPromptComposer = null,
        IAgentPlanStore? planStore = null,
        IAgentReasoningStrategy? reasoningStrategy = null,
        IAgentReasoningStrategyResolver? reasoningStrategyResolver = null)
        : this(
            conversationStore,
            threadStateStore,
            modelClient,
            skillRegistry,
            toolCatalog,
            toolExecutor,
            approvalStore,
            memoryContextPipeline,
            logger,
            toolExecutionRecorder,
            orchestrationEventRecorder,
            toolExecutionPipeline,
            policyEvaluator,
            runControlStore,
            modelInvocationExecutor,
            modelResponseValidator,
            toolArgumentValidator,
            toolRiskExplainer,
            templateRenderer,
            modelPromptComposer,
            planStore,
            reasoningStrategy,
            reasoningStrategyResolver)
    {
        _externalInputStore =
            externalInputStore ?? throw new ArgumentNullException(nameof(externalInputStore));
    }

    internal DefaultAgentWorkflowRuntime(
        IConversationStore conversationStore,
        IThreadStateStore threadStateStore,
        IModelClient modelClient,
        ISkillRegistry skillRegistry,
        IToolCatalog toolCatalog,
        IToolExecutor toolExecutor,
        IApprovalStore approvalStore,
        IMemoryContextPipeline memoryContextPipeline,
        IExternalInputStore externalInputStore,
        ILogger<DefaultAgentWorkflowRuntime>? logger,
        IToolExecutionStateStore toolExecutionStateStore,
        IToolExecutionRecorder? toolExecutionRecorder = null,
        IOrchestrationEventRecorder? orchestrationEventRecorder = null,
        IToolExecutionPipeline? toolExecutionPipeline = null,
        IAgentPolicyEvaluator? policyEvaluator = null,
        IAgentRunControlStore? runControlStore = null,
        IModelInvocationExecutor? modelInvocationExecutor = null,
        IModelResponseValidator? modelResponseValidator = null,
        IToolArgumentValidator? toolArgumentValidator = null,
        IToolRiskExplainer? toolRiskExplainer = null,
        ITemplateRenderer? templateRenderer = null,
        IModelPromptComposer? modelPromptComposer = null,
        IAgentPlanStore? planStore = null,
        IAgentReasoningStrategy? reasoningStrategy = null,
        IAgentReasoningStrategyResolver? reasoningStrategyResolver = null)
        : this(
            conversationStore,
            threadStateStore,
            modelClient,
            skillRegistry,
            toolCatalog,
            toolExecutor,
            approvalStore,
            memoryContextPipeline,
            externalInputStore,
            logger,
            toolExecutionRecorder,
            orchestrationEventRecorder,
            toolExecutionPipeline,
            policyEvaluator,
            runControlStore,
            modelInvocationExecutor,
            modelResponseValidator,
            toolArgumentValidator,
            toolRiskExplainer,
            templateRenderer,
            modelPromptComposer,
            planStore,
            reasoningStrategy,
            reasoningStrategyResolver)
    {
        _toolExecutionStateStore = toolExecutionStateStore
            ?? throw new ArgumentNullException(nameof(toolExecutionStateStore));
    }

    public async Task<ExternalInputResumePreflightResult> PreflightResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);

        List<ExternalInputResumePreflightIssue> issues = new();
        if (_externalInputStore is null)
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.StoreUnavailable,
                "External input resume is not configured for this runtime."));
            return new ExternalInputResumePreflightResult(
                agent,
                request,
                null,
                null,
                null,
                null,
                issues);
        }

        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.RequestIdRequired,
                "External input request id is required."));
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.IdempotencyKeyRequired,
                "An idempotency key is required when external input is submitted."));
        }

        ExternalInputRequest? pendingRequest = string.IsNullOrWhiteSpace(request.RequestId)
            ? null
            : await _externalInputStore.GetRequestAsync(request.RequestId, cancellationToken);
        ExternalInputResolution? existingResolution = string.IsNullOrWhiteSpace(request.RequestId)
            ? null
            : await _externalInputStore.GetResolutionAsync(request.RequestId, cancellationToken);
        ConversationThread? thread = string.IsNullOrWhiteSpace(request.ThreadId)
            ? null
            : await _threadStateStore.GetAsync(request.ThreadId, cancellationToken);
        WorkflowCheckpoint? checkpoint = string.IsNullOrWhiteSpace(request.ThreadId)
            ? null
            : await _threadStateStore.GetLatestCheckpointAsync(request.ThreadId, cancellationToken);

        if (!string.IsNullOrWhiteSpace(request.RequestId) && pendingRequest is null)
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.RequestNotFound,
                $"External input request '{request.RequestId}' was not found."));
        }

        if (pendingRequest is not null)
        {
            AddIdentityIssue(
                issues,
                request.SessionId,
                pendingRequest.SessionId,
                ExternalInputResumePreflightIssueCodes.SessionMismatch,
                "session");
            AddIdentityIssue(
                issues,
                request.ThreadId,
                pendingRequest.ThreadId,
                ExternalInputResumePreflightIssueCodes.ThreadMismatch,
                "thread");
            AddIdentityIssue(
                issues,
                agent.AgentId,
                pendingRequest.AgentId,
                ExternalInputResumePreflightIssueCodes.AgentMismatch,
                "agent");

            if (!IsInputCompatible(pendingRequest.Requirement, request.Input))
            {
                issues.Add(new ExternalInputResumePreflightIssue(
                    ExternalInputResumePreflightIssueCodes.InputKindMismatch,
                    $"Submitted input does not satisfy requirement kind '{pendingRequest.Requirement.Kind}'."));
            }
            else
            {
                ContextRuntimeState? previewContextState =
                    RestoreContextRuntimeState(pendingRequest.Metadata);
                if (previewContextState?.ExternalInputContinuation is not null)
                {
                    ContextExternalInputApplyResult? preview = ApplyContextExternalInput(
                        previewContextState,
                        request.Input,
                        cancellationToken);
                    if (preview is not { IsValid: true })
                    {
                        issues.Add(new ExternalInputResumePreflightIssue(
                            ExternalInputResumePreflightIssueCodes.InputRejected,
                            preview?.Error ??
                            "Submitted input could not resolve the pending context request."));
                    }
                }
            }

            if (pendingRequest.Checkpoint.Iteration + 1 >= agent.ExecutionPolicy.MaxToolIterations)
            {
                issues.Add(new ExternalInputResumePreflightIssue(
                    ExternalInputResumePreflightIssueCodes.IterationLimitReached,
                    "The original run has no remaining model iteration."));
            }
        }

        if (thread is null && !string.IsNullOrWhiteSpace(request.ThreadId))
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.ThreadNotFound,
                $"Thread '{request.ThreadId}' was not found."));
        }
        else if (thread is not null &&
                 thread.Status != ConversationThreadStatus.WaitingForExternalInput)
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.ThreadStatusMismatch,
                $"Thread '{thread.ThreadId}' is in state '{thread.Status}', not WaitingForExternalInput."));
        }

        if (pendingRequest is not null &&
            (checkpoint is null ||
             !checkpoint.CheckpointId.Equals(
                 pendingRequest.Checkpoint.CheckpointId,
                 StringComparison.OrdinalIgnoreCase) ||
             checkpoint.Kind != WorkflowCheckpointKind.AwaitingExternalInput))
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                ExternalInputResumePreflightIssueCodes.CheckpointMismatch,
                "The latest thread checkpoint does not match the pending external input request."));
        }

        if (existingResolution is not null)
        {
            string code = existingResolution.IdempotencyKey.Equals(
                request.IdempotencyKey,
                StringComparison.Ordinal)
                ? ExternalInputResumePreflightIssueCodes.AlreadyResolved
                : ExternalInputResumePreflightIssueCodes.IdempotencyConflict;
            string message = code == ExternalInputResumePreflightIssueCodes.AlreadyResolved
                ? "This external input request has already been submitted."
                : "This external input request is owned by a different idempotency key.";
            issues.Add(new ExternalInputResumePreflightIssue(code, message));
        }

        return new ExternalInputResumePreflightResult(
            agent,
            request,
            pendingRequest,
            existingResolution,
            thread,
            checkpoint,
            issues);
    }

    public async Task<AgentRunResult> ResumeExternalInputAsync(
        AgentProfile agent,
        ExternalInputResumeRequest request,
        IProgress<OrchestrationEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await RejectUnfencedManagedThreadAsync(request.SessionId, agent.AgentId, request.ThreadId, cancellationToken);
        ExternalInputResumePreflightResult preflight =
            await PreflightResumeExternalInputAsync(agent, request, cancellationToken);
        if (!preflight.CanResume ||
            preflight.PendingRequest is null ||
            preflight.Thread is null ||
            _externalInputStore is null)
        {
            throw new InvalidOperationException(
                string.Join(" ", preflight.Issues.Select(issue => issue.Message)));
        }

        ExternalInputRequest pendingRequest = preflight.PendingRequest;
        ConversationThread thread = preflight.Thread;
        ContextRuntimeState? contextState =
            RestoreContextRuntimeState(pendingRequest.Metadata);
        bool isContextContinuation = contextState is not null;
        bool isContextBridgeResume =
            contextState?.ExternalInputContinuation is not null;
        if (isContextBridgeResume)
        {
            ContextExternalInputApplyResult? applied = ApplyContextExternalInput(
                contextState!,
                request.Input,
                cancellationToken);
            if (applied is not { IsValid: true, Resolution: not null })
            {
                throw new InvalidOperationException(
                    applied?.Error ??
                    "Submitted input could not resolve the pending context request.");
            }
        }

        SessionDescriptor? session = await _conversationStore.GetSessionAsync(
            pendingRequest.SessionId,
            cancellationToken);
        if (session is null)
        {
            throw new InvalidOperationException(
                $"Session '{pendingRequest.SessionId}' was not found.");
        }

        ToolResult inputResult = new(
            pendingRequest.SourceToolCallId,
            ExternalInputControlTool.ToolId,
            true,
            "The requested external input was supplied by the host.",
            Metadata: MergeMetadata(
                pendingRequest.Metadata,
                request.Metadata,
                new Dictionary<string, string>
                {
                    [ExternalInputMetadataKeys.ExternalInputRequestId] = pendingRequest.RequestId,
                    [ExternalInputMetadataKeys.ResumeAttemptId] = request.IdempotencyKey
                }),
            Code: ExternalInputResolutionCodes.InputReceived);
        MultimodalMessage toolResultMessage =
            ToolResultModelProjection.CreateMessage(inputResult);

        ExternalInputResolution resolution = new(
            pendingRequest.RequestId,
            DateTimeOffset.UtcNow,
            request.Input,
            request.IdempotencyKey,
            toolResultMessage.MessageId,
            request.Input.MessageId,
            ExternalInputResolutionCodes.InputReceived,
            request.Metadata);
        ExternalInputResolutionBeginResult beginResult =
            await _externalInputStore.TryBeginResolutionAsync(resolution, cancellationToken);
        if (!beginResult.IsStarted)
        {
            throw new InvalidOperationException(
                beginResult.Error ??
                $"External input resolution could not start: {beginResult.Status}.");
        }

        IReadOnlyDictionary<string, string> traceMetadata = MergeMetadata(
            pendingRequest.Checkpoint.Metadata,
            request.Metadata,
            new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.RunId] = pendingRequest.RunId,
                [OrchestrationEventMetadataKeys.SessionId] = pendingRequest.SessionId,
                [OrchestrationEventMetadataKeys.ThreadId] = pendingRequest.ThreadId,
                [OrchestrationEventMetadataKeys.AgentId] = pendingRequest.AgentId,
                [OrchestrationEventMetadataKeys.ExecutionStatus] = "running",
                [OrchestrationEventMetadataKeys.ExternalInputRequestId] = pendingRequest.RequestId,
                [OrchestrationEventMetadataKeys.ResumeAttemptId] = request.IdempotencyKey
            });

        await ReportEventAsync(progress, CreateEvent(
            OrchestrationEventType.ExternalInputResolutionStarted,
            session.SessionId,
            "External input resolution started.",
            thread.ThreadId,
            traceMetadata), cancellationToken);

        if (isContextContinuation)
        {
            if (!isContextBridgeResume)
            {
                RecordContextToolResult(contextState, inputResult);
            }
        }
        else
        {
            await _conversationStore.AppendMessageAsync(
                thread.ThreadId,
                toolResultMessage,
                cancellationToken);
            await _conversationStore.AppendMessageAsync(
                thread.ThreadId,
                request.Input,
                cancellationToken);
        }
        await _externalInputStore.MarkInputAppliedAsync(
            pendingRequest.RequestId,
            request.IdempotencyKey,
            cancellationToken);

        WorkflowCheckpoint receivedCheckpoint = CreateCheckpoint(
            pendingRequest.Checkpoint.Iteration,
            WorkflowCheckpointKind.ExternalInputReceived,
            session,
            thread.ThreadId,
            agent.AgentId,
            pendingRequest.Checkpoint.LastAssistantMessageId,
            metadata: traceMetadata);
        await SaveExecutionCheckpointAsync(receivedCheckpoint, cancellationToken);
        await SavePlanCheckpointIfPresentAsync(
            receivedCheckpoint,
            AgentPlanStatus.Running,
            cancellationToken);
        thread = await _threadStateStore.UpdateStatusAsync(
            thread.ThreadId,
            ConversationThreadStatus.Active,
            cancellationToken);

        AgentRunResult result = await ContinueWorkflowAsync(
            agent,
            session,
            thread,
            request.Input,
            pendingRequest.Checkpoint.Iteration + 1,
            receivedCheckpoint,
            new List<ToolResult> { inputResult },
            pendingRequest.ResponseFormat,
            traceMetadata,
            contextState,
            progress,
            cancellationToken);

        await _externalInputStore.MarkResolvedAsync(
            pendingRequest.RequestId,
            request.IdempotencyKey,
            cancellationToken);
        await ReportEventAsync(progress, CreateEvent(
            OrchestrationEventType.ExternalInputResolved,
            session.SessionId,
            "External input was applied and the run continued.",
            thread.ThreadId,
            MergeMetadata(
                traceMetadata,
                new Dictionary<string, string>
                {
                    [OrchestrationEventMetadataKeys.ExecutionStatus] =
                        result.IsCompleted ? "completed" : result.Thread.Status.ToString()
                })), cancellationToken);

        return result;
    }

    private IReadOnlyList<ToolDefinition> AddExternalInputControlToolIfEnabled(
        IReadOnlyList<ToolDefinition> tools)
    {
        if (_externalInputStore is null && !HasManagedExternalInputCapability)
        {
            return tools;
        }

        ToolDefinition[] result = new ToolDefinition[tools.Count + 1];
        for (int index = 0; index < tools.Count; index++)
        {
            result[index] = tools[index];
        }

        result[^1] = ExternalInputControlTool.Definition;
        return result;
    }

    private async Task<ExternalInputBatchOutcome> HandleExternalInputBatchAsync(
        AgentReasoningLoopOptions loopOptions,
        AgentProfile agent,
        SessionDescriptor session,
        ConversationThread thread,
        MultimodalMessage? latestAssistantMessage,
        IReadOnlyList<ToolCall> toolCalls,
        List<ToolResult> toolResults,
        int iteration,
        ModelResponseFormat? responseFormat,
        IReadOnlyDictionary<string, string> iterationMetadata,
        ContextRuntimeState? contextState,
        IProgress<OrchestrationEvent>? progress,
        CancellationToken cancellationToken)
    {
        ToolCall[] controlCalls = toolCalls
            .Where(ExternalInputControlTool.IsControlCall)
            .ToArray();
        if (controlCalls.Length == 0)
        {
            return ExternalInputBatchOutcome.NotHandled;
        }

        if (controlCalls.Length != 1 || toolCalls.Count != 1)
        {
            await AppendExternalInputProtocolErrorsAsync(
                agent,
                session,
                thread,
                toolCalls,
                toolResults,
                iteration,
                iterationMetadata,
                "kernel.request_external_input must be the only tool call in a model response.",
                cancellationToken);
            return ExternalInputBatchOutcome.HandledWithoutPause;
        }

        ToolCall controlCall = controlCalls[0];
        if (_externalInputStore is null && !HasManagedExternalInputCapability)
        {
            await AppendExternalInputProtocolErrorsAsync(
                agent,
                session,
                thread,
                controlCalls,
                toolResults,
                iteration,
                iterationMetadata,
                "External input resume is not configured for this runtime.",
                cancellationToken);
            return ExternalInputBatchOutcome.HandledWithoutPause;
        }

        if (!ExternalInputControlTool.TryParse(
                controlCall,
                out string prompt,
                out ExternalInputRequirement requirement,
                out string? parseError))
        {
            await AppendExternalInputProtocolErrorsAsync(
                agent,
                session,
                thread,
                controlCalls,
                toolResults,
                iteration,
                iterationMetadata,
                parseError ?? "External input request arguments were invalid.",
                cancellationToken);
            return ExternalInputBatchOutcome.HandledWithoutPause;
        }

        AgentExecutionWorkContext? managedContext = AgentExecutionWorkContext.Current;
        AgentExecutionSnapshot? managedSnapshot = managedContext is null || _executionBoundaryStore is null ? null :
            await _executionBoundaryStore.GetAsync(managedContext.Fence.Scope, managedContext.Fence.AgentExecutionId, cancellationToken);
        bool durableManagedInput = managedSnapshot?.ManagedExternalInputs is not null;
        if (durableManagedInput && (contextState is not null || requirement.Kind != ExternalInputKind.Text ||
                _executionBoundaryStore is not IAgentExecutionExternalInputStore || !ManagedExternalInputRules.ValidateState(managedSnapshot!)) ||
            !durableManagedInput && _externalInputStore is null)
        {
            await AppendExternalInputProtocolErrorsAsync(agent, session, thread, controlCalls, toolResults, iteration,
                iterationMetadata, "This execution does not support the requested external input kind or origin.", cancellationToken);
            return ExternalInputBatchOutcome.HandledWithoutPause;
        }

        string requestId = Guid.NewGuid().ToString("N");
        string runId = iterationMetadata.TryGetValue(
            OrchestrationEventMetadataKeys.RunId,
            out string? tracedRunId)
            ? tracedRunId
            : Guid.NewGuid().ToString("N");
        IReadOnlyDictionary<string, string> waitMetadata = MergeMetadata(
            iterationMetadata,
            CreateContextContinuationMetadata(contextState, controlCall),
            new Dictionary<string, string>
            {
                [OrchestrationEventMetadataKeys.ExecutionStatus] = "waiting_external_input",
                [OrchestrationEventMetadataKeys.ExternalInputRequestId] = requestId,
                [OrchestrationEventMetadataKeys.ExternalInputKind] = requirement.Kind.ToString(),
                [ExternalInputMetadataKeys.SourceToolCallId] = controlCall.CallId
            });
        WorkflowCheckpoint checkpoint = CreateCheckpoint(
            iteration,
            WorkflowCheckpointKind.AwaitingExternalInput,
            session,
            thread.ThreadId,
            agent.AgentId,
            latestAssistantMessage?.MessageId,
            metadata: CreateCheckpointMetadata(loopOptions, waitMetadata));
        ExternalInputRequest externalInputRequest = new(
            requestId,
            runId,
            session.SessionId,
            thread.ThreadId,
            agent.AgentId,
            prompt,
            requirement,
            controlCall.CallId,
            DateTimeOffset.UtcNow,
            checkpoint,
            waitMetadata)
        {
            ResponseFormat = responseFormat
        };

        if (durableManagedInput)
        {
            AgentExecutionWorkContext.JobDelivery delivery = AgentExecutionWorkContext.CurrentJobDelivery ??
                throw new InvalidOperationException("Managed external input requires the current Job lease.");
            ManagedExternalInputWriteResult saved = await ((IAgentExecutionExternalInputStore)_executionBoundaryStore!)
                .SaveManagedExternalInputRequestAsync(new(managedContext!.Fence.Scope, managedContext.Fence, externalInputRequest)
                    { JobLease = delivery.Lease, CheckpointDigest = ExecutionCheckpointIdentity.Compute(checkpoint) }, cancellationToken);
            if (saved.Disposition is not (ManagedExternalInputWriteDisposition.Stored or ManagedExternalInputWriteDisposition.Idempotent))
                throw new InvalidOperationException("Managed external input could not be persisted under its original authority.");
        }
        else await _externalInputStore!.SaveRequestAsync(externalInputRequest, cancellationToken);
        await SaveExecutionCheckpointAsync(checkpoint, cancellationToken);
        await SavePlanCheckpointIfPresentAsync(
            checkpoint,
            AgentPlanStatus.WaitingForExternalInput,
            cancellationToken);
        thread = await _threadStateStore.UpdateStatusAsync(
            thread.ThreadId,
            ConversationThreadStatus.WaitingForExternalInput,
            cancellationToken);

        await ReportEventAsync(progress, CreateEvent(
            OrchestrationEventType.ExternalInputRequested,
            session.SessionId,
            prompt,
            thread.ThreadId,
            waitMetadata), cancellationToken);

        AgentRunResult result = new(
            session,
            thread,
            latestAssistantMessage,
            toolResults,
            null,
            checkpoint,
            false)
        {
            PendingExternalInput = externalInputRequest
        };
        return new ExternalInputBatchOutcome(true, result);
    }

    private async Task AppendExternalInputProtocolErrorsAsync(
        AgentProfile agent,
        SessionDescriptor session,
        ConversationThread thread,
        IReadOnlyList<ToolCall> toolCalls,
        List<ToolResult> toolResults,
        int iteration,
        IReadOnlyDictionary<string, string> iterationMetadata,
        string error,
        CancellationToken cancellationToken)
    {
        for (int toolOrdinal = 0; toolOrdinal < toolCalls.Count; toolOrdinal++)
        {
            ToolCall call = toolCalls[toolOrdinal];
            ToolResult result = new(
                call.CallId,
                call.ToolId,
                false,
                string.Empty,
                error,
                Metadata: MergeMetadata(
                    iterationMetadata,
                    CreateToolTraceMetadata(call, "protocol_error")),
                FailureKind: ToolExecutionFailureKind.InvalidArguments,
                Code: ExternalInputControlTool.ProtocolErrorCode);
            result = await RecordKnownNotExecutedToolAsync(
                session,
                thread,
                agent,
                call,
                null,
                ReadRequiredRunId(iterationMetadata),
                iteration,
                toolOrdinal,
                null,
                result,
                cancellationToken);
            toolResults.Add(result);
            await _conversationStore.AppendMessageAsync(
                thread.ThreadId,
                ToolResultModelProjection.CreateMessage(result),
                cancellationToken);
        }
    }

    private static void AddIdentityIssue(
        ICollection<ExternalInputResumePreflightIssue> issues,
        string actual,
        string expected,
        string code,
        string label)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ExternalInputResumePreflightIssue(
                code,
                $"External input {label} id does not match the pending request."));
        }
    }

    private static bool IsInputCompatible(
        ExternalInputRequirement requirement,
        MultimodalMessage input)
    {
        if (input.Role != MessageRole.User || input.Parts.Count == 0)
        {
            return false;
        }

        return requirement.Kind switch
        {
            ExternalInputKind.Any => true,
            ExternalInputKind.Text => input.Parts
                .OfType<TextMessagePart>()
                .Any(part => !string.IsNullOrWhiteSpace(part.Text)),
            ExternalInputKind.Structured => input.Parts
                .OfType<StructuredDataMessagePart>()
                .Any(),
            ExternalInputKind.FileReference => input.Parts
                .OfType<FileReferenceMessagePart>()
                .Any(),
            ExternalInputKind.Multimodal => input.Parts.Count > 1 ||
                                            input.Parts.Any(part => part is not TextMessagePart),
            _ => false
        };
    }

    private sealed record ExternalInputBatchOutcome(
        bool Handled,
        AgentRunResult? Result)
    {
        public static ExternalInputBatchOutcome NotHandled { get; } = new(false, null);

        public static ExternalInputBatchOutcome HandledWithoutPause { get; } = new(true, null);
    }
}
