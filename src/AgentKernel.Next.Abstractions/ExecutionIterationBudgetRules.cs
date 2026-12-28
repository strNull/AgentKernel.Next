using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Pure aggregate rules. All allocation is committed by the existing Start/continuation CAS.</summary>
public static class ExecutionIterationBudgetRules
{
    public const string StateSchema = "execution-iteration-budget-v1";
    public const string StartSchema = "agent-execution-start-budget-v1";
    public const string ContinuationSchema = "agent-execution-continuation-budget-v1";
    public const string StoreProtocol = "execution-iteration-budget-store-v1";
    public const string AdviceStateSchema = "execution-iteration-budget-advice-v3";
    public const string AdviceStartSchema = "agent-execution-start-budget-advice-v3";
    public const string AdviceContinuationSchema = "agent-execution-continuation-budget-advice-v3";
    public const string AdviceStoreProtocol = "execution-evaluation-advice-store-v1";

    public static string PolicyFingerprint(AgentExecutionScope scope, string executionId, string startRequestId,
        ExecutionIterationBudgetPolicy policy)
    {
        if (policy.EvaluationAdvicePolicy is { } advice)
            return Hash("execution-budget-policy-v3", scope.SessionId, scope.AgentId, executionId, startRequestId,
                policy.MaxTotalIterationSlots.ToString(CultureInfo.InvariantCulture), policy.AuthorizationSourceRef,
                policy.AuthorizationRevision, policy.VerificationFeedbackPolicy is { } feedback
                    ? ExecutionVerificationFeedbackRules.PolicyIdentity(feedback) : "",
                ExecutionEvaluationAdviceRules.PolicyIdentity(advice));
        return policy.VerificationFeedbackPolicy is { } verification
        ? Hash("execution-budget-policy-v2", scope.SessionId, scope.AgentId, executionId, startRequestId,
            policy.MaxTotalIterationSlots.ToString(CultureInfo.InvariantCulture), policy.AuthorizationSourceRef,
            policy.AuthorizationRevision, ExecutionVerificationFeedbackRules.PolicyIdentity(verification))
        : Hash("execution-budget-policy-v1", scope.SessionId,
            scope.AgentId, executionId, startRequestId, policy.MaxTotalIterationSlots.ToString(CultureInfo.InvariantCulture),
            policy.AuthorizationSourceRef, policy.AuthorizationRevision);
    }

    public static string GetStartSchema(ExecutionIterationBudgetPolicy policy) => policy.EvaluationAdvicePolicy is not null
        ? AdviceStartSchema : policy.VerificationFeedbackPolicy is null ? StartSchema : ExecutionVerificationFeedbackRules.StartSchema;
    public static string GetContinuationSchema(ExecutionIterationBudgetPolicy policy) => policy.EvaluationAdvicePolicy is not null
        ? AdviceContinuationSchema : policy.VerificationFeedbackPolicy is null ? ContinuationSchema : ExecutionVerificationFeedbackRules.ContinuationSchema;
    public static string GetStateSchema(ExecutionIterationBudgetPolicy policy) => policy.EvaluationAdvicePolicy is not null
        ? AdviceStateSchema : policy.VerificationFeedbackPolicy is null ? StateSchema : ExecutionVerificationFeedbackRules.StateSchema;

    public static string CreateSegmentRequestId(AgentExecutionScope scope, string executionId,
        string policyFingerprint, string predecessorExitReceiptId) => "budget-segment:v1:" +
        Hash("execution-budget-segment-v1", scope.SessionId, scope.AgentId, executionId, policyFingerprint, predecessorExitReceiptId);

    public static string AgentProfileIdentity(AgentProfile agent) => Hash("execution-budget-profile-v1", CanonicalJson(agent));

    /// <summary>Actual configured capability identity; endpoint/config revisions remain separate Host facts.</summary>
    public static string ModelCapabilityIdentity(ModelClientCapabilities capabilities) =>
        Hash("execution-budget-model-capability-v1", CanonicalJson(capabilities));

