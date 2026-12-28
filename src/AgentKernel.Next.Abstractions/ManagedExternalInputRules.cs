using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentKernel.Next.Abstractions;

/// <summary>Pure managed input identity rules. Physical stores must additionally check original
/// checkpoint/history, Job lease and Tool authorities under their shared mutation fences.</summary>
public static class ManagedExternalInputRules
{
    public const string SchemaSuffix = "-external-input-v1";
    public const string ControlToolId = "kernel.request_external_input";
    public const int MaxTextBytes = 65536;

    public static string StartSchema(string baseSchema, ManagedExternalInputPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;
    public static string ContinuationSchema(string baseSchema, ManagedExternalInputPolicy? policy) =>
        policy is null ? baseSchema : baseSchema + SchemaSuffix;
    public static bool ValidatePolicy(ManagedExternalInputPolicy? policy) =>
        policy == ManagedExternalInputPolicy.TextV1;
    /// <summary>The comparison is widened before addition so malformed persisted iterations cannot wrap.</summary>
    public static bool CanContinueIteration(int iteration, int limit) =>
        iteration >= 0 && (long)iteration + 1 < limit;
    public static bool ValidateSubmission(ManagedExternalInputSubmission? input) =>
        input is not null && Present(input.RequestId, input.CheckpointId, input.CheckpointDigest, input.SourceToolCallId) &&
        !string.IsNullOrWhiteSpace(input.Text) && Encoding.UTF8.GetByteCount(input.Text) <= MaxTextBytes;

    public static ManagedExternalInputRecord? Find(AgentExecutionSnapshot current, string requestId)
    {
        ManagedExternalInputRecord[] found = current.ManagedExternalInputs?.Requests
            .Where(r => r?.Request?.RequestId == requestId).Take(2).ToArray() ?? [];
        return found.Length == 1 ? found[0] : null;
    }

    public static bool MatchesInput(ManagedExternalInputRecord record, ManagedExternalInputSubmission input) =>
        ValidateSubmission(input) && record.Request.RequestId == input.RequestId &&
        record.Request.Checkpoint.CheckpointId == input.CheckpointId && record.CheckpointDigest == input.CheckpointDigest &&
        record.Request.SourceToolCallId == input.SourceToolCallId;

    /// <summary>Structural source proof before acceptance. Does not read or authorize external effects.</summary>
    public static bool MatchesPending(AgentExecutionSnapshot current, ManagedExternalInputSubmission input)
    {
        if (!ValidateSubmission(input)) return false;
        ManagedExternalInputRecord? record = Find(current, input.RequestId);
        RunExitReceipt? exit = current.AcceptedExitReceipt;
        return ValidateState(current) && record is { Response: null } && MatchesInput(record, input) &&
            current.Record.LifecycleState == AgentExecutionLifecycleState.WaitingForHumanInput &&
            current.Admission?.Phase == ExecutionAdmissionPhase.Yielded &&
            exit?.Classification == ExecutionExitClassification.WaitingForHumanInput &&
            exit.ControlReference == new ExecutionControlReference(ExecutionControlReferenceKind.ExternalInput, input.RequestId) &&
            exit.CheckpointBinding?.CheckpointId == input.CheckpointId &&
            exit.CheckpointBinding.CanonicalDigest == input.CheckpointDigest &&
            exit.RunId == record.Request.RunId && exit.AdmissionId == record.SourceAdmissionId &&
            exit.AdmissionGeneration == record.SourceAdmissionGeneration && exit.ActivationId == record.SourceActivationId &&
            current.AcceptedHandoffReference is null;
    }

    /// <summary>Managed handoff release requires the exact response and continuation already
    /// jointly bound in this aggregate. A generic control reference alone is not input authority.</summary>
    public static bool CanAcceptHandoff(AgentExecutionSnapshot current, ExecutionHandoffAcceptRequest accept)
    {
        RunExitReceipt? exit = current.Admission?.Boundary?.ExitReceipt;
        if (current.ManagedExternalInputs is null || exit?.Classification != ExecutionExitClassification.WaitingForHumanInput)
            return true;
        if (!ValidateState(current) || accept.ContinuationRequestId is null ||
            accept.ExitReceiptId != exit.ExitReceiptId ||
            accept.AcceptanceReference.Kind != ExecutionControlReferenceKind.ExternalInput ||
            exit.ControlReference != accept.AcceptanceReference) return false;
        ManagedExternalInputRecord? input = Find(current, accept.AcceptanceReference.Id);
        ManagedExternalInputResponse? response = input?.Response;
        if (input is null || response is null || response.ContinuationRequestId != accept.ContinuationRequestId ||
            input.SourceAdmissionId != exit.AdmissionId || input.SourceAdmissionGeneration != exit.AdmissionGeneration ||
            input.SourceActivationId != exit.ActivationId || input.Request.RunId != exit.RunId ||
            input.Request.Checkpoint.CheckpointId != exit.CheckpointBinding?.CheckpointId ||
            input.CheckpointDigest != exit.CheckpointBinding.CanonicalDigest) return false;
        ExecutionContinuationRecord[] owners = current.Continuations
            .Where(r => r.RequestId == response.ContinuationRequestId).Take(2).ToArray();
        return owners.Length == 1 && owners[0].Intent == ExecutionContinuationIntent.ExternalInputContinuation &&
            owners[0].PredecessorExitReceiptId == exit.ExitReceiptId &&
            owners[0].Scope == current.Scope && owners[0].AgentExecutionId == current.Record.AgentExecutionId &&
            owners[0].ExpectedExecutionVersion == exit.CommittedExecutionVersion &&
            owners[0].BoundExecutionVersion == owners[0].ExpectedExecutionVersion + 1 &&
            owners[0].Fingerprint == response.PayloadIdentity && owners[0].Plan.RunId == exit.RunId;
    }

    public static bool ValidateState(AgentExecutionSnapshot current)
    {
        ManagedExternalInputPolicy? enrolled = current.StartPayload?.Payload.RunRequest?.Options?.ManagedExternalInput;
        if (current.ManagedExternalInputs is not { } state) return enrolled is null;
        if (!ValidatePolicy(state.Policy) || state.Policy != enrolled || current.Start is null ||
            state.Requests is null || state.Requests.Count > 1024 ||
            state.Requests.Any(r => r is null || r.Request is null) ||
            state.Requests.Select(r => r.Request.RequestId).Distinct(StringComparer.Ordinal).Count() != state.Requests.Count)
            return false;
        foreach (ManagedExternalInputRecord record in state.Requests)
        {
            ExternalInputRequest request = record.Request;
            if (!ValidRequest(current, request) || !Present(record.RequestIdentity, record.SourceAdmissionId,
                    record.SourceActivationId, record.CheckpointDigest) || record.SourceAdmissionGeneration < 1 ||
                record.RequestIdentity != RequestIdentity(request)) return false;
            bool sourceExists = current.Admission is { } active && active.AdmissionId == record.SourceAdmissionId &&
                active.ExecutionVersion == record.SourceAdmissionGeneration && active.RunId == request.RunId &&
                active.ActivationReceipt?.ActivationId == record.SourceActivationId ||
                current.ExitReceipts.Any(r => r.AdmissionId == record.SourceAdmissionId &&
                    r.AdmissionGeneration == record.SourceAdmissionGeneration && r.ActivationId == record.SourceActivationId &&
                    r.RunId == request.RunId);
            if (!sourceExists) return false;
            if (record.Response is not { } response) continue;
            if (!MatchesInput(record, response.Submission) || !Present(response.ContinuationRequestId, response.PayloadIdentity) ||
                response.ToolResultMessageId != MessageId("tool", response.ContinuationRequestId, request.RequestId) ||
                response.UserMessageId != MessageId("user", response.ContinuationRequestId, request.RequestId)) return false;
            ExecutionContinuationRecord[] operations = current.Continuations
                .Where(r => r.RequestId == response.ContinuationRequestId).Take(2).ToArray();
            ExecutionContinuationPayload[] payloads = current.ContinuationPayloads
                .Where(r => r.RequestId == response.ContinuationRequestId).Take(2).ToArray();
            if (operations.Length != 1 || payloads.Length != 1 ||
                operations[0].Intent != ExecutionContinuationIntent.ExternalInputContinuation ||
                operations[0].Scope != current.Scope || operations[0].AgentExecutionId != current.Record.AgentExecutionId ||
                operations[0].Fingerprint != response.PayloadIdentity ||
                operations[0].Plan.RunId != request.RunId ||
                payloads[0].Payload.ExternalInputResumeRequest?.Submission != response.Submission ||
                payloads[0].Payload.ExternalInputResumeRequest?.SessionId != current.Scope.SessionId ||
                payloads[0].Payload.ExternalInputResumeRequest?.ThreadId != current.Record.PrimaryThreadId ||
                payloads[0].Payload.Kind != AgentRunJobKind.ResumeExternalInput ||
                !SourceAgentMatches(current, record, payloads[0].Payload.Agent)) return false;
        }
        return current.Continuations.Where(r => r.Intent == ExecutionContinuationIntent.ExternalInputContinuation)
            .All(operation => state.Requests.Count(r => r.Response?.ContinuationRequestId == operation.RequestId) == 1);
    }

    public static ManagedExternalInputWriteResult SaveRequest(AgentExecutionSnapshot current, ManagedExternalInputWaitRequest wait)
    {
        if (current.Scope != wait.Scope || current.Record.AgentExecutionId != wait.Fence.AgentExecutionId)
            return new(ManagedExternalInputWriteDisposition.NotFound);
        if (!ValidateState(current) || current.ManagedExternalInputs is not { } state ||
            !ExecutionBoundaryRules.Matches(current, wait.Fence) || current.Admission?.Phase != ExecutionAdmissionPhase.Activated ||
            current.Admission.Boundary?.HandoffIntent is not null || current.Admission.Boundary?.ExitReceipt is not null ||
            !ValidRequest(current, wait.Request) || wait.Request.RunId != wait.Fence.RunId || wait.JobLease is null ||
            !Present(wait.CheckpointDigest))
            return Conflict(current);
        ManagedExternalInputRecord record = new(Clone(wait.Request), RequestIdentity(wait.Request), wait.Fence.AdmissionId,
            wait.Fence.AdmissionGeneration, wait.Fence.ActivationId, wait.CheckpointDigest);
        ManagedExternalInputRecord? prior = Find(current, wait.Request.RequestId);
        if (prior is not null)
            return prior.RequestIdentity == record.RequestIdentity && prior.SourceAdmissionId == record.SourceAdmissionId &&
                prior.SourceAdmissionGeneration == record.SourceAdmissionGeneration && prior.SourceActivationId == record.SourceActivationId &&
                prior.CheckpointDigest == record.CheckpointDigest
                ? new(ManagedExternalInputWriteDisposition.Idempotent, prior, current) : Conflict(current);
        if (state.Requests.Any(r => r.SourceActivationId == record.SourceActivationId || r.Response is null) ||
            state.Requests.Count >= 1024) return Conflict(current);
        AgentExecutionSnapshot updated = current with
        {
            Record = current.Record with { Version = checked(current.Record.Version + 1), UpdatedAt = DateTimeOffset.UtcNow },
            ManagedExternalInputs = state with { Requests = state.Requests.Append(record).ToArray() }
        };
        return new(ManagedExternalInputWriteDisposition.Stored, record, updated);
    }

    /// <summary>Joint response/continuation/handoff update. Store commits the resulting aggregate once.</summary>
    public static ExecutionContinuationWriteResult BindContinuation(AgentExecutionSnapshot current, ExecutionContinuationBindRequest request)
    {
        if (current.Scope != request.Scope || current.Record.AgentExecutionId != request.AgentExecutionId)
            return new(ExecutionContinuationWriteOutcome.NotFound);
        ManagedExternalInputResumeRequest? delivery = request.Payload.ExternalInputResumeRequest;
        if (request.Intent != ExecutionContinuationIntent.ExternalInputContinuation || delivery is null ||
            !ValidateSubmission(delivery.Submission) || delivery.ExecutionAdmission is not null ||
            delivery.SessionId != current.Scope.SessionId || delivery.ThreadId != current.Record.PrimaryThreadId ||
            request.Payload.RunRequest is not null || request.Payload.ApprovalResumeRequest is not null ||
            request.Payload.Kind != AgentRunJobKind.ResumeExternalInput || request.Payload.Agent.AgentId != current.Scope.AgentId ||
            !ValidateState(current)) return BindConflict(current);
        ManagedExternalInputRecord? record = Find(current, delivery.Submission.RequestId);
        if (record is null || !SourceAgentMatches(current, record, request.Payload.Agent))
            return BindConflict(current);
        ExecutionContinuationRecord? existing = current.Continuations.SingleOrDefault(r => r.RequestId == request.RequestId);
        if (existing is not null)
        {
            if (record?.Response is not { } response || response.ContinuationRequestId != request.RequestId ||
                response.PayloadIdentity != request.Fingerprint || response.Submission != delivery.Submission)
                return BindConflict(current);
            return ExecutionContinuationRules.BindManagedExternalInput(current, request);
        }
        if (record is null || !MatchesPending(current, delivery.Submission) ||
            current.Record.Version != request.ExpectedExecutionVersion ||
            current.AcceptedExitReceipt?.ExitReceiptId != request.PredecessorExitReceiptId ||
            request.Plan.RunId != record.Request.RunId) return BindConflict(current);
        ExecutionContinuationWriteResult bound = ExecutionContinuationRules.BindManagedExternalInput(current, request);
        if (bound.Outcome != ExecutionContinuationWriteOutcome.Bound || bound.Snapshot is null) return bound;
        ManagedExternalInputResponse accepted = new(request.RequestId, request.Fingerprint, delivery.Submission,
            MessageId("tool", request.RequestId, record.Request.RequestId),
            MessageId("user", request.RequestId, record.Request.RequestId), DateTimeOffset.UtcNow);
        AgentExecutionSnapshot withInput = Replace(bound.Snapshot, record with { Response = accepted });
        ExecutionAdmissionWriteResult released = ExecutionBoundaryRules.Accept(withInput,
            new(ExecutionBoundaryRules.CreateFence(withInput), request.PredecessorExitReceiptId,
                new(ExecutionControlReferenceKind.ExternalInput, record.Request.RequestId))
            { ContinuationRequestId = request.RequestId });
        return released.Outcome == ExecutionAdmissionWriteOutcome.Updated && released.Snapshot is not null
            ? bound with { Snapshot = released.Snapshot } : BindConflict(current);
    }

    public static ManagedExternalInputWriteResult MarkInputApplied(AgentExecutionSnapshot current, ManagedExternalInputApplyRequest apply)
    {
        if (current.Scope != apply.Scope || current.Record.AgentExecutionId != apply.AgentExecutionId)
            return new(ManagedExternalInputWriteDisposition.NotFound);
        if (!ValidateState(current) || AgentExecutionStoreRules.IsTerminal(current.Record.LifecycleState) ||
            current.Record.LifecycleState != AgentExecutionLifecycleState.Active ||
            current.Admission is not { Phase: ExecutionAdmissionPhase.Activated, ActivationReceipt: { } activation,
                EntryReceipt: { } entry } admission ||
            activation.Kind != ExecutionActivationKind.ExternalInputResume || apply.Activation.Kind != activation.Kind ||
            apply.Activation != AgentExecutionActivationFence.FromReceipt(activation) with
                { ContinuationRequestId = apply.ContinuationRequestId } ||
            admission.Boundary?.HandoffIntent is not null || admission.Boundary?.ExitReceipt is not null ||
            entry.DeliveryKind != ExecutionActivationDeliveryKind.Job || entry.DeliveryId != apply.JobLease.JobId)
            return Conflict(current);
        ManagedExternalInputRecord[] matches = current.ManagedExternalInputs!.Requests
            .Where(r => r.Response?.ContinuationRequestId == apply.ContinuationRequestId).Take(2).ToArray();
        if (matches.Length != 1) return Conflict(current);
        ManagedExternalInputRecord record = matches[0];
        ExecutionContinuationRecord? operation = current.Continuations.SingleOrDefault(r => r.RequestId == apply.ContinuationRequestId);
        if (operation?.Plan.AdmissionId != admission.AdmissionId || operation.Plan.ActivationId != activation.ActivationId ||
            operation.Plan.ActivationPayloadIdentity != activation.PayloadIdentity)
            return Conflict(current);
        if (record.Response!.InputApplied) return new(ManagedExternalInputWriteDisposition.Idempotent, record, current);
        ManagedExternalInputRecord updatedInput = record with { Response = record.Response with { InputApplied = true } };
        AgentExecutionSnapshot updated = Replace(current, updatedInput) with
            { Record = current.Record with { Version = checked(current.Record.Version + 1), UpdatedAt = DateTimeOffset.UtcNow } };
        return new(ManagedExternalInputWriteDisposition.Applied, updatedInput, updated);
    }

    public static MultimodalMessage CreateUserMessage(ManagedExternalInputSubmission submission, string continuationId) =>
        new(MessageId("user", continuationId, submission.RequestId), MessageRole.User,
            [new TextMessagePart(submission.Text)], DateTimeOffset.UnixEpoch);

    public static (MultimodalMessage Tool, MultimodalMessage User) CreateMessages(ManagedExternalInputRecord record)
    {
        ManagedExternalInputResponse response = record.Response ?? throw new InvalidOperationException("Input has not been accepted.");
        ToolResult result = new(record.Request.SourceToolCallId, ControlToolId, true,
            "The requested external input was supplied by the host.", Code: ExternalInputResolutionCodes.InputReceived);
        MultimodalMessage tool = MultimodalMessageFactory.ToolResult(result) with
            { MessageId = response.ToolResultMessageId, CreatedAtUtc = response.AcceptedAtUtc };
        return (tool, CreateUserMessage(response.Submission, response.ContinuationRequestId) with
            { CreatedAtUtc = response.AcceptedAtUtc });
    }

    public static string RequestIdentity(ExternalInputRequest request) => Identity(request);
    public static string SubmissionIdentity(ManagedExternalInputSubmission input) => Identity(input);
    private static string MessageId(string role, string continuation, string request) =>
        "managed-input-" + role + "-" + Identity(new { continuation, request }).ToLowerInvariant();
    private static bool ValidRequest(AgentExecutionSnapshot current, ExternalInputRequest input) =>
        input is not null && input.Prompt is not null && Present(input.RequestId, input.RunId, input.SourceToolCallId) &&
        input.Requirement is { Kind: ExternalInputKind.Text } && input.SessionId == current.Scope.SessionId &&
        input.AgentId == current.Scope.AgentId && input.ThreadId == current.Record.PrimaryThreadId &&
        input.Checkpoint is { Kind: WorkflowCheckpointKind.AwaitingExternalInput } checkpoint &&
        checkpoint.SessionId == input.SessionId && checkpoint.AgentId == input.AgentId && checkpoint.ThreadId == input.ThreadId &&
        checkpoint.Metadata?.GetValueOrDefault(OrchestrationEventMetadataKeys.RunId) == input.RunId &&
        checkpoint.Metadata?.GetValueOrDefault(ExternalInputMetadataKeys.ExternalInputRequestId) == input.RequestId &&
        checkpoint.Metadata?.GetValueOrDefault(ExternalInputMetadataKeys.SourceToolCallId) == input.SourceToolCallId &&
        Encoding.UTF8.GetByteCount(input.Prompt) <= MaxTextBytes;
    private static bool SourceAgentMatches(AgentExecutionSnapshot current, ManagedExternalInputRecord record, AgentProfile agent)
    {
        AgentRunJobPayload? source = current.Start?.Plan.AdmissionId == record.SourceAdmissionId
            ? current.StartPayload?.Payload
            : current.Continuations.SingleOrDefault(r => r.Plan.AdmissionId == record.SourceAdmissionId) is { } owner
                ? current.ContinuationPayloads.SingleOrDefault(p => p.RequestId == owner.RequestId)?.Payload : null;
        return source?.Agent is { } original && agent is not null && Identity(original) == Identity(agent) &&
            CanContinueIteration(record.Request.Checkpoint.Iteration, original.ExecutionPolicy.MaxToolIterations);
    }
    private static AgentExecutionSnapshot Replace(AgentExecutionSnapshot current, ManagedExternalInputRecord input) =>
        current with { ManagedExternalInputs = current.ManagedExternalInputs! with
            { Requests = current.ManagedExternalInputs.Requests.Select(r => r.Request.RequestId == input.Request.RequestId ? input : r).ToArray() } };
    private static ManagedExternalInputWriteResult Conflict(AgentExecutionSnapshot current) =>
        new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
    private static ExecutionContinuationWriteResult BindConflict(AgentExecutionSnapshot current) =>
        new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
    private static bool Present(params string[] values) => values.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 4096);
    private static ExternalInputRequest Clone(ExternalInputRequest value) =>
        JsonSerializer.Deserialize<ExternalInputRequest>(JsonSerializer.Serialize(value))!;
    private static string Identity<T>(T value)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream)) WriteCanonical(writer, document.RootElement);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        { writer.WriteStartArray(); foreach (JsonElement item in element.EnumerateArray()) WriteCanonical(writer, item); writer.WriteEndArray(); }
        else element.WriteTo(writer);
    }
}
