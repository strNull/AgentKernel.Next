using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class DefaultAgentWorkflowRuntime
{
    private IGoalContinuityContextProvider? _goalContinuityContextProvider;
    private readonly AsyncLocal<GoalContinuitySession?> _goalContinuitySession = new();
    private const string ContinuityProgressKey = "kernel.goal-continuity.progress.v1";
    private const int ContinuityAuthorityLimit = 256;

    internal void ConfigureGoalContinuity(IGoalContinuityContextProvider? provider) =>
        _goalContinuityContextProvider = provider;

    private sealed class GoalContinuitySession(GoalContinuityOptions options)
    {
        internal GoalContinuityOptions Options { get; } = options;
        internal GoalContinuityContextRequest? Request { get; set; }
        internal GoalContinuityContext? Context { get; set; }
        internal string? ContextIdentity { get; set; }
        internal int Assessments { get; set; }
        internal HashSet<string> AssessedObservations { get; } = new(StringComparer.Ordinal);
        internal IReadOnlyList<GoalContinuityObservation> Observations { get; set; } = [];
        internal GoalContinuityObservationProjection? ObservationProjection { get; set; }
        internal string? SourceObservationIdentity { get; set; }
        internal MultimodalMessage? Candidate { get; set; }
        internal bool AssessNext { get; set; }
        internal GoalContinuityAssessment? LastAssessment { get; set; }
        internal GoalContinuityResult? Stop { get; set; }
    }

    private sealed record ContinuityProgress(string Schema, int Assessments,
        string? ContextIdentity, string[] AssessedObservations);

    private async Task<AgentRunResult> RunWithGoalContinuityAsync(
        AgentProfile agent, AgentExecutionScope scope, AgentExecutionActivationFence fence,
        GoalContinuityOptions? suppliedOptions, string? approvalId,
        Func<Task<AgentRunResult>> run, CancellationToken cancellationToken)
    {
        GoalContinuitySession? previous = _goalContinuitySession.Value;
        GoalContinuitySession? continuity = await ReadGoalContinuitySessionAsync(
            scope, fence, suppliedOptions, approvalId, cancellationToken);
        ManagedExternalInputPolicy? inputPolicy = await ReadManagedExternalInputPolicyAsync(scope, fence, cancellationToken);
        ExecutionStageHandoffPolicy? stageHandoffPolicy = await ReadStageHandoffPolicyAsync(scope, fence, cancellationToken);
        ManagedExternalInputPolicy? previousInputPolicy = _managedExternalInputPolicy.Value;
        ExecutionStageHandoffPolicy? previousStageHandoffPolicy = _stageHandoffPolicy.Value;
        _managedExternalInputPolicy.Value = inputPolicy;
        _stageHandoffPolicy.Value = stageHandoffPolicy;
        _goalContinuitySession.Value = continuity;
        RuntimeBudgetContext? previousBudget = _runtimeBudgetContext.Value;
        _runtimeBudgetContext.Value = new(scope, fence);
        try
        {
            // Approval continuation can execute its original tool before entering the
            // reasoning loop. Resolve the immutable policy and Host source first.
            if (continuity is not null && approvalId is not null)
            {
                await RefreshGoalContinuityContextAsync(continuity, cancellationToken);
                if (continuity.Stop is not null)
                {
                    ApprovalRequest approval = await _approvalStore.GetAsync(approvalId, cancellationToken)
                        ?? throw new InvalidOperationException("Approval source is unavailable.");
                    ConversationThread thread = await _threadStateStore.GetAsync(fence.PrimaryThreadId, cancellationToken)
                        ?? throw new InvalidOperationException("Execution thread is unavailable.");
                    var trace = CreateRunTraceMetadata(agent, approval.Session, thread, new(RunId: fence.RunId));
                    return await ReturnGoalContinuityAsync(continuity, agent, approval.Session, thread,
                        null, [], approval.Checkpoint.Iteration, trace, null, cancellationToken);
                }
            }
            return await run();
        }
        finally
        {
            _goalContinuitySession.Value = previous;
            _runtimeBudgetContext.Value = previousBudget;
            _managedExternalInputPolicy.Value = previousInputPolicy;
            _stageHandoffPolicy.Value = previousStageHandoffPolicy;
        }
    }

    private async Task<GoalContinuitySession?> ReadGoalContinuitySessionAsync(
        AgentExecutionScope scope, AgentExecutionActivationFence fence,
        GoalContinuityOptions? suppliedOptions, string? approvalId, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? snapshot = await RequireBoundaryStore().GetAsync(scope, fence.AgentExecutionId, cancellationToken);
        ManagedExternalInputRecord? externalInput = fence.Kind == ExecutionActivationKind.ExternalInputResume
            ? snapshot?.ManagedExternalInputs?.Requests.SingleOrDefault(r =>
                r.Response?.ContinuationRequestId == fence.ContinuationRequestId) : null;
        GoalContinuityOptions? options = snapshot?.StartPayload?.Payload.RunRequest?.Options?.GoalContinuity;
        if (options is null && suppliedOptions is null)
        {
            ApprovalRequest? approval = approvalId is null ? null : await _approvalStore.GetAsync(approvalId, cancellationToken);
            if (approval?.Checkpoint.Metadata?.ContainsKey(ContinuityProgressKey) == true ||
                externalInput?.Request.Checkpoint.Metadata?.ContainsKey(ContinuityProgressKey) == true)
            {
                // Sealed progress is only a negative signal: do not silently
                // downgrade a resumed opt-in Run when its Start source is lost.
                // It never supplies policy or grants permission to continue.
                GoalContinuitySession unavailable = new(new());
                StopContinuity(unavailable, GoalContinuityStopReason.SourceUnavailable, "continuity.start_source_unavailable");
                return unavailable;
            }
            if (snapshot?.Start is { } legacy && !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, legacy))
                throw new InvalidOperationException("Execution Start source identity is invalid.");
            return null;
        }
        GoalContinuitySession state = new(options ?? suppliedOptions!);
        try
        {
            if (snapshot?.Start is not { } start || options is null || options.MaxAssessments is < 1 or > 8 ||
                (suppliedOptions is not null && suppliedOptions != options) || snapshot.Scope != scope ||
                snapshot.Record.AgentExecutionId != fence.AgentExecutionId || snapshot.Record.PrimaryThreadId != fence.PrimaryThreadId ||
                start.Scope != scope || start.AgentExecutionId != fence.AgentExecutionId ||
                !GoalContinuityObservationProjectionRules.ValidateEnrollment(snapshot) ||
                !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, start))
                throw new InvalidOperationException("Execution continuity source mismatch.");

            List<GoalContinuityControlSource> controls = [];
            string cursor = fence.AdmissionId;
            string? activationRequestId = null;
            MultimodalMessage? activationMessage = null;
            RunExitReceipt? sourceReceipt = null;
            HashSet<string> visited = new(StringComparer.Ordinal);
            // Approval continuations may retain RunId. Admissions/activations, not
            // RunId or wall-clock order, identify the actual causal generation.
            while (cursor != start.Plan.AdmissionId)
            {
                if (!visited.Add(cursor) || visited.Count > ContinuityAuthorityLimit)
                    throw new InvalidOperationException("Execution control lineage is incomplete.");
                ExecutionContinuationRecord operation = snapshot.Continuations.Single(c => c.Plan.AdmissionId == cursor);
                if (sourceReceipt is not null && (sourceReceipt.ActivationId != operation.Plan.ActivationId ||
                    sourceReceipt.RunId != operation.Plan.RunId))
                    throw new InvalidOperationException("Execution predecessor source mismatch.");
                if (!AgentExecutionContinuationCoordinator.PayloadIsValid(snapshot, operation))
                    throw new InvalidOperationException("Execution control source identity is invalid.");
                AgentRunJobPayload payload = snapshot.ContinuationPayloads.Single(p => p.RequestId == operation.RequestId).Payload;
                if (activationRequestId is null)
                {
                    activationRequestId = operation.RequestId;
                    // An automatic segment reuses a real source as its reasoning
                    // anchor; that reuse is not a new user control or message.
                    activationMessage = operation.Intent is ExecutionContinuationIntent.BudgetSegment or
                        ExecutionContinuationIntent.VerificationFeedback ? null :
                        payload.RunRequest?.UserMessage ?? payload.ApprovalResumeRequest?.UserMessage ??
                        (payload.ExternalInputResumeRequest is { } inputPayload
                            ? ManagedExternalInputRules.CreateUserMessage(inputPayload.Submission, operation.RequestId) : null);
                    if (operation.Plan.AdmissionId != fence.AdmissionId || operation.Plan.ActivationId != fence.ActivationId ||
                        operation.Plan.RunId != fence.RunId)
                        throw new InvalidOperationException("Execution activation source mismatch.");
                }
                if (operation.Intent == ExecutionContinuationIntent.NormalResume)
                    controls.Add(new(operation.RequestId, operation.Plan.RunId, payload.RunRequest!.UserMessage));
                RunExitReceipt predecessor = snapshot.ExitReceipts.Single(e => e.ExitReceiptId == operation.PredecessorExitReceiptId);
                if (predecessor.AgentExecutionId != fence.AgentExecutionId ||
                    predecessor.CommittedExecutionVersion > operation.BoundExecutionVersion || predecessor.AdmissionId == cursor)
                    throw new InvalidOperationException("Execution predecessor identity is invalid.");
                cursor = predecessor.AdmissionId;
                sourceReceipt = predecessor;
            }
            if ((sourceReceipt is not null && (sourceReceipt.ActivationId != start.Plan.ActivationId ||
                    sourceReceipt.RunId != start.Plan.RunId)) ||
                (activationRequestId is null && (fence.ActivationId != start.Plan.ActivationId || fence.RunId != start.Plan.RunId)))
                throw new InvalidOperationException("Execution Start activation source mismatch.");
            AgentRunRequest originalRun = snapshot.StartPayload!.Payload.RunRequest!;
            controls.Add(new(start.RequestId, start.Plan.RunId, originalRun.UserMessage));
            controls.Reverse();
            BudgetSegmentActivationProof? segment = ExecutionIterationBudgetRules.CreateSegmentProof(snapshot, fence.AdmissionId);
            bool automaticRun = snapshot.IterationBudget?.Reservations.Any(reservation =>
                reservation.RunId == fence.RunId && reservation.SourceKind == ExecutionBudgetActivationOrigin.BudgetSegment) == true;
            if (automaticRun && (segment is null || segment.RunId != fence.RunId ||
                segment.CurrentActivationId != fence.ActivationId || segment.Scope != scope ||
                segment.RealControl.SourceRequestId != controls[^1].RequestId ||
                segment.RealControl.SourceRunId != controls[^1].RunId))
                throw new InvalidOperationException("Execution automatic segment source proof is invalid.");
            VerificationFeedbackActivationProof? feedback = ReadVerificationFeedbackProof(snapshot, fence, controls);
            state.Request = new(scope, fence.AgentExecutionId, fence.PrimaryThreadId, fence.RunId,
                snapshot.Record.GoalAnchorRef, start.RequestId, activationRequestId ?? start.RequestId,
                fence.Kind, originalRun.UserMessage, activationRequestId is null ? originalRun.UserMessage : activationMessage, controls.ToArray())
            {
                BudgetSegment = segment,
                VerificationFeedback = feedback,
                ExternalInput = externalInput?.Response is { } response
                    ? ManagedExternalInputContext.Create(snapshot, response.ContinuationRequestId,
                        snapshot.Continuations.Single(c => c.RequestId == response.ContinuationRequestId).Plan, response.Submission)
                    : null
            };

            if (approvalId is not null || fence.Kind == ExecutionActivationKind.ExternalInputResume)
            {
                ApprovalRequest? approval = approvalId is null ? null : await _approvalStore.GetAsync(approvalId, cancellationToken);
                IReadOnlyDictionary<string, string>? progressMetadata = approval?.Checkpoint.Metadata ?? externalInput?.Request.Checkpoint.Metadata;
                if (progressMetadata is null ||
                    !progressMetadata.TryGetValue(ContinuityProgressKey, out string? encoded) || encoded.Length > 8192)
                    throw new InvalidOperationException("Continuity progress is unavailable.");
                ContinuityProgress? progress = options.ObservationProjection is null
                    ? JsonSerializer.Deserialize<ContinuityProgress>(encoded)
                    : ReadSourceContinuityProgress(encoded, options.MaxAssessments);
                if (progress is null || progress.Schema != ContinuityProgressSchema(options) ||
                    progress.Assessments < 0 || progress.Assessments > options.MaxAssessments ||
                    progress.AssessedObservations is null || progress.AssessedObservations.Length > options.MaxAssessments)
                    throw new InvalidOperationException("Continuity progress is invalid.");
                state.Assessments = progress.Assessments;
                state.ContextIdentity = progress.ContextIdentity;
                foreach (string identity in progress.AssessedObservations)
                    if (identity.Length != 64 ||
                        options.ObservationProjection is not null && identity.Any(character =>
                            character is not (>= '0' and <= '9') and not (>= 'A' and <= 'F')) ||
                        !state.AssessedObservations.Add(identity))
                        throw new InvalidOperationException("Continuity progress identity is invalid.");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.source_invalid"); }
        return state;
    }

    private static ContinuityProgress? ReadSourceContinuityProgress(string encoded, int maxAssessments)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(encoded, new JsonDocumentOptions { MaxDepth = 4 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            HashSet<string> fields = new(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
                if (property.Name is not ("Schema" or "Assessments" or "ContextIdentity" or "AssessedObservations") ||
                    !fields.Add(property.Name)) return null;
            if (fields.Count != 4 || root.GetProperty("Schema").ValueKind != JsonValueKind.String ||
                root.GetProperty("Schema").GetString() != "goal-continuity-source-progress-v1" ||
                root.GetProperty("Assessments").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("Assessments").TryGetInt32(out int assessments) ||
                assessments < 0 || assessments > maxAssessments ||
                root.GetProperty("AssessedObservations").ValueKind != JsonValueKind.Array)
                return null;

            List<string> identities = [];
            HashSet<string> distinct = new(StringComparer.Ordinal);
            foreach (JsonElement value in root.GetProperty("AssessedObservations").EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || !IsSourceContinuityDigest(value.GetString()) ||
                    !distinct.Add(value.GetString()!)) return null;
                identities.Add(value.GetString()!);
                if (identities.Count > maxAssessments) return null;
            }
            if (identities.Count > assessments) return null;
            JsonElement context = root.GetProperty("ContextIdentity");
            string? contextIdentity;
            if (context.ValueKind == JsonValueKind.Null)
            {
                // A null source is only meaningful before any assessment/progress was observed.
                // Missing fields never stand in for this explicit initial state.
                if (assessments != 0 || identities.Count != 0) return null;
                contextIdentity = null;
            }
            else if (context.ValueKind == JsonValueKind.String && IsSourceContinuityDigest(context.GetString()))
                contextIdentity = context.GetString();
            else
                return null;
            return new("goal-continuity-source-progress-v1", assessments, contextIdentity, identities.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSourceContinuityDigest(string? identity) => identity is { Length: 64 } &&
        identity.All(character => character is (>= '0' and <= '9') or (>= 'A' and <= 'F'));

    private async Task<bool> IsAutomaticContinuationRunAsync(AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Options?.ExecutionAdmission is not { } fence) return false;
        RuntimeBudgetContext context = _runtimeBudgetContext.Value ??
            throw new InvalidOperationException("Managed execution source context is unavailable.");
        AgentExecutionSnapshot snapshot = await RequireBoundaryStore().GetAsync(
            context.Scope, fence.AgentExecutionId, cancellationToken) ??
            throw new InvalidOperationException("Managed execution source is unavailable.");
        ExecutionContinuationRecord? operation = snapshot.Continuations.SingleOrDefault(
            candidate => candidate.Plan.AdmissionId == fence.AdmissionId);
        if (operation?.Intent is not (ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback))
            return false;

        GoalContinuityContextRequest? source = _goalContinuitySession.Value?.Request;
        if (operation.Intent == ExecutionContinuationIntent.VerificationFeedback)
        {
            VerificationFeedbackActivationProof? feedback = source is null ? null :
                ReadVerificationFeedbackProof(snapshot, fence, source.ControlSources);
            if (source?.VerificationFeedback is null || feedback is null ||
                JsonSerializer.Serialize(source.VerificationFeedback) != JsonSerializer.Serialize(feedback) ||
                JsonSerializer.Serialize(request.UserMessage) != JsonSerializer.Serialize(source.ControlSources[^1].UserMessage))
                throw new InvalidOperationException("Verification feedback must retain its exact real source anchor.");
            return true;
        }
        BudgetSegmentActivationProof? proof = ExecutionIterationBudgetRules.CreateSegmentProof(snapshot, fence.AdmissionId);
        if (source?.BudgetSegment is null || proof is null ||
            JsonSerializer.Serialize(source.BudgetSegment) != JsonSerializer.Serialize(proof) ||
            operation.Plan.RunId != fence.RunId || operation.Plan.ActivationId != fence.ActivationId ||
            source.ControlSources.Count == 0 ||
            JsonSerializer.Serialize(request.UserMessage) != JsonSerializer.Serialize(source.ControlSources[^1].UserMessage))
            throw new InvalidOperationException("Automatic segment must retain its exact real source anchor.");
        return true;
    }

    private async Task RefreshGoalContinuityContextAsync(GoalContinuitySession state, CancellationToken cancellationToken)
    {
        if (state.Stop is not null) return;
        if (state.Request is null || _goalContinuityContextProvider is null)
        { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.source_unavailable"); return; }
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            GoalContinuityContext? context = await _goalContinuityContextProvider.GetContextAsync(state.Request, timeout.Token)
                .WaitAsync(timeout.Token);
            if (context is null || context.AgentExecutionId != state.Request.AgentExecutionId ||
                context.GoalAnchorRef != state.Request.GoalAnchorRef || !Enum.IsDefined(context.Control) ||
                new[] { context.GoalSourceId, context.GoalRevision, context.ControlSourceId, context.ControlRevision }
                    .Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 512) ||
                string.IsNullOrWhiteSpace(context.Goal) || context.Goal.Length > 32000 ||
                context.Constraints is null || context.Constraints.Count > 128 ||
                context.Constraints.Any(s => s is null || s.Length > 16000) ||
                context.Constraints.Sum(s => (long)s.Length) > 128000)
            { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.source_unavailable"); return; }
            // A freshly observed human stop wins over a previous Continue observation.
            if (context.Control != GoalContinuityControl.Continue)
            {
                StopContinuity(state, context.Control == GoalContinuityControl.WaitForHuman
                    ? GoalContinuityStopReason.NeedHumanInput : GoalContinuityStopReason.CancelRequested,
                    "continuity.human_control");
                return;
            }
            string identity = ContinuityHash(JsonSerializer.Serialize(context));
            if (state.ContextIdentity is not null && state.ContextIdentity != identity)
            { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.source_changed"); return; }
            state.ContextIdentity = identity;
            state.Context = context with { Constraints = context.Constraints.ToArray() };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.source_unreadable"); }
    }

    private async Task ReadGoalContinuityAuthorityAsync(GoalContinuitySession state, CancellationToken cancellationToken)
    {
        if (state.Stop is not null || state.Request is null) return;
        try
        {
            var request = state.Request;
            AgentExecutionSnapshot? snapshot = await RequireBoundaryStore().GetAsync(
                request.Scope, request.AgentExecutionId, cancellationToken);
            if (snapshot is null || snapshot.Scope != request.Scope || snapshot.Record.AgentExecutionId != request.AgentExecutionId ||
                snapshot.Record.PrimaryThreadId != request.ThreadId || _toolExecutionStateStore is null)
            { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.authority_unavailable"); return; }
            if (state.Options.ObservationProjection is not null &&
                (snapshot.Start is not { } start || !GoalContinuityObservationProjectionRules.ValidateEnrollment(snapshot) ||
                    GoalContinuityObservationProjectionRules.GetPolicy(snapshot) != state.Options.ObservationProjection ||
                    !AgentExecutionStartCoordinator.PayloadIsValid(snapshot, start)))
            { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.source_invalid"); return; }
            AgentExecutionReferences references = snapshot.Admission?.Boundary is { } boundary
                ? ExecutionBoundaryRules.Union(snapshot.References, boundary.RuntimeReferences)
                : snapshot.References;
            if (references.EvidenceIds.Count > 0)
            { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.evidence_reader_unavailable"); return; }
            IReadOnlyList<ToolExecutionState> tools = await _toolExecutionStateStore.QueryToolExecutionStatesAsync(
                new(request.Scope.SessionId, request.ThreadId, request.Scope.AgentId, Take: ContinuityAuthorityLimit), cancellationToken);
            if (tools.Count >= ContinuityAuthorityLimit || tools.Select(t => t.ExecutionId).Distinct(StringComparer.Ordinal).Count() != tools.Count ||
                tools.Any(t => t.Preparation.SessionId != request.Scope.SessionId || t.Preparation.ThreadId != request.ThreadId ||
                    t.Preparation.AgentId != request.Scope.AgentId || !references.ToolExecutionIds.Contains(t.ExecutionId) ||
                    !references.RunIds.Contains(t.Preparation.RunId)) ||
                references.ToolExecutionIds.Any(id => !tools.Any(t => t.ExecutionId == id)))
            { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.tool_references_invalid"); return; }
            if (tools.Any(t => t.EffectKnowledge == ToolEffectKnowledge.Unknown || !ToolExecutionStateRules.IsCoherentTerminal(t)))
            { StopContinuity(state, GoalContinuityStopReason.NeedReconciliation, "continuity.tool_effect_unsettled"); return; }

            IReadOnlyList<ApprovalRequest> approvals = await _approvalStore.QueryAsync(
                new(request.Scope.SessionId, request.ThreadId, request.Scope.AgentId, Take: ContinuityAuthorityLimit), cancellationToken);
            if (approvals.Count >= ContinuityAuthorityLimit ||
                approvals.Any(a => !references.ApprovalIds.Contains(a.ApprovalId)) ||
                references.ApprovalIds.Any(id => !approvals.Any(a => a.ApprovalId == id)))
            { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.approval_references_invalid"); return; }
            foreach (ApprovalRequest approval in approvals)
            {
                ApprovalResolution? resolution = await _approvalStore.GetResolutionAsync(approval.ApprovalId, cancellationToken);
                ApprovalContinuation? continuation = await _approvalStore.GetContinuationAsync(approval.ApprovalId, cancellationToken);
                if (resolution is null)
                { StopContinuity(state, GoalContinuityStopReason.NeedApproval, "continuity.approval_pending"); return; }
                if (resolution.Decision != ApprovalDecisionKind.Approved)
                {
                    // The current rejection is sufficient to stop further model
                    // work, not to attest settlement. The original boundary will
                    // check settlement after this Runtime work item returns.
                    if (resolution.Decision is ApprovalDecisionKind.Rejected or ApprovalDecisionKind.Cancelled &&
                        snapshot.Admission?.ActivationReceipt?.ApprovalId == approval.ApprovalId)
                    { StopContinuity(state, GoalContinuityStopReason.NeedHumanInput, "continuity.approval_denied"); return; }
                    if (!AgentExecutionDeniedApprovalProvenance.HasSettled(snapshot, approval.ApprovalId, resolution, allowCurrentRuntime: true))
                    { StopContinuity(state, GoalContinuityStopReason.NeedReconciliation, "continuity.denial_unsettled"); return; }
                }
                else if (continuation?.State != ApprovalContinuationState.Applied)
                { StopContinuity(state, GoalContinuityStopReason.NeedReconciliation, "continuity.approval_unsettled"); return; }
            }
            if (state.Options.ObservationProjection is not null)
            {
                // Complete authority and original-result identities are checked before selecting
                // any display body. Omission never hides a blocking effect or missing reference.
                if (tools.Any(tool => tool.Result is null || tool.Result.CallId != tool.Preparation.CallId ||
                    tool.Result.ToolId != tool.Preparation.ToolId))
                { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.tool_result_mismatch"); return; }
                if (!GoalContinuityObservationProjector.TryCreate(request.Scope, request.AgentExecutionId,
                    request.ThreadId, tools, out GoalContinuityObservationProjection? projection, out string issue))
                { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, issue); return; }
                if (projection is null)
                { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.observation_projection_unavailable"); return; }
                state.ObservationProjection = projection;
                state.SourceObservationIdentity = projection.SourceIdentity;
                state.Observations = projection.Observations;
                return;
            }

            // Preserve the original null-policy projection, length gate and progress identity.
            List<GoalContinuityObservation> observations = [];
            foreach (ToolExecutionState tool in tools.OrderBy(t => t.ExecutionId, StringComparer.Ordinal))
            {
                if (tool.Result is null || tool.Result.CallId != tool.Preparation.CallId || tool.Result.ToolId != tool.Preparation.ToolId)
                { StopContinuity(state, GoalContinuityStopReason.SourceConflict, "continuity.tool_result_mismatch"); return; }
                _toolCatalog.TryGetDefinition(tool.Preparation.ToolId, out ToolDefinition? definition);
                observations.Add(new(tool.ExecutionId, tool.Preparation.ToolId, tool.Preparation.CallId, tool.EffectKnowledge,
                    ToolResultModelProjection.CreateMessage(tool.Result, definition).GetPrimaryText()));
            }
            if (observations.Sum(o => (long)o.ModelVisibleResult.Length) > 128000)
            { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.observations_limit"); return; }
            state.Observations = observations;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        { StopContinuity(state, GoalContinuityStopReason.SourceUnavailable, "continuity.authority_unreadable"); }
    }

    private static void StopContinuity(GoalContinuitySession state, GoalContinuityStopReason reason, string code) =>
        state.Stop = new(reason, code, state.Assessments, state.LastAssessment);

    private static string ContinuityHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ContinuityProgressSchema(GoalContinuityOptions options) =>
        options.ObservationProjection is null ? "goal-continuity-progress-v1" : "goal-continuity-source-progress-v1";

    private static IReadOnlyDictionary<string, string> WithContinuityProgress(
        IReadOnlyDictionary<string, string> metadata, GoalContinuitySession state)
    {
        Dictionary<string, string> result = new(metadata, StringComparer.OrdinalIgnoreCase)
        {
            [ContinuityProgressKey] = JsonSerializer.Serialize(new ContinuityProgress(ContinuityProgressSchema(state.Options),
                state.Assessments, state.ContextIdentity, state.AssessedObservations.Order(StringComparer.Ordinal).ToArray()))
        };
        return result;
    }

    private async Task<AgentRunResult> ReturnGoalContinuityAsync(GoalContinuitySession state, AgentProfile agent,
        SessionDescriptor session, ConversationThread thread, MultimodalMessage? candidate,
        IReadOnlyList<ToolResult> tools, int iteration, IReadOnlyDictionary<string, string> metadata,
        IProgress<OrchestrationEvent>? progress, CancellationToken cancellationToken,
        Func<WorkflowCheckpoint, ExecutionStageHandoffReport>? stageHandoff = null)
    {
        GoalContinuityResult outcome = state.Stop ?? new(GoalContinuityStopReason.Indeterminate,
            "continuity.indeterminate", state.Assessments, state.LastAssessment);
        var trace = new Dictionary<string, string>(WithContinuityProgress(metadata, state), StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.ExecutionStatus] = "returned",
            [OrchestrationEventMetadataKeys.Reason] = outcome.ReasonCode,
            ["goalContinuityStopReason"] = outcome.StopReason.ToString()
        };
        // Completed is the existing mechanical returned-checkpoint kind. Do not
        // mark a plan, Thread, Execution or business goal as successfully completed.
        WorkflowCheckpoint checkpoint = CreateCheckpoint(Math.Max(0, iteration), WorkflowCheckpointKind.Completed,
            session, thread.ThreadId, agent.AgentId, candidate?.MessageId, metadata: trace);
        if (stageHandoff is not null)
            checkpoint = checkpoint with { StageHandoff = stageHandoff(checkpoint) };
        await SaveExecutionCheckpointAsync(checkpoint, cancellationToken);
        ConversationThread active = await _threadStateStore.UpdateStatusAsync(thread.ThreadId, ConversationThreadStatus.Active, cancellationToken);
        await ReportEventAsync(progress, CreateEvent(OrchestrationEventType.CheckpointSaved, session.SessionId,
            "Run returned with a goal-continuity disposition; goal verification remains separate.", thread.ThreadId, trace), cancellationToken);
        return new AgentRunResult(session, active, candidate, tools, null, checkpoint, false) { GoalContinuity = outcome };
    }
}
