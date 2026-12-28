using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>A validated Host refusal remains typed without granting any execution authority.</summary>
internal sealed class ExecutionBudgetAuthorizationException(ExecutionContinuationAuthorizationDisposition disposition)
    : InvalidOperationException("Execution budget authorization did not allow this operation.")
{
    internal ExecutionContinuationAuthorizationDisposition Disposition { get; } = disposition;
}

/// <summary>
/// Fresh read-only Host authorization supplements the original admission/Job/Approval/Tool gates.
/// A storage attestation is a deployment prerequisite, not a technical fence against old binaries.
/// </summary>
internal sealed class ExecutionBudgetAuthority(
    IAgentExecutionIterationBudgetStore executions, IAgentRunJobStore jobs,
    IToolExecutionStateStore tools, IGoalContinuityContextProvider? goals,
    IExecutionContinuationAuthorizationProvider? authorization, IModelClient modelClient,
    ExecutionBudgetRuntimeBinding? runtimeBinding, ExecutionBudgetStorageReadiness? readiness,
    IExecutionOutcomeVerificationProvider? verificationProvider = null,
    IExecutionVerifiedOutcomeHost? outcomeHost = null, bool verificationJointAuthorityAvailable = false,
    bool evaluationAdviceConfigured = false)
{
    internal bool MatchesDriverBinding(ExecutionBudgetRuntimeBinding runtime,
        ExecutionBudgetStorageReadiness storage)
    {
        try { RequireConfiguration(); return runtime == runtimeBinding && storage == readiness; }
        catch (Exception exception) when (exception is not OperationCanceledException) { return false; }
    }

    internal async Task<ExecutionBudgetBinding?> BindStartAsync(AgentExecutionSnapshot current,
        AgentExecutionStartRequest request, ExecutionContinuationPlan plan, string fingerprint,
        CancellationToken cancellationToken)
    {
        RequireSnapshot(current);
        ExecutionIterationBudgetPolicy? policy = request.RunRequest.Options?.ExecutionIterationBudget;
        if (policy is null)
        {
            if (current.IterationBudget is not null) throw Invalid();
            return null;
        }
        if (current.Start is not null || current.IterationBudget is not null ||
            request.RunRequest.Options?.GoalContinuity is null || request.Scope != current.Scope ||
            request.AgentExecutionId != current.Record.AgentExecutionId ||
            request.Agent.AgentId != current.Scope.AgentId ||
            policy.MaxTotalIterationSlots < (long)request.Agent.ExecutionPolicy.MaxToolIterations +
                ExecutionIterationBudgetRules.AdviceAllocation(policy) ||
            request.Agent.ExecutionPolicy.MaxToolIterations < 1) throw Invalid();
        RequireConfiguration(policy, enrollingStart: true);
        RequireActive(current);
        string policyFingerprint = ExecutionIterationBudgetRules.PolicyFingerprint(current.Scope,
            current.Record.AgentExecutionId, request.StartRequestId, policy);
        GoalContinuityContextRequest context = new(current.Scope, current.Record.AgentExecutionId,
            current.Record.PrimaryThreadId, plan.RunId, current.Record.GoalAnchorRef, request.StartRequestId,
            request.StartRequestId, ExecutionActivationKind.Run, request.RunRequest.UserMessage,
            request.RunRequest.UserMessage, [new(request.StartRequestId, plan.RunId, request.RunRequest.UserMessage)]);
        ExecutionContinuationAuthorizationSnapshot observed = await ReadAsync(current, request.StartRequestId,
            policy, policyFingerprint, ExecutionBudgetActivationOrigin.InitialStart, request.StartRequestId,
            fingerprint, context, cancellationToken);
        return new(policyFingerprint, Environment(request.Agent, observed), Control(context, observed), readiness!);
    }

    internal async Task<ExecutionBudgetBinding?> BindContinuationAsync(AgentExecutionSnapshot current,
        AgentExecutionContinuationRequest request, ExecutionContinuationPlan plan, string fingerprint,
        CancellationToken cancellationToken)
    {
        RequireSnapshot(current);
        if (current.IterationBudget is not { } budget)
        {
            if (request.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback ||
                request.RunRequest?.Options?.ExecutionIterationBudget is not null) throw Invalid();
            return null;
        }
        RequireConfiguration(budget.Policy);
        RunExitReceipt predecessor = current.ExitReceipts.Single(x => x.ExitReceiptId == request.PredecessorExitReceiptId);
        bool externalInput = request.Intent == ExecutionContinuationIntent.ExternalInputContinuation;
        if (externalInput && (!ManagedExternalInputRules.ValidateSubmission(request.ExternalInput) ||
            !ManagedExternalInputRules.MatchesPending(current, request.ExternalInput!) ||
            !ExecutionIterationBudgetRules.ExternalInputBoundaryMatches(current, request.ExternalInput,
                predecessor, plan.RunId, budget.RunIterationLimit))) throw Invalid();
        RequireActive(current, externalInput);
        if (current.AcceptedExitReceipt is not { } accepted ||
            predecessor.AgentExecutionId != current.Record.AgentExecutionId ||
            accepted.ExitReceiptId != predecessor.ExitReceiptId ||
            !CanonicalReceipt(accepted).SequenceEqual(CanonicalReceipt(predecessor)) || request.Scope != current.Scope ||
            request.AgentExecutionId != current.Record.AgentExecutionId) throw Invalid();
        bool verifiedBudgetPolicy = budget.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification?.Schema ==
            ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema;
        if (verifiedBudgetPolicy && request.Intent == ExecutionContinuationIntent.BudgetSegment) throw Invalid();
        if (verifiedBudgetPolicy && predecessor.Classification == ExecutionExitClassification.Returned &&
            (predecessor.CheckpointBinding?.VerificationBoundary is not { } boundaryKind || !Enum.IsDefined(boundaryKind)))
            throw Invalid();
        bool verifiedBudgetBoundary = verifiedBudgetPolicy &&
            predecessor.Classification == ExecutionExitClassification.Returned &&
            predecessor.CheckpointBinding?.VerificationBoundary == ExecutionVerificationBoundaryKind.BudgetExhausted;
        if (verifiedBudgetBoundary && request.Intent != ExecutionContinuationIntent.VerificationFeedback) throw Invalid();
        ExecutionRunBudgetReservation prior = budget.Reservations.Single(r => r.RunId == predecessor.RunId);
        ExecutionBudgetActivationOrigin origin = Origin(request.Intent);
        GoalContinuityContextRequest context = BuildContext(current, request.ContinuationRequestId, plan,
            request.Intent, request.PredecessorExitReceiptId, request.RunRequest?.UserMessage ?? request.ApprovalRequest?.UserMessage,
            request.ExternalInput);
        // Before Bind, the proof describes the exact proposed operation only. The Host must verify
        // its source against the durable predecessor; a caller's proof is never authorization.
        if (origin == ExecutionBudgetActivationOrigin.BudgetSegment)
            context = context with { BudgetSegment = new(current.Scope, current.Record.AgentExecutionId,
                current.Start!.RequestId, budget.PolicyFingerprint, budget.Policy.AuthorizationSourceRef,
                budget.Policy.AuthorizationRevision, request.ContinuationRequestId, request.ContinuationRequestId,
                budget.Reservations.Count + 1, plan.RunId, plan.AdmissionId, plan.ActivationId,
                plan.AdmissionId, plan.ActivationId, predecessor.ExitReceiptId, prior.RealControl) };
        else if (origin is ExecutionBudgetActivationOrigin.ApprovalContinuation or ExecutionBudgetActivationOrigin.ExternalInputContinuation &&
            prior.SourceKind == ExecutionBudgetActivationOrigin.BudgetSegment)
            context = context with { BudgetSegment = new(current.Scope, current.Record.AgentExecutionId,
                current.Start!.RequestId, budget.PolicyFingerprint, budget.Policy.AuthorizationSourceRef,
                budget.Policy.AuthorizationRevision, prior.SourceRequestId, prior.ReservationId,
                budget.Reservations.TakeWhile(r => r.ReservationId != prior.ReservationId).Count() + 1,
                prior.RunId, prior.AdmissionId, prior.ActivationId, plan.AdmissionId, plan.ActivationId,
                prior.PredecessorExitReceiptId!, prior.RealControl) };
        if (origin == ExecutionBudgetActivationOrigin.VerificationFeedback)
        {
            ExecutionVerificationFeedback feedback = request.VerificationFeedback ?? throw Invalid();
            if (!ExecutionVerificationFeedbackRules.ValidateFeedback(feedback) ||
                feedback.Conclusion != ExecutionVerificationConclusion.NotSatisfied ||
                feedback.Request != ExecutionVerificationFeedbackRules.CreateRequest(current) ||
                request.ContinuationRequestId != ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(feedback.Request) ||
                !ExecutionVerificationFeedbackRules.HasNovelFeedback(current, feedback) ||
                request.RunRequest is null || JsonSerializer.Serialize(ControlMessage(request.RunRequest.UserMessage)) !=
                    JsonSerializer.Serialize(ControlMessage(context.ControlSources[^1].UserMessage))) throw Invalid();
            if (verifiedBudgetBoundary &&
                feedback.ContinuationReadiness != ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue)
                throw Invalid();
            context = context with { VerificationFeedback = new(current.Scope, current.Record.AgentExecutionId,
                current.Start!.RequestId, budget.PolicyFingerprint, request.ContinuationRequestId,
                request.ContinuationRequestId, plan.RunId, plan.AdmissionId, plan.ActivationId,
                plan.AdmissionId, plan.ActivationId, predecessor.ExitReceiptId, prior.RealControl,
                request.RunRequest.Options!.VerificationFeedbackRef!) };
        }
        else if (origin is ExecutionBudgetActivationOrigin.ApprovalContinuation or ExecutionBudgetActivationOrigin.ExternalInputContinuation &&
            prior.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback)
        {
            VerificationFeedbackActivationProof source = ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(
                current, predecessor.AdmissionId) ?? throw Invalid();
            context = context with { VerificationFeedback = source with
                { CurrentAdmissionId = plan.AdmissionId, CurrentActivationId = plan.ActivationId, CurrentFence = null } };
        }
        ExecutionContinuationAuthorizationSnapshot observed = await ReadAsync(current, current.Start!.RequestId,
            budget.Policy, budget.PolicyFingerprint, origin, request.ContinuationRequestId, fingerprint, context, cancellationToken);
        ExecutionBudgetEnvironmentBinding environment = Environment(request.Agent, observed);
        ExecutionBudgetRealControlBinding control = Control(context, observed);
        if (environment != budget.Environment || readiness != budget.StorageReadiness ||
            (origin != ExecutionBudgetActivationOrigin.ExplicitNormalResume && control != prior.RealControl)) throw Invalid();
        IReadOnlyList<string> observations = [];
        if (origin == ExecutionBudgetActivationOrigin.BudgetSegment ||
            origin == ExecutionBudgetActivationOrigin.VerificationFeedback && verifiedBudgetBoundary)
            observations = await ReadObservationsAsync(current, predecessor.RunId, cancellationToken);
        return new(budget.PolicyFingerprint, environment, control, readiness!)
        { PredecessorObservationFingerprints = observations };
    }

    internal async Task VerifyOperationAsync(AgentExecutionSnapshot current, string requestId,
        CancellationToken cancellationToken)
    {
        RequireSnapshot(current);
        if (current.IterationBudget is not { } budget) return;
        RequireConfiguration(budget.Policy);
        bool start = current.Start!.RequestId == requestId;
        ExecutionContinuationRecord? continuation = start ? null : current.Continuations.Single(x => x.RequestId == requestId);
        RequireActive(current, continuation?.Intent == ExecutionContinuationIntent.ExternalInputContinuation);
        ExecutionContinuationPlan plan = start ? current.Start.Plan : continuation!.Plan;
        AgentRunJobPayload payload = start ? current.StartPayload!.Payload :
            current.ContinuationPayloads.Single(p => p.RequestId == requestId).Payload;
        if (!ExecutionIterationBudgetRules.Allows(current, plan.AdmissionId, plan.RunId, plan.ActivationId) ||
            (start ? !AgentExecutionStartCoordinator.PayloadIsValid(current, current.Start) :
                !AgentExecutionContinuationCoordinator.PayloadIsValid(current, continuation!))) throw Invalid();
        ExecutionRunBudgetReservation reservation = budget.Reservations.Single(r => r.RunId == plan.RunId);
        GoalContinuityContextRequest context = BuildBoundContext(current, plan, payload, continuation);
        ExecutionContinuationAuthorizationSnapshot observed = await ReadAsync(current, current.Start.RequestId,
            budget.Policy, budget.PolicyFingerprint, start ? ExecutionBudgetActivationOrigin.InitialStart : Origin(continuation!.Intent),
            requestId, start ? current.Start.Fingerprint : continuation!.Fingerprint, context, cancellationToken);
        if (Environment(payload.Agent, observed) != budget.Environment || readiness != budget.StorageReadiness ||
            Control(context, observed) != reservation.RealControl) throw Invalid();
        AgentExecutionSnapshot? latest = await executions.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
        if (latest is null || !CanonicalSnapshot(current).SequenceEqual(CanonicalSnapshot(latest))) throw Invalid();
    }

    internal async Task VerifyRuntimeAsync(AgentExecutionScope scope, AgentExecutionActivationFence fence,
        AgentProfile agent, CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot current = await executions.GetAsync(scope, fence.AgentExecutionId, cancellationToken) ??
            throw new InvalidOperationException("The AgentExecution activation fence is missing or unavailable.");
        RequireSnapshot(current);
        if (current.IterationBudget is not { } budget) return;
        if (current.Scope != scope || current.Record.AgentExecutionId != fence.AgentExecutionId ||
            current.Record.PrimaryThreadId != fence.PrimaryThreadId ||
            current.Admission?.AdmissionId != fence.AdmissionId || current.Admission.RunId != fence.RunId ||
            current.Admission.ActivationReceipt?.ActivationId != fence.ActivationId ||
            current.Admission.Phase != ExecutionAdmissionPhase.Activated ||
            current.Admission.Boundary?.HandoffIntent is not null || current.Admission.Boundary?.ExitReceipt is not null ||
            !ExecutionIterationBudgetRules.Allows(current, fence.AdmissionId, fence.RunId, fence.ActivationId) ||
            !ExecutionIterationBudgetRules.AllowsOwner(current, fence.AdmissionId, fence.StartRequestId, fence.ContinuationRequestId) ||
            ExecutionIterationBudgetRules.AgentProfileIdentity(agent) != budget.Environment.AgentProfileIdentity) throw Invalid();
        string requestId = current.Start!.Plan.AdmissionId == fence.AdmissionId ? current.Start.RequestId :
            current.Continuations.Single(c => c.Plan.AdmissionId == fence.AdmissionId).RequestId;
        await VerifyOperationAsync(current, requestId, cancellationToken);
        AgentExecutionSnapshot latest = await executions.GetAsync(scope, fence.AgentExecutionId, cancellationToken) ?? throw Invalid();
        RequireSnapshot(latest);
        if (!CanonicalSnapshot(current).SequenceEqual(CanonicalSnapshot(latest))) throw Invalid();
    }

    // This only verifies immutable local configuration. It grants no execution or terminalization permission.
    // Prepared outcome recovery deliberately uses its dedicated Host gate, never the generic pending gate.
    internal void RequireVerificationConfiguration(AgentExecutionSnapshot current)
    {
        RequireSnapshot(current);
        if (current.IterationBudget is not { Policy.VerificationFeedbackPolicy: not null } budget ||
            current.Start is null || current.StartPayload is null ||
            !AgentExecutionStartCoordinator.PayloadIsValid(current, current.Start)) throw Invalid();
        RequireConfiguration(budget.Policy);
        if (budget.StorageReadiness != readiness || budget.Environment.Runtime != runtimeBinding ||
            budget.Environment.AgentProfileIdentity !=
                ExecutionIterationBudgetRules.AgentProfileIdentity(current.StartPayload.Payload.Agent)) throw Invalid();
    }

    internal async Task VerifyVerificationAsync(AgentExecutionSnapshot current, ExecutionVerificationRequest request,
        CancellationToken cancellationToken)
    {
        RequireVerificationConfiguration(current);
        RequireActive(current);
        if (request != ExecutionVerificationFeedbackRules.CreateRequest(current) ||
            current.Record.Version != request.ExpectedExecutionVersion || current.AcceptedExitReceipt is not { } exit)
            throw Invalid();
        ExecutionIterationBudgetState budget = current.IterationBudget!;
        ExecutionRunBudgetReservation reservation = budget.Reservations.Single(r => r.RunId == exit.RunId);
        bool start = current.Start!.Plan.AdmissionId == exit.AdmissionId;
        ExecutionContinuationRecord? continuation = start ? null :
            current.Continuations.Single(c => c.Plan.AdmissionId == exit.AdmissionId);
        ExecutionContinuationPlan plan = start ? current.Start.Plan : continuation!.Plan;
        AgentRunJobPayload payload = start ? current.StartPayload!.Payload :
            current.ContinuationPayloads.Single(p => p.RequestId == continuation!.RequestId).Payload;
        if (plan.RunId != exit.RunId || plan.ActivationId != exit.ActivationId ||
            !ExecutionIterationBudgetRules.Allows(current, plan.AdmissionId, plan.RunId, plan.ActivationId) ||
            (start ? !AgentExecutionStartCoordinator.PayloadIsValid(current, current.Start) :
                !AgentExecutionContinuationCoordinator.PayloadIsValid(current, continuation!))) throw Invalid();
        // Inspection has its own identity, but it is not a new execution activation.
        GoalContinuityContextRequest context = BuildBoundContext(current, plan, payload, continuation);
        ExecutionContinuationAuthorizationSnapshot observed = await ReadAsync(current, current.Start!.RequestId,
            budget.Policy, budget.PolicyFingerprint, ExecutionBudgetActivationOrigin.VerificationFeedback,
            request.VerificationRequestId, request.VerificationRequestId, context, cancellationToken, request);
        if (Environment(current.StartPayload!.Payload.Agent, observed) != budget.Environment ||
            Control(context, observed) != reservation.RealControl) throw Invalid();
        AgentExecutionSnapshot? latest = await executions.GetAsync(current.Scope, current.Record.AgentExecutionId, cancellationToken);
        if (latest is null || !CanonicalSnapshot(current).SequenceEqual(CanonicalSnapshot(latest))) throw Invalid();
    }

    private static byte[] CanonicalSnapshot(AgentExecutionSnapshot snapshot)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(ExecutionIterationBudgetRules.WithoutAdviceProgress(snapshot)));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
            AgentExecutionContinuationCoordinator.WriteCanonical(writer, document.RootElement);
        return stream.ToArray();
    }

    private void RequireConfiguration(ExecutionIterationBudgetPolicy? policy = null, bool enrollingStart = false)
    {
        if (goals is null || authorization is null || jobs is null || runtimeBinding is null || readiness is null ||
            modelClient is not IModelClientCapabilityProvider capabilities ||
            executions.BudgetStoreDescriptor.Protocol != ExecutionIterationBudgetRules.StoreProtocol ||
            readiness.StorageIdentity != executions.BudgetStoreDescriptor.StorageIdentity ||
            readiness.Kind is not (ExecutionBudgetWriterReadinessKind.HomogeneousWriterSet or ExecutionBudgetWriterReadinessKind.IsolatedNewStore) ||
            !Present(readiness.DeploymentEpoch, readiness.EvidenceRef, runtimeBinding.ModelConfigurationRevision, runtimeBinding.RuntimeIdentity)) throw Invalid();
        ModelClientCapabilities actual = capabilities.Capabilities;
        if (!Present(actual.ProviderName, actual.ModelName) || actual.ProviderName != runtimeBinding.ProviderName ||
            actual.ModelName != runtimeBinding.ModelName ||
            ExecutionIterationBudgetRules.ModelCapabilityIdentity(actual) != runtimeBinding.CapabilityIdentity) throw Invalid();
        if (policy?.VerificationFeedbackPolicy is not null &&
            (!verificationJointAuthorityAvailable || verificationProvider is null || outcomeHost is null ||
                executions is not IAgentExecutionVerificationFeedbackStore feature ||
                feature.VerificationFeedbackStoreDescriptor.StorageIdentity != readiness.StorageIdentity ||
                feature.VerificationFeedbackStoreDescriptor.Protocol != ExecutionVerificationFeedbackRules.StoreProtocol)) throw Invalid();
        // The optional producer is required to enroll a new Start. Existing v3 executions retain
        // their original authority and can verify or recover even when that producer is absent.
        if (policy?.EvaluationAdvicePolicy is { } advice &&
            (policy.VerificationFeedbackPolicy is null || (enrollingStart && !evaluationAdviceConfigured) ||
             !ExecutionEvaluationAdviceRules.ValidatePolicy(advice) ||
             executions is not IExecutionEvaluationAdviceStore adviceStore ||
             adviceStore.EvaluationAdviceStoreDescriptor.StorageIdentity != readiness.StorageIdentity ||
             adviceStore.EvaluationAdviceStoreDescriptor.Protocol != ExecutionIterationBudgetRules.AdviceStoreProtocol)) throw Invalid();
    }

    private async Task<ExecutionContinuationAuthorizationSnapshot> ReadAsync(AgentExecutionSnapshot current,
        string startId, ExecutionIterationBudgetPolicy policy, string policyFingerprint,
        ExecutionBudgetActivationOrigin origin, string requestId, string fingerprint,
        GoalContinuityContextRequest context, CancellationToken cancellationToken,
        ExecutionVerificationRequest? verificationInspection = null)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        ExecutionVerificationAuthorizationBinding? verificationBinding = policy.VerificationFeedbackPolicy is { } verificationPolicy
            ? new(ExecutionVerificationFeedbackRules.PolicyIdentity(verificationPolicy),
                ExecutionVerificationFeedbackRules.ControlChainIdentity(context.ControlSources)) : null;
        ExecutionContinuationAuthorizationSnapshot? observed = await authorization!.GetAuthorizationAsync(new(
            current.Scope, current.Record.AgentExecutionId, startId, policy, policyFingerprint, origin,
            requestId, fingerprint, context)
            { VerificationFeedbackBinding = verificationBinding, VerificationInspection = verificationInspection }, timeout.Token).WaitAsync(timeout.Token);
        if (observed is null || observed.Scope != current.Scope || observed.AgentExecutionId != current.Record.AgentExecutionId ||
            observed.StartRequestId != startId || observed.AuthorizationSourceRef != policy.AuthorizationSourceRef ||
            observed.AuthorizationRevision != policy.AuthorizationRevision || observed.PolicyFingerprint != policyFingerprint ||
            !Enum.IsDefined(observed.Disposition) ||
            observed.ModelConfigurationRevision != runtimeBinding!.ModelConfigurationRevision ||
            observed.RuntimeIdentity != runtimeBinding.RuntimeIdentity || observed.VerificationFeedbackBinding != verificationBinding ||
            !Present(observed.GoalSourceId, observed.GoalRevision, observed.ControlSourceId, observed.ControlRevision,
                observed.BasePermissionPolicyRevision, observed.EnvironmentRevision)) throw Invalid();
        RequireConfiguration(policy); // A Host read is an asynchronous boundary; recheck the actual adapter afterwards.
        if (observed.Disposition != ExecutionContinuationAuthorizationDisposition.Allowed)
            throw new ExecutionBudgetAuthorizationException(observed.Disposition);
        return observed;
    }

    private ExecutionBudgetEnvironmentBinding Environment(AgentProfile agent, ExecutionContinuationAuthorizationSnapshot source) =>
        new(ExecutionIterationBudgetRules.AgentProfileIdentity(agent), runtimeBinding!, source.GoalSourceId,
            source.GoalRevision, source.BasePermissionPolicyRevision, source.EnvironmentRevision);

    private static ExecutionBudgetRealControlBinding Control(GoalContinuityContextRequest context,
        ExecutionContinuationAuthorizationSnapshot source)
    {
        GoalContinuityControlSource control = context.ControlSources[^1];
        return new(control.RequestId, control.RunId, source.ControlSourceId, source.ControlRevision,
            ExecutionVerificationFeedbackRules.ControlChainIdentity(context.ControlSources));
    }

    private static System.Text.Json.Nodes.JsonNode ControlMessage(MultimodalMessage message)
    {
        System.Text.Json.Nodes.JsonNode node = JsonSerializer.SerializeToNode(message)!;
        node["Parts"] = JsonSerializer.SerializeToNode(message.Parts.Select(p => JsonSerializer.SerializeToElement(p, p.GetType())));
        return node;
    }

    private static byte[] CanonicalReceipt(RunExitReceipt receipt)
    {
        // Reopened stores deserialize the accepted receipt and history entry separately.
        // Their nested authority lists must compare by persisted content, never CLR reference.
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(receipt));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
            AgentExecutionContinuationCoordinator.WriteCanonical(writer, document.RootElement);
        return stream.ToArray();
    }

    private static GoalContinuityContextRequest BuildBoundContext(AgentExecutionSnapshot current,
        ExecutionContinuationPlan plan, AgentRunJobPayload payload, ExecutionContinuationRecord? continuation)
    {
        string requestId = continuation?.RequestId ?? current.Start!.RequestId;
        GoalContinuityContextRequest context = continuation is null ? new(current.Scope, current.Record.AgentExecutionId,
            current.Record.PrimaryThreadId, plan.RunId, current.Record.GoalAnchorRef, current.Start!.RequestId,
            requestId, ExecutionActivationKind.Run, payload.RunRequest!.UserMessage, payload.RunRequest.UserMessage,
            [new(requestId, plan.RunId, payload.RunRequest.UserMessage)]) :
            BuildContext(current, requestId, plan, continuation.Intent, continuation.PredecessorExitReceiptId,
                payload.RunRequest?.UserMessage ?? payload.ApprovalResumeRequest?.UserMessage,
                payload.ExternalInputResumeRequest?.Submission);
        return context with
        {
            BudgetSegment = ExecutionIterationBudgetRules.CreateSegmentProof(current, plan.AdmissionId),
            VerificationFeedback = ExecutionVerificationFeedbackRules.CreateVerificationFeedbackProof(current, plan.AdmissionId)
        };
    }

    private static GoalContinuityContextRequest BuildContext(AgentExecutionSnapshot current, string requestId,
        ExecutionContinuationPlan plan, ExecutionContinuationIntent intent, string predecessorId, MultimodalMessage? userMessage,
        ManagedExternalInputSubmission? externalInput = null)
    {
        ExecutionStartRecord start = current.Start ?? throw Invalid();
        AgentRunRequest original = current.StartPayload!.Payload.RunRequest!;
        List<GoalContinuityControlSource> controls = [];
        RunExitReceipt predecessor = current.ExitReceipts.Single(e => e.ExitReceiptId == predecessorId);
        string admission = predecessor.AdmissionId;
        string predecessorRun = predecessor.RunId, predecessorActivation = predecessor.ActivationId;
        HashSet<string> seen = new(StringComparer.Ordinal);
        while (admission != start.Plan.AdmissionId)
        {
            if (!seen.Add(admission) || seen.Count > 256) throw Invalid();
            ExecutionContinuationRecord operation = current.Continuations.Single(c => c.Plan.AdmissionId == admission);
            if (operation.Plan.RunId != predecessorRun || operation.Plan.ActivationId != predecessorActivation ||
                !AgentExecutionContinuationCoordinator.PayloadIsValid(current, operation)) throw Invalid();
            if (operation.Intent == ExecutionContinuationIntent.NormalResume)
                controls.Add(new(operation.RequestId, operation.Plan.RunId,
                    current.ContinuationPayloads.Single(p => p.RequestId == operation.RequestId).Payload.RunRequest!.UserMessage));
            RunExitReceipt prior = current.ExitReceipts.Single(e => e.ExitReceiptId == operation.PredecessorExitReceiptId);
            admission = prior.AdmissionId; predecessorRun = prior.RunId; predecessorActivation = prior.ActivationId;
        }
        if (predecessorRun != start.Plan.RunId || predecessorActivation != start.Plan.ActivationId ||
            !AgentExecutionStartCoordinator.PayloadIsValid(current, start)) throw Invalid();
        controls.Add(new(start.RequestId, start.Plan.RunId, original.UserMessage));
        controls.Reverse();
        if (intent == ExecutionContinuationIntent.NormalResume)
            controls.Add(new(requestId, plan.RunId, userMessage ?? throw Invalid()));
        return new(current.Scope, current.Record.AgentExecutionId, current.Record.PrimaryThreadId,
            plan.RunId, current.Record.GoalAnchorRef, start.RequestId, requestId,
            intent switch
            {
                ExecutionContinuationIntent.ApprovalContinuation => ExecutionActivationKind.ApprovalResume,
                ExecutionContinuationIntent.ExternalInputContinuation => ExecutionActivationKind.ExternalInputResume,
                _ => ExecutionActivationKind.Run
            },
            original.UserMessage, intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback
                ? null : externalInput is null ? userMessage : ManagedExternalInputRules.CreateUserMessage(externalInput, requestId), controls)
        {
            ExternalInput = externalInput is null ? null : ManagedExternalInputContext.Create(
                current, requestId, plan, externalInput)
        };
    }

    /// <summary>Reads actual authority-backed progress before a new verified reservation. Empty means
    /// no new observation; malformed, incomplete or unknown authority remains an error.</summary>
    internal Task<IReadOnlyList<string>> ReadVerificationContinuationObservationsAsync(
        AgentExecutionSnapshot current, CancellationToken cancellationToken)
    {
        RequireSnapshot(current);
        if (current.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification?.Schema !=
                ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema ||
            current.AcceptedExitReceipt is not { Classification: ExecutionExitClassification.Returned } exit ||
            exit.CheckpointBinding?.VerificationBoundary != ExecutionVerificationBoundaryKind.BudgetExhausted)
            throw Invalid();
        return ReadObservationsAsync(current, exit.RunId, cancellationToken, requireNovelty: false);
    }

    private async Task<IReadOnlyList<string>> ReadObservationsAsync(AgentExecutionSnapshot snapshot,
        string runId, CancellationToken cancellationToken, bool requireNovelty = true)
    {
        IReadOnlyList<ToolExecutionState> states = await tools.QueryToolExecutionStatesAsync(new(
            snapshot.Scope.SessionId, snapshot.Record.PrimaryThreadId, snapshot.Scope.AgentId, Take: 1000), cancellationToken);
        if (states.Count >= 1000 || states.Select(s => s.ExecutionId).Distinct(StringComparer.Ordinal).Count() != states.Count ||
            states.Any(s => s.Preparation.SessionId != snapshot.Scope.SessionId || s.Preparation.AgentId != snapshot.Scope.AgentId ||
                s.Preparation.ThreadId != snapshot.Record.PrimaryThreadId ||
                !snapshot.References.RunIds.Contains(s.Preparation.RunId, StringComparer.Ordinal) ||
                !snapshot.References.ToolExecutionIds.Contains(s.ExecutionId, StringComparer.Ordinal))) throw Invalid();
        IReadOnlyList<string> observations = ExecutionBudgetObservation.Fingerprints(states, runId);
        HashSet<string> seen = snapshot.IterationBudget!.Reservations.SelectMany(r => r.PredecessorObservationFingerprints)
            .ToHashSet(StringComparer.Ordinal);
        // Manual segments also spend the finite allowance. Their observations must participate
        // even though their reservations never contain an automatic predecessor observation set.
        foreach (ExecutionRunBudgetReservation prior in snapshot.IterationBudget.Reservations.Where(r => r.RunId != runId))
            seen.UnionWith(ExecutionBudgetObservation.Fingerprints(states, prior.RunId));
        if (!observations.Any(value => !seen.Contains(value)))
        {
            if (requireNovelty) throw Invalid();
            return [];
        }
        return observations;
    }

    private static void RequireSnapshot(AgentExecutionSnapshot snapshot)
    {
        if (!ExecutionIterationBudgetRules.ValidateSnapshot(snapshot)) throw Invalid();
    }

    private static void RequireActive(AgentExecutionSnapshot snapshot, bool externalInput = false)
    {
        if (AgentExecutionStoreRules.IsTerminal(snapshot.Record.LifecycleState) ||
            snapshot.Record.LifecycleState is AgentExecutionLifecycleState.Paused or AgentExecutionLifecycleState.NeedsReconciliation ||
            snapshot.Record.LifecycleState == AgentExecutionLifecycleState.WaitingForHumanInput && !externalInput) throw Invalid();
    }

    private static ExecutionBudgetActivationOrigin Origin(ExecutionContinuationIntent intent) => intent switch
    {
        ExecutionContinuationIntent.NormalResume => ExecutionBudgetActivationOrigin.ExplicitNormalResume,
        ExecutionContinuationIntent.ApprovalContinuation => ExecutionBudgetActivationOrigin.ApprovalContinuation,
        ExecutionContinuationIntent.BudgetSegment => ExecutionBudgetActivationOrigin.BudgetSegment,
        ExecutionContinuationIntent.VerificationFeedback => ExecutionBudgetActivationOrigin.VerificationFeedback,
        ExecutionContinuationIntent.ExternalInputContinuation => ExecutionBudgetActivationOrigin.ExternalInputContinuation,
        _ => throw Invalid()
    };

    private static bool Present(params string[] values) => values.All(v => !string.IsNullOrWhiteSpace(v) && v.Length <= 4096);
    private static InvalidOperationException Invalid() => new("Execution budget authorization is unavailable or changed.");
}