    private static string CanonicalJson<T>(T value)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream)) WriteCanonical(writer, document.RootElement);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (JsonElement item in value.EnumerateArray()) WriteCanonical(writer, item);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }

    private static string Hash(params string[] fields)
    {
        StringBuilder material = new();
        foreach (string field in fields)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(field);
            material.Append(bytes.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString()))).ToLowerInvariant();
    }

    // The lifetime advice allocation is never returned to the pool, including after an unknown dispatch.
    internal static int AdviceAllocation(ExecutionIterationBudgetPolicy policy) => policy.EvaluationAdvicePolicy is null ? 0 : 1;
    public static int ReservedIterationSlots(ExecutionIterationBudgetState state) =>
        checked(state.Reservations.Sum(r => r.AllocatedIterationSlots) + AdviceAllocation(state.Policy));

    private static bool ValidAdviceEnrollment(ExecutionIterationBudgetState state)
    {
        if (state.Policy.EvaluationAdvicePolicy is not { } policy)
            return state.EvaluationAdviceSlot is null;
        return state.Policy.VerificationFeedbackPolicy is not null &&
            ExecutionEvaluationAdviceRules.ValidatePolicy(policy) &&
            state.EvaluationAdviceSlot is { } slot && ExecutionEvaluationAdviceRules.ValidateSlot(slot, policy);
    }

    /// <summary>Normalizes only child progress for comparisons of otherwise validated parent authority.</summary>
    internal static AgentExecutionSnapshot WithoutAdviceProgress(AgentExecutionSnapshot snapshot)
    {
        if (!ValidateSnapshot(snapshot)) throw new ArgumentException("Invalid execution budget snapshot.");
        return snapshot.IterationBudget?.Policy.EvaluationAdvicePolicy is null ? snapshot : snapshot with
        {
            IterationBudget = snapshot.IterationBudget with { EvaluationAdviceSlot = ExecutionEvaluationAdviceRecord.Unused }
        };
    }

    public static bool ValidateState(ExecutionIterationBudgetState? state)
    {
        if (state is null || state.Policy is null || state.Schema != GetStateSchema(state.Policy) ||
            (state.Policy.VerificationFeedbackPolicy is { } verification && !ExecutionVerificationFeedbackRules.ValidatePolicy(verification)) ||
            !ValidAdviceEnrollment(state) ||
            state.RunIterationLimit <= 0 || state.Policy.MaxTotalIterationSlots < (long)state.RunIterationLimit + AdviceAllocation(state.Policy) ||
            !Present(state.Policy.AuthorizationSourceRef, state.Policy.AuthorizationRevision, state.PolicyFingerprint) ||
            !ValidEnvironment(state.Environment) || !ValidReadiness(state.StorageReadiness) ||
            state.Reservations is null || state.Reservations.Count == 0 ||
            state.Reservations.Count > state.Policy.MaxTotalIterationSlots / state.RunIterationLimit) return false;
        HashSet<string> requests = new(StringComparer.Ordinal), runs = new(StringComparer.Ordinal),
            admissions = new(StringComparer.Ordinal), activations = new(StringComparer.Ordinal);
        long allocated = AdviceAllocation(state.Policy);
        long previousVersion = 0;
        foreach (ExecutionRunBudgetReservation reservation in state.Reservations)
        {
            if (reservation is null || !Present(reservation.ReservationId, reservation.RunId, reservation.AdmissionId,
                    reservation.ActivationId, reservation.SourceRequestId) ||
                reservation.ReservationId != reservation.SourceRequestId || !requests.Add(reservation.SourceRequestId) ||
                !runs.Add(reservation.RunId) || !admissions.Add(reservation.AdmissionId) || !activations.Add(reservation.ActivationId) ||
                reservation.AllocatedIterationSlots != state.RunIterationLimit || reservation.BoundExecutionVersion <= previousVersion ||
                !Enum.IsDefined(reservation.SourceKind) || reservation.SourceKind is ExecutionBudgetActivationOrigin.ApprovalContinuation or ExecutionBudgetActivationOrigin.ExternalInputContinuation ||
                (reservation.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback && state.Policy.VerificationFeedbackPolicy is null) ||
                !ValidControl(reservation.RealControl) || !ValidObservations(reservation.PredecessorObservationFingerprints)) return false;
            bool initial = previousVersion == 0;
            if (initial != (reservation.SourceKind == ExecutionBudgetActivationOrigin.InitialStart) ||
                (initial ? reservation.PredecessorExitReceiptId is not null : string.IsNullOrWhiteSpace(reservation.PredecessorExitReceiptId)) ||
                (reservation.SourceKind != ExecutionBudgetActivationOrigin.BudgetSegment &&
                    !(reservation.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback && UsesVerifiedBudgetContinuation(state)) &&
                    reservation.PredecessorObservationFingerprints.Count != 0) ||
                (reservation.SourceKind is not (ExecutionBudgetActivationOrigin.BudgetSegment or ExecutionBudgetActivationOrigin.VerificationFeedback) &&
                    (reservation.RealControl.SourceRequestId != reservation.SourceRequestId || reservation.RealControl.SourceRunId != reservation.RunId)) ||
                (reservation.SourceKind == ExecutionBudgetActivationOrigin.BudgetSegment && reservation.PredecessorObservationFingerprints.Count == 0)) return false;
            allocated += reservation.AllocatedIterationSlots;
            previousVersion = reservation.BoundExecutionVersion;
        }
        return allocated <= state.Policy.MaxTotalIterationSlots;
    }

    /// <summary>Malformed enrolled state must not fall back to legacy/unlimited behavior.</summary>
    public static bool ValidateSnapshot(AgentExecutionSnapshot snapshot)
    {
        if (snapshot.Continuations is null || snapshot.ContinuationPayloads is null || snapshot.ExitReceipts is null ||
            !ManagedExternalInputRules.ValidateState(snapshot) || !ExecutionStageHandoffRules.ValidateEnrollment(snapshot) ||
            !GoalContinuityObservationProjectionRules.ValidateEnrollment(snapshot)) return false;
        if (snapshot.IterationBudget is not { } state)
            return !IsBudgetSchema(snapshot.Start?.Schema) && snapshot.StartPayload?.Payload.RunRequest?.Options?.ExecutionIterationBudget is null &&
                snapshot.StartPayload?.Payload.VerificationFeedbackRef is null && snapshot.StartPayload?.Payload.RunRequest?.Options?.VerificationFeedbackRef is null &&
                !snapshot.Continuations.Any(c => IsBudgetSchema(c.Schema) || c.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback || c.VerificationFeedback is not null) &&
                !snapshot.ContinuationPayloads.Any(p => p.Payload.RunRequest?.Options?.ExecutionIterationBudget is not null || p.Payload.VerificationFeedbackRef is not null || p.Payload.RunRequest?.Options?.VerificationFeedbackRef is not null || p.Payload.ApprovalResumeRequest?.VerificationFeedbackRef is not null || p.Payload.ApprovalResumeRequest?.VerificationFeedbackPolicy is not null || p.Payload.ExternalInputResumeRequest?.VerificationFeedbackRef is not null || p.Payload.ExternalInputResumeRequest?.VerificationFeedbackPolicy is not null);
        if (!ValidateState(state) || snapshot.Start is not { } start || start.Schema != GoalContinuityObservationProjectionRules.StartSchema(ExecutionStageHandoffRules.StartSchema(
                ManagedExternalInputRules.StartSchema(GetStartSchema(state.Policy), snapshot.ManagedExternalInputs?.Policy),
                ExecutionStageHandoffRules.GetPolicy(snapshot)), GoalContinuityObservationProjectionRules.GetPolicy(snapshot)) ||
            start.Scope != snapshot.Scope || start.AgentExecutionId != snapshot.Record.AgentExecutionId ||
            snapshot.StartPayload is not { } startPayload || startPayload.RequestId != start.RequestId ||
            startPayload.Payload.RunRequest?.Options is not { GoalContinuity: not null } startOptions ||
            startOptions.ExecutionIterationBudget != state.Policy ||
            startPayload.Payload.Agent.ExecutionPolicy.MaxToolIterations != state.RunIterationLimit ||
            AgentProfileIdentity(startPayload.Payload.Agent) != state.Environment.AgentProfileIdentity ||
            state.PolicyFingerprint != PolicyFingerprint(snapshot.Scope, snapshot.Record.AgentExecutionId, start.RequestId, state.Policy) ||
            state.Reservations.Count != 1 + snapshot.Continuations.Count(c => !IsSameRunContinuation(c.Intent)) ||
            snapshot.ContinuationPayloads.Count != snapshot.Continuations.Count ||
            snapshot.Continuations.Select(c => c.RequestId).Append(start.RequestId).Distinct(StringComparer.Ordinal).Count() != snapshot.Continuations.Count + 1 ||
            snapshot.Continuations.Select(c => c.Plan.AdmissionId).Append(start.Plan.AdmissionId).Distinct(StringComparer.Ordinal).Count() != snapshot.Continuations.Count + 1 ||
            snapshot.Continuations.Select(c => c.Plan.ActivationId).Append(start.Plan.ActivationId).Distinct(StringComparer.Ordinal).Count() != snapshot.Continuations.Count + 1 ||
            snapshot.Continuations.Select(c => c.PredecessorExitReceiptId).Distinct(StringComparer.Ordinal).Count() != snapshot.Continuations.Count ||
            !FeedbackPayloadMatches(startPayload.Payload, null, state.Policy.VerificationFeedbackPolicy) ||
            !PayloadMatches(snapshot, startPayload.Payload, start.RequestId, start.Plan, ExecutionActivationKind.Run)) return false;

        if (state.EvaluationAdviceSlot?.Context is { } adviceContext)
        {
            ExecutionVerificationRequest adviceRequest = adviceContext.Request;
            if (adviceContext.Policy != state.Policy.EvaluationAdvicePolicy ||
                adviceContext.Runtime != state.Environment.Runtime ||
                adviceRequest.Scope != snapshot.Scope || adviceRequest.AgentExecutionId != snapshot.Record.AgentExecutionId ||
                adviceRequest.StartRequestId != start.RequestId || adviceRequest.PolicyFingerprint != state.PolicyFingerprint ||
                adviceRequest.Policy != state.Policy.VerificationFeedbackPolicy ||
                adviceRequest.ExpectedExecutionVersion > snapshot.Record.Version ||
                !snapshot.ExitReceipts.Any(exit => exit.ExitReceiptId == adviceRequest.AcceptedExitReceiptId &&
                    exit.CommittedExecutionVersion == adviceRequest.ExpectedExecutionVersion &&
                    exit.RunId == adviceRequest.RunId && exit.AdmissionId == adviceRequest.AdmissionId &&
                    exit.ActivationId == adviceRequest.ActivationId))
                return false;
        }

        ExecutionRunBudgetReservation first = state.Reservations[0];
        if (!Matches(first, start.RequestId, start.Plan, start.BoundExecutionVersion) || start.ExpectedExecutionVersion != 1 || first.BoundExecutionVersion != 2)
            return false;
        foreach (ExecutionContinuationRecord continuation in snapshot.Continuations)
        {
            if (continuation.Schema != GoalContinuityObservationProjectionRules.ContinuationSchema(ExecutionStageHandoffRules.ContinuationSchema(
                    ManagedExternalInputRules.ContinuationSchema(GetContinuationSchema(state.Policy), snapshot.ManagedExternalInputs?.Policy),
                    ExecutionStageHandoffRules.GetPolicy(snapshot)), GoalContinuityObservationProjectionRules.GetPolicy(snapshot)) || !Enum.IsDefined(continuation.Intent) ||
                continuation.Scope != snapshot.Scope || continuation.AgentExecutionId != snapshot.Record.AgentExecutionId ||
                continuation.BoundExecutionVersion != continuation.ExpectedExecutionVersion + 1 ||
                continuation.BoundExecutionVersion > snapshot.Record.Version ||
                !Present(continuation.RequestId, continuation.Fingerprint, continuation.PredecessorExitReceiptId, continuation.Plan.ActivationPayloadIdentity)) return false;
            ExecutionContinuationPayload[] payloads = snapshot.ContinuationPayloads.Where(p => p.RequestId == continuation.RequestId).ToArray();
            if (payloads.Length != 1 || AgentProfileIdentity(payloads[0].Payload.Agent) != state.Environment.AgentProfileIdentity ||
                payloads[0].Payload.Agent.ExecutionPolicy.MaxToolIterations != state.RunIterationLimit ||
                payloads[0].Payload.RunRequest?.Options?.ExecutionIterationBudget is { } supplied && supplied != state.Policy ||
                !PayloadMatches(snapshot, payloads[0].Payload, continuation.RequestId, continuation.Plan,
                    ActivationKind(continuation.Intent))) return false;
            RunExitReceipt[] exits = snapshot.ExitReceipts.Where(e => e.ExitReceiptId == continuation.PredecessorExitReceiptId).ToArray();
            if (exits.Length != 1 || exits[0].CommittedExecutionVersion >= continuation.BoundExecutionVersion) return false;
            ExecutionRunBudgetReservation? predecessor = state.Reservations.SingleOrDefault(r => r.RunId == exits[0].RunId);
            if (predecessor is null || predecessor.BoundExecutionVersion >= continuation.BoundExecutionVersion) return false;
            ExecutionVerificationFeedback? sourceFeedback = continuation.Intent == ExecutionContinuationIntent.VerificationFeedback ? continuation.VerificationFeedback :
                IsSameRunContinuation(continuation.Intent) && predecessor.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback ?
                    snapshot.Continuations.SingleOrDefault(c => c.RequestId == predecessor.SourceRequestId)?.VerificationFeedback : null;
            if (!FeedbackPayloadMatches(payloads[0].Payload, sourceFeedback, state.Policy.VerificationFeedbackPolicy) ||
                (continuation.Intent != ExecutionContinuationIntent.VerificationFeedback && continuation.VerificationFeedback is not null)) return false;
            if (continuation.Intent == ExecutionContinuationIntent.VerificationFeedback &&
                (sourceFeedback is null || sourceFeedback.Conclusion != ExecutionVerificationConclusion.NotSatisfied ||
                 !ExecutionVerificationFeedbackRules.MatchesBoundary(snapshot, sourceFeedback, continuation.ExpectedExecutionVersion, continuation.PredecessorExitReceiptId) ||
                 continuation.RequestId != ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(sourceFeedback.Request) ||
                 !ExecutionVerificationFeedbackRules.HasNovelFeedback(snapshot, sourceFeedback, continuation.BoundExecutionVersion))) return false;
            if (continuation.Intent == ExecutionContinuationIntent.ApprovalContinuation)
            {
                if (continuation.Plan.RunId != predecessor.RunId || exits[0].Classification != ExecutionExitClassification.WaitingForApproval ||
                    payloads[0].Payload.Kind != AgentRunJobKind.ResumeApproval) return false;
                continue;
            }
            if (continuation.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
            {
                if (!ExternalInputBoundaryMatches(snapshot, payloads[0].Payload.ExternalInputResumeRequest?.Submission,
                    exits[0], continuation.Plan.RunId, state.RunIterationLimit)) return false;
                continue;
            }
            ExecutionRunBudgetReservation? reservation = state.Reservations.SingleOrDefault(r => r.SourceRequestId == continuation.RequestId);
            if (reservation is null || !Matches(reservation, continuation.RequestId, continuation.Plan, continuation.BoundExecutionVersion) ||
                reservation.PredecessorExitReceiptId != continuation.PredecessorExitReceiptId ||
                (continuation.Intent == ExecutionContinuationIntent.VerificationFeedback && reservation.RealControl != predecessor.RealControl) || payloads[0].Payload.Kind != AgentRunJobKind.Run ||
                exits[0].Classification != ExecutionExitClassification.Returned ||
                reservation.SourceKind != (continuation.Intent == ExecutionContinuationIntent.BudgetSegment ?
                    ExecutionBudgetActivationOrigin.BudgetSegment : continuation.Intent == ExecutionContinuationIntent.VerificationFeedback ?
                    ExecutionBudgetActivationOrigin.VerificationFeedback : ExecutionBudgetActivationOrigin.ExplicitNormalResume)) return false;
            if (continuation.Intent == ExecutionContinuationIntent.BudgetSegment &&
                (continuation.RequestId != CreateSegmentRequestId(snapshot.Scope, snapshot.Record.AgentExecutionId, state.PolicyFingerprint, continuation.PredecessorExitReceiptId) ||
                 reservation.RealControl != predecessor.RealControl || !HasNovelObservation(state, reservation.PredecessorObservationFingerprints, reservation.BoundExecutionVersion))) return false;
            if (!AllowsVerificationBoundary(state, exits[0], continuation.Intent, sourceFeedback,
                    reservation.PredecessorObservationFingerprints, reservation.BoundExecutionVersion)) return false;
        }
        return first.BoundExecutionVersion <= snapshot.Record.Version;
    }

    public static bool TryBindStart(AgentExecutionSnapshot current, ExecutionStartBindRequest request,
        long boundVersion, out ExecutionIterationBudgetState? state)
    {
        state = null;
        if (!ExecutionStageHandoffRules.ValidateRunOptions(request.Payload.RunRequest?.Options) ||
            !GoalContinuityObservationProjectionRules.ValidateRunOptions(request.Payload.RunRequest?.Options)) return false;
        ExecutionIterationBudgetPolicy? policy = request.Payload.RunRequest?.Options?.ExecutionIterationBudget;
        if (policy is null) return request.BudgetBinding is null && !IsBudgetSchema(request.Schema) &&
            !ExecutionStageHandoffRules.IsStageSchema(request.Schema) && !GoalContinuityObservationProjectionRules.IsProjectionSchema(request.Schema) && current.IterationBudget is null &&
            FeedbackPayloadMatches(request.Payload, null, null);
        ExecutionBudgetBinding? binding = request.BudgetBinding;
        int limit = request.Payload.Agent.ExecutionPolicy.MaxToolIterations;
        if (request.Schema != GoalContinuityObservationProjectionRules.StartSchema(ExecutionStageHandoffRules.StartSchema(
                ManagedExternalInputRules.StartSchema(GetStartSchema(policy), request.Payload.RunRequest?.Options?.ManagedExternalInput),
                request.Payload.RunRequest?.Options?.StageHandoff), request.Payload.RunRequest?.Options?.GoalContinuity?.ObservationProjection) || request.Payload.RunRequest!.Options!.GoalContinuity is null ||
            request.Payload.Kind != AgentRunJobKind.Run || binding is null || !ValidBinding(binding) ||
            binding.PolicyFingerprint != PolicyFingerprint(request.Scope, request.AgentExecutionId, request.RequestId, policy) ||
            binding.Environment.AgentProfileIdentity != AgentProfileIdentity(request.Payload.Agent) ||
            binding.RealControl.SourceRequestId != request.RequestId || binding.RealControl.SourceRunId != request.Plan.RunId ||
            binding.PredecessorObservationFingerprints.Count != 0 ||
            !FeedbackPayloadMatches(request.Payload, null, policy.VerificationFeedbackPolicy) ||
            !PayloadMatches(current, request.Payload, request.RequestId, request.Plan, ExecutionActivationKind.Run)) return false;
        state = new(policy, binding.PolicyFingerprint, limit, binding.Environment, binding.StorageReadiness,
            new[] { Reservation(request.RequestId, request.Plan, ExecutionBudgetActivationOrigin.InitialStart, null, binding, limit, boundVersion) })
        {
            Schema = GetStateSchema(policy),
            EvaluationAdviceSlot = policy.EvaluationAdvicePolicy is null ? null : ExecutionEvaluationAdviceRecord.Unused
        };
        return ValidateState(state);
    }

    public static bool StartRetryMatches(AgentExecutionSnapshot current, ExecutionStartBindRequest request)
    {
        if (!ValidateSnapshot(current)) return false;
        if (current.IterationBudget is not { } state) return request.BudgetBinding is null && request.Payload.RunRequest?.Options?.ExecutionIterationBudget is null;
        return request.BudgetBinding is { } binding && MatchesBinding(state, binding) &&
            binding.RealControl == state.Reservations[0].RealControl && binding.PredecessorObservationFingerprints.Count == 0;
    }

    public static bool TryBindContinuation(AgentExecutionSnapshot current, ExecutionContinuationBindRequest request,
        long boundVersion, out ExecutionIterationBudgetState? updated)
    {
        updated = current.IterationBudget;
        if (!ValidateSnapshot(current)) return false;
        if (request.Payload.RunRequest is { } requestedRun &&
            (requestedRun.Options?.StageHandoff != ExecutionStageHandoffRules.GetPolicy(current) ||
             !ExecutionStageHandoffRules.ValidateRunOptions(requestedRun.Options) ||
             requestedRun.Options?.GoalContinuity?.ObservationProjection != GoalContinuityObservationProjectionRules.GetPolicy(current) ||
             !GoalContinuityObservationProjectionRules.ValidateRunOptions(requestedRun.Options))) return false;
        if (current.IterationBudget is not { } state)
            return request.BudgetBinding is null && !IsBudgetSchema(request.Schema) && !ExecutionStageHandoffRules.IsStageSchema(request.Schema) &&
                !GoalContinuityObservationProjectionRules.IsProjectionSchema(request.Schema) && request.Intent is not (ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback) && request.VerificationFeedback is null && request.Payload.VerificationFeedbackRef is null &&
                request.Payload.RunRequest?.Options?.ExecutionIterationBudget is null && FeedbackPayloadMatches(request.Payload, null, null);
        ExecutionBudgetBinding? binding = request.BudgetBinding;
        if (request.Schema != GoalContinuityObservationProjectionRules.ContinuationSchema(ExecutionStageHandoffRules.ContinuationSchema(
                ManagedExternalInputRules.ContinuationSchema(GetContinuationSchema(state.Policy), current.ManagedExternalInputs?.Policy),
                ExecutionStageHandoffRules.GetPolicy(current)), GoalContinuityObservationProjectionRules.GetPolicy(current)) || binding is null || !MatchesBinding(state, binding) ||
            AgentProfileIdentity(request.Payload.Agent) != state.Environment.AgentProfileIdentity ||
            request.Payload.Agent.ExecutionPolicy.MaxToolIterations != state.RunIterationLimit ||
            request.Payload.RunRequest?.Options?.ExecutionIterationBudget is { } supplied && supplied != state.Policy ||
            !PayloadMatches(current, request.Payload, request.RequestId, request.Plan,
                ActivationKind(request.Intent))) return false;
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        ExecutionRunBudgetReservation? predecessor = state.Reservations.SingleOrDefault(r => r.RunId == exit?.RunId);
        if (exit is null || exit.ExitReceiptId != request.PredecessorExitReceiptId || predecessor is null) return false;
        ExecutionVerificationFeedback? sourceFeedback = request.Intent == ExecutionContinuationIntent.VerificationFeedback ? request.VerificationFeedback :
            IsSameRunContinuation(request.Intent) && predecessor.SourceKind == ExecutionBudgetActivationOrigin.VerificationFeedback ?
                current.Continuations.SingleOrDefault(c => c.RequestId == predecessor.SourceRequestId)?.VerificationFeedback : null;
        if (!FeedbackPayloadMatches(request.Payload, sourceFeedback, state.Policy.VerificationFeedbackPolicy) ||
            (request.Intent != ExecutionContinuationIntent.VerificationFeedback && request.VerificationFeedback is not null)) return false;
        if (request.Intent == ExecutionContinuationIntent.ApprovalContinuation)
            return request.Plan.RunId == predecessor.RunId && binding.RealControl == predecessor.RealControl &&
                binding.PredecessorObservationFingerprints.Count == 0;
        if (request.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
            return ExternalInputBoundaryMatches(current, request.Payload.ExternalInputResumeRequest?.Submission,
                exit, request.Plan.RunId, state.RunIterationLimit) && binding.RealControl == predecessor.RealControl &&
                binding.PredecessorObservationFingerprints.Count == 0;
        // This is evaluated inside the existing continuation aggregate CAS. Direct callers cannot
        // allocate around verification, even when they bypass the driver and Core coordinator.
        if (!AllowsVerificationBoundary(state, exit, request.Intent, sourceFeedback,
                binding.PredecessorObservationFingerprints)) return false;
        if ((long)ReservedIterationSlots(state) + state.RunIterationLimit > state.Policy.MaxTotalIterationSlots) return false;
        if (request.Intent == ExecutionContinuationIntent.BudgetSegment)
        {
            if (request.RequestId != CreateSegmentRequestId(current.Scope, current.Record.AgentExecutionId, state.PolicyFingerprint, request.PredecessorExitReceiptId) ||
                binding.RealControl != predecessor.RealControl || !HasNovelObservation(state, binding.PredecessorObservationFingerprints)) return false;
        }
        else if (request.Intent == ExecutionContinuationIntent.VerificationFeedback)
        {
            if (state.Policy.VerificationFeedbackPolicy is null || sourceFeedback is null ||
                sourceFeedback.Conclusion != ExecutionVerificationConclusion.NotSatisfied ||
                !ExecutionVerificationFeedbackRules.MatchesBoundary(current, sourceFeedback, request.ExpectedExecutionVersion, request.PredecessorExitReceiptId) ||
                request.RequestId != ExecutionVerificationFeedbackRules.CreateFeedbackRequestId(sourceFeedback.Request) ||
                binding.RealControl != predecessor.RealControl ||
                !ExecutionVerificationFeedbackRules.HasNovelFeedback(current, sourceFeedback)) return false;
        }
        else if (request.Intent != ExecutionContinuationIntent.NormalResume || binding.RealControl.SourceRequestId != request.RequestId ||
                 binding.RealControl.SourceRunId != request.Plan.RunId || binding.PredecessorObservationFingerprints.Count != 0) return false;
        updated = state with { Reservations = state.Reservations.Append(Reservation(request.RequestId, request.Plan,
            request.Intent == ExecutionContinuationIntent.BudgetSegment ? ExecutionBudgetActivationOrigin.BudgetSegment :
                request.Intent == ExecutionContinuationIntent.VerificationFeedback ? ExecutionBudgetActivationOrigin.VerificationFeedback : ExecutionBudgetActivationOrigin.ExplicitNormalResume,
            request.PredecessorExitReceiptId, binding, state.RunIterationLimit, boundVersion)).ToArray() };
        return ValidateState(updated);
    }

    public static bool ContinuationRetryMatches(AgentExecutionSnapshot current, ExecutionContinuationBindRequest request,
        ExecutionContinuationRecord existing)
    {
        if (!ValidateSnapshot(current)) return false;
        if (current.IterationBudget is not { } state) return request.BudgetBinding is null && request.Payload.RunRequest?.Options?.ExecutionIterationBudget is null;
        if (request.BudgetBinding is not { } binding || !MatchesBinding(state, binding)) return false;
        ExecutionRunBudgetReservation? reservation = state.Reservations.SingleOrDefault(r => r.RunId == existing.Plan.RunId);
        return reservation is not null && binding.RealControl == reservation.RealControl &&
            (IsSameRunContinuation(existing.Intent) ? binding.PredecessorObservationFingerprints.Count == 0 :
                binding.PredecessorObservationFingerprints.SequenceEqual(reservation.PredecessorObservationFingerprints, StringComparer.Ordinal));
    }

    /// <summary>Budget ownership supplements, never replaces, existing execution and effect gates.</summary>
    public static bool Allows(AgentExecutionSnapshot snapshot, string admissionId, string? runId = null, string? activationId = null)
    {
        if (!ValidateSnapshot(snapshot)) return false;
        if (snapshot.IterationBudget is not { } state) return true;
        ExecutionContinuationPlan? plan = snapshot.Start?.Plan.AdmissionId == admissionId ? snapshot.Start.Plan :
            snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == admissionId)?.Plan;
        if (plan is null || runId is not null && runId != plan.RunId || activationId is not null && activationId != plan.ActivationId) return false;
        ExecutionRunBudgetReservation? reservation = state.Reservations.SingleOrDefault(r => r.RunId == plan.RunId);
        if (reservation is null) return false;
        if (reservation.AdmissionId == admissionId) return reservation.ActivationId == plan.ActivationId;
        ExecutionContinuationRecord? approval = snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == admissionId);
        return approval is not null && IsSameRunContinuation(approval.Intent) &&
            snapshot.ExitReceipts.Any(e => e.ExitReceiptId == approval.PredecessorExitReceiptId && e.RunId == plan.RunId &&
                e.Classification == (approval.Intent == ExecutionContinuationIntent.ApprovalContinuation
                    ? ExecutionExitClassification.WaitingForApproval : ExecutionExitClassification.WaitingForHumanInput));
    }

    public static bool AllowsOwner(AgentExecutionSnapshot snapshot, string admissionId, string? startRequestId, string? continuationRequestId)
    {
        if (snapshot.IterationBudget is null) return ValidateSnapshot(snapshot);
        if (snapshot.Start is { } start && start.Plan.AdmissionId == admissionId)
            return startRequestId == start.RequestId && continuationRequestId is null;
        return startRequestId is null && continuationRequestId is not null &&
            snapshot.Continuations.Any(c => c.Plan.AdmissionId == admissionId && c.RequestId == continuationRequestId);
    }

    public static BudgetSegmentActivationProof? CreateSegmentProof(AgentExecutionSnapshot snapshot, string admissionId)
    {
        if (!Allows(snapshot, admissionId) || snapshot.IterationBudget is not { } state || snapshot.Start is not { } start) return null;
        ExecutionContinuationRecord? owner = snapshot.Continuations.SingleOrDefault(c => c.Plan.AdmissionId == admissionId);
        ExecutionContinuationPlan? plan = owner?.Plan;
        if (plan is null) return null;
        ExecutionRunBudgetReservation? reservation = state.Reservations.SingleOrDefault(r => r.RunId == plan.RunId);
        if (reservation?.SourceKind != ExecutionBudgetActivationOrigin.BudgetSegment) return null;
        return new(snapshot.Scope, snapshot.Record.AgentExecutionId, start.RequestId, state.PolicyFingerprint,
            state.Policy.AuthorizationSourceRef, state.Policy.AuthorizationRevision, reservation.SourceRequestId, reservation.ReservationId,
            state.Reservations.TakeWhile(r => r.ReservationId != reservation.ReservationId).Count() + 1, reservation.RunId,
            reservation.AdmissionId, reservation.ActivationId, plan.AdmissionId, plan.ActivationId,
            reservation.PredecessorExitReceiptId!, reservation.RealControl)
        {
            CurrentFence = snapshot.Admission?.AdmissionId == admissionId && snapshot.Admission.ActivationReceipt is { } activation
                ? AgentExecutionActivationFence.FromReceipt(activation) with { ContinuationRequestId = owner!.RequestId } : null
        };
    }

    private static bool IsBudgetSchema(string? schema) => schema is not null &&
        (schema.StartsWith("agent-execution-start-budget-", StringComparison.Ordinal) ||
         schema.StartsWith("agent-execution-continuation-budget-", StringComparison.Ordinal));

    private static bool FeedbackPayloadMatches(AgentRunJobPayload payload, ExecutionVerificationFeedback? feedback, ExecutionVerificationFeedbackPolicy? policy)
    {
        ExecutionVerificationFeedbackRef? expected = feedback is null ? null : ExecutionVerificationFeedbackRules.CreateFeedbackRef(feedback);
        return (policy is null || payload.Kind != AgentRunJobKind.Run || payload.RunRequest?.Options?.ExecutionIterationBudget?.VerificationFeedbackPolicy == policy) &&
            payload.VerificationFeedbackRef == expected && payload.RunRequest?.Options?.VerificationFeedbackRef == (payload.Kind == AgentRunJobKind.Run ? expected : null) &&
            payload.ApprovalResumeRequest?.VerificationFeedbackRef == (payload.Kind == AgentRunJobKind.ResumeApproval ? expected : null) &&
            payload.ExternalInputResumeRequest?.VerificationFeedbackRef == (payload.Kind == AgentRunJobKind.ResumeExternalInput ? expected : null) &&
            (payload.Kind != AgentRunJobKind.ResumeApproval || payload.ApprovalResumeRequest?.VerificationFeedbackPolicy == policy) &&
            (payload.Kind != AgentRunJobKind.ResumeExternalInput || payload.ExternalInputResumeRequest?.VerificationFeedbackPolicy == policy);
    }

    private static bool PayloadMatches(AgentExecutionSnapshot current, AgentRunJobPayload payload,
        string requestId, ExecutionContinuationPlan plan, ExecutionActivationKind kind)
    {
        if (payload.JobId != requestId || payload.Agent.AgentId != current.Scope.AgentId) return false;
        if (kind == ExecutionActivationKind.Run)
            return payload.Kind == AgentRunJobKind.Run && payload.ApprovalResumeRequest is null && payload.ExternalInputResumeRequest is null && payload.RunRequest is { } run &&
                run.SessionId == current.Scope.SessionId && run.ThreadId == current.Record.PrimaryThreadId &&
                // The durable source may intentionally omit RunId. Delivery reconstructs it from the immutable plan.
                run.Options?.GoalContinuity is not null && (run.Options.RunId is null || run.Options.RunId == plan.RunId) &&
                (current.StartPayload is null || run.Options.GoalContinuity == current.StartPayload.Payload.RunRequest?.Options?.GoalContinuity) &&
                (current.StartPayload is null || run.Options.StageHandoff == ExecutionStageHandoffRules.GetPolicy(current)) &&
                ExecutionStageHandoffRules.ValidateRunOptions(run.Options) &&
                GoalContinuityObservationProjectionRules.ValidateRunOptions(run.Options);
        if (kind == ExecutionActivationKind.ExternalInputResume)
            return payload.Kind == AgentRunJobKind.ResumeExternalInput && payload.RunRequest is null && payload.ApprovalResumeRequest is null &&
                payload.ExternalInputResumeRequest is { } input && input.SessionId == current.Scope.SessionId &&
                input.ThreadId == current.Record.PrimaryThreadId && ManagedExternalInputRules.ValidateSubmission(input.Submission);
        return kind == ExecutionActivationKind.ApprovalResume && payload.Kind == AgentRunJobKind.ResumeApproval && payload.RunRequest is null && payload.ExternalInputResumeRequest is null && payload.ApprovalResumeRequest is { } approval &&
            approval.SessionId == current.Scope.SessionId && approval.ThreadId == current.Record.PrimaryThreadId;
    }

    private static bool IsSameRunContinuation(ExecutionContinuationIntent intent) =>
        intent is ExecutionContinuationIntent.ApprovalContinuation or ExecutionContinuationIntent.ExternalInputContinuation;

    private static ExecutionActivationKind ActivationKind(ExecutionContinuationIntent intent) => intent switch
    {
        ExecutionContinuationIntent.ApprovalContinuation => ExecutionActivationKind.ApprovalResume,
        ExecutionContinuationIntent.ExternalInputContinuation => ExecutionActivationKind.ExternalInputResume,
        _ => ExecutionActivationKind.Run
    };

    internal static bool ExternalInputBoundaryMatches(AgentExecutionSnapshot snapshot,
        ManagedExternalInputSubmission? submission, RunExitReceipt exit, string runId, int iterationLimit)
    {
        if (!ManagedExternalInputRules.ValidateSubmission(submission) || snapshot.ManagedExternalInputs is null ||
            exit.Classification != ExecutionExitClassification.WaitingForHumanInput || exit.RunId != runId ||
            exit.ControlReference is not { Kind: ExecutionControlReferenceKind.ExternalInput } control ||
            control.Id != submission!.RequestId || exit.CheckpointBinding?.CheckpointId != submission.CheckpointId ||
            exit.CheckpointBinding.CanonicalDigest != submission.CheckpointDigest) return false;
        ManagedExternalInputRecord? input = ManagedExternalInputRules.Find(snapshot, submission.RequestId);
        return input is not null && input.Request.RunId == runId && input.SourceAdmissionId == exit.AdmissionId &&
            input.SourceAdmissionGeneration == exit.AdmissionGeneration &&
            input.SourceActivationId == exit.ActivationId && input.Request.Checkpoint.CheckpointId == submission.CheckpointId &&
            input.CheckpointDigest == submission.CheckpointDigest && input.Request.SourceToolCallId == submission.SourceToolCallId &&
            input.Request.Checkpoint.Iteration >= 0 && (long)input.Request.Checkpoint.Iteration + 1 < iterationLimit;
    }

    private static bool UsesVerifiedBudgetContinuation(ExecutionIterationBudgetState state) =>
        state.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification?.Schema ==
            ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema;

    private static bool AllowsVerificationBoundary(ExecutionIterationBudgetState state, RunExitReceipt exit,
        ExecutionContinuationIntent intent, ExecutionVerificationFeedback? feedback,
        IReadOnlyList<string> observations, long beforeVersion = long.MaxValue)
    {
        if (!UsesVerifiedBudgetContinuation(state))
            return intent != ExecutionContinuationIntent.VerificationFeedback || observations.Count == 0;
        // Every exhausted boundary in this policy belongs to verification. Other returned
        // boundaries are not budget exhaustion, so neither kind can authorize a raw segment.
        if (intent == ExecutionContinuationIntent.BudgetSegment) return false;
        if (exit.Classification != ExecutionExitClassification.Returned)
            return intent != ExecutionContinuationIntent.VerificationFeedback || observations.Count == 0;
        // The stamp is part of the canonical checkpoint binding. Missing or unknown values in an
        // opted-in Returned boundary cannot be interpreted as permission for an ordinary successor.
        if (exit.CheckpointBinding?.VerificationBoundary is not { } kind || !Enum.IsDefined(kind)) return false;
        if (kind == ExecutionVerificationBoundaryKind.Other)
            return intent != ExecutionContinuationIntent.VerificationFeedback || observations.Count == 0;
        return kind == ExecutionVerificationBoundaryKind.BudgetExhausted &&
            intent == ExecutionContinuationIntent.VerificationFeedback &&
            feedback?.ContinuationReadiness == ExecutionVerificationContinuationReadiness.SameStageIncompleteCanContinue &&
            HasNovelObservation(state, observations, beforeVersion);
    }

    private static bool HasNovelObservation(ExecutionIterationBudgetState state, IReadOnlyList<string> values, long beforeVersion = long.MaxValue) =>
        values.Count > 0 && values.Any(v => !state.Reservations.Where(r => r.BoundExecutionVersion < beforeVersion)
            .SelectMany(r => r.PredecessorObservationFingerprints).Contains(v, StringComparer.Ordinal));

    private static ExecutionRunBudgetReservation Reservation(string requestId, ExecutionContinuationPlan plan,
        ExecutionBudgetActivationOrigin origin, string? predecessor, ExecutionBudgetBinding binding, int limit, long version) =>
        new(requestId, plan.RunId, plan.AdmissionId, plan.ActivationId, limit, origin, requestId, predecessor, binding.RealControl, version)
        { PredecessorObservationFingerprints = binding.PredecessorObservationFingerprints.ToArray() };

    private static bool Matches(ExecutionRunBudgetReservation reservation, string requestId, ExecutionContinuationPlan plan, long version) =>
        reservation.SourceRequestId == requestId && reservation.RunId == plan.RunId && reservation.AdmissionId == plan.AdmissionId &&
        reservation.ActivationId == plan.ActivationId && reservation.BoundExecutionVersion == version;

    private static bool MatchesBinding(ExecutionIterationBudgetState state, ExecutionBudgetBinding binding) =>
        ValidBinding(binding) && state.PolicyFingerprint == binding.PolicyFingerprint && state.Environment == binding.Environment &&
        state.StorageReadiness == binding.StorageReadiness;

    private static bool ValidBinding(ExecutionBudgetBinding binding) => Present(binding.PolicyFingerprint) &&
        ValidEnvironment(binding.Environment) && ValidControl(binding.RealControl) && ValidReadiness(binding.StorageReadiness) &&
        ValidObservations(binding.PredecessorObservationFingerprints);

    private static bool ValidEnvironment(ExecutionBudgetEnvironmentBinding? environment) => environment?.Runtime is { } runtime &&
        Present(environment.AgentProfileIdentity, environment.GoalSourceId, environment.GoalRevision,
            environment.BasePermissionPolicyRevision, environment.EnvironmentRevision, runtime.ProviderName, runtime.ModelName,
            runtime.CapabilityIdentity, runtime.ModelConfigurationRevision, runtime.RuntimeIdentity);

    private static bool ValidControl(ExecutionBudgetRealControlBinding? control) => control is not null &&
        Present(control.SourceRequestId, control.SourceRunId, control.ControlSourceId, control.ControlRevision, control.ControlChainIdentity);

    private static bool ValidReadiness(ExecutionBudgetStorageReadiness? readiness) => readiness is not null &&
        Present(readiness.StorageIdentity, readiness.DeploymentEpoch, readiness.EvidenceRef) &&
        readiness.Kind is ExecutionBudgetWriterReadinessKind.HomogeneousWriterSet or ExecutionBudgetWriterReadinessKind.IsolatedNewStore;

    private static bool ValidObservations(IReadOnlyList<string>? values) => values is not null &&
        values.All(v => v is { Length: 64 } && v.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) &&
        values.Distinct(StringComparer.Ordinal).Count() == values.Count;

    private static bool Present(params string[] values) => values.All(v => !string.IsNullOrWhiteSpace(v));
}
