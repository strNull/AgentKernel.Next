using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IAgentExecutionExternalInputStore
{
    internal Func<string, Task>? ManagedExternalInputStageObserver { get; set; }

    public async Task<ManagedExternalInputWriteResult> SaveManagedExternalInputRequestAsync(
        ManagedExternalInputWaitRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = JsonSerializer.Deserialize<ManagedExternalInputWaitRequest>(JsonSerializer.Serialize(request))!;
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            if (request.JobLease is null) return new(ManagedExternalInputWriteDisposition.Conflict);
            await using FileStream jobLock = await AcquireRunJobLockAsync(request.JobLease.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.Fence.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (!InputScopeMatches(current, request.Scope, request.Fence.AgentExecutionId))
                return new(ManagedExternalInputWriteDisposition.NotFound);
            ManagedExternalInputWriteResult result = ManagedExternalInputRules.SaveRequest(current!, request);
            if (result.Disposition != ManagedExternalInputWriteDisposition.Stored) return result;
            if (ExecutionCheckpointIdentity.Compute(request.Request.Checkpoint) != request.CheckpointDigest ||
                !await InputLeaseMatchesAsync(current!, request.JobLease, cancellationToken) ||
                !await HasInputDeclarationAsync(current!, request.Request, cancellationToken))
                return new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
            await ObserveInputStageAsync("wait.before_commit");
            await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
            await ObserveInputStageAsync("wait.after_commit");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(ManagedExternalInputWriteDisposition.Unavailable); }
        finally { _gate.Release(); }
    }

    public async Task<ManagedExternalInputRecord?> GetManagedExternalInputAsync(
        AgentExecutionScope scope, string executionId, string requestId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(AgentExecutionPath(executionId), cancellationToken);
            return InputScopeMatches(current, scope, executionId) && ManagedExternalInputRules.ValidateState(current!)
                ? current!.ManagedExternalInputs?.Requests.SingleOrDefault(r => r.Request.RequestId == requestId) : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<ExecutionContinuationWriteResult> TryBindManagedExternalInputContinuationAsync(
        ExecutionContinuationBindRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        request = request with
        {
            Payload = JsonSerializer.Deserialize<ExecutionContinuationPayload>(
                JsonSerializer.Serialize(new ExecutionContinuationPayload(request.RequestId, request.Payload)))!.Payload,
            BudgetBinding = request.BudgetBinding is null ? null :
                JsonSerializer.Deserialize<ExecutionBudgetBinding>(JsonSerializer.Serialize(request.BudgetBinding))
        };
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (!InputScopeMatches(current, request.Scope, request.AgentExecutionId))
                return new(ExecutionContinuationWriteOutcome.NotFound);
            // Exact durable retries are reads, not a fresh authority grant. The
            // current admission may already be the response's later activation.
            ExecutionContinuationWriteResult result = ManagedExternalInputRules.BindContinuation(current!, request);
            if (result.Outcome != ExecutionContinuationWriteOutcome.Bound) return result;
            string? predecessorJobId = current!.Admission?.EntryReceipt?.DeliveryId;
            if (predecessorJobId is null) return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            await using FileStream jobLock = await AcquireRunJobLockAsync(predecessorJobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            if (request.BudgetBinding is { } binding &&
                binding.StorageReadiness?.StorageIdentity != BudgetStoreDescriptor.StorageIdentity)
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            ManagedExternalInputRecord? input = current.ManagedExternalInputs?.Requests.SingleOrDefault(
                r => r.Request.RequestId == request.Payload.ExternalInputResumeRequest?.Submission.RequestId);
            if (input is null || !await InputCheckpointMatchesAsync(input, cancellationToken))
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            ExecutionTerminalizationAuthorityView authorities = await ReadTerminalizationAuthoritiesAsync(
                current, new TerminalizationReadBudget(), cancellationToken);
            if (!InputAuthoritiesSafe(current, authorities, input.Request.RequestId, null) ||
                authorities.Jobs.SingleOrDefault(j => j.JobId == predecessorJobId) is not
                    { Status: AgentRunJobStatus.WaitingForExternalInput, LeaseUntilUtc: null, NextAttemptAtUtc: null })
                return new(ExecutionContinuationWriteOutcome.Conflict, Snapshot: current);
            await ObserveInputStageAsync("bind.before_commit");
            await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
            await ObserveInputStageAsync("bind.after_commit");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(ExecutionContinuationWriteOutcome.Conflict); }
        finally { _gate.Release(); }
    }

    public async Task<ManagedExternalInputWriteResult> ApplyManagedExternalInputAsync(
        ManagedExternalInputApplyRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            await using FileStream jobLock = await AcquireRunJobLockAsync(request.JobLease.JobId, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (!InputScopeMatches(current, request.Scope, request.AgentExecutionId))
                return new(ManagedExternalInputWriteDisposition.NotFound);
            ManagedExternalInputWriteResult result = ManagedExternalInputRules.MarkInputApplied(current!, request);
            if (result.Disposition is not (ManagedExternalInputWriteDisposition.Applied or ManagedExternalInputWriteDisposition.Idempotent))
                return result;
            ManagedExternalInputRecord input = result.Input!;
            if (!await InputLeaseMatchesAsync(current!, request.JobLease, cancellationToken) ||
                !await InputCheckpointMatchesAsync(input, cancellationToken))
                return new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
            ExecutionTerminalizationAuthorityView authorities = await ReadTerminalizationAuthoritiesAsync(
                current!, new TerminalizationReadBudget(), cancellationToken);
            if (!InputAuthoritiesSafe(current!, authorities, input.Request.RequestId, request.JobLease))
                return new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
            var pair = ManagedExternalInputRules.CreateMessages(input);
            MessageDto tool = MessageDto.FromDomain(pair.Tool), user = MessageDto.FromDomain(pair.User);
            string historyPath = ThreadMessagesPath(current!.Record.PrimaryThreadId);
            List<MessageDto> messages = await ReadJsonAsync<List<MessageDto>>(historyPath, cancellationToken) ?? [];
            int toolIndex = messages.FindIndex(m => m.MessageId == tool.MessageId);
            int userIndex = messages.FindIndex(m => m.MessageId == user.MessageId);
            if (toolIndex >= 0 || userIndex >= 0)
            {
                if (toolIndex < 1 || userIndex != toolIndex + 1 ||
                    messages[toolIndex - 1].MessageId != input.Request.Checkpoint.LastAssistantMessageId ||
                    !HasInputDeclaration(messages, input.Request) ||
                    messages.Count(m => m.Role == MessageRole.Tool && m.ToolCallId == input.Request.SourceToolCallId) != 1 ||
                    messages.Count(m => m.MessageId == tool.MessageId) != 1 ||
                    messages.Count(m => m.MessageId == user.MessageId) != 1 ||
                    !SameInputValue(messages[toolIndex], tool) || !SameInputValue(messages[userIndex], user))
                    return new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
            }
            else
            {
                if (ManagedExternalInputRules.Find(current, input.Request.RequestId)?.Response?.InputApplied == true ||
                    messages.LastOrDefault()?.MessageId != input.Request.Checkpoint.LastAssistantMessageId ||
                    !HasInputDeclaration(messages, input.Request) ||
                    messages.Any(m => m.Role == MessageRole.Tool && m.ToolCallId == input.Request.SourceToolCallId))
                    return new(ManagedExternalInputWriteDisposition.Conflict, Snapshot: current);
                await ObserveInputStageAsync("apply.before_history");
                messages.Add(tool);
                messages.Add(user);
                await WriteJsonAtomicallyAsync(historyPath, messages, cancellationToken);
                await ObserveInputStageAsync("apply.after_history");
            }
            // A lost acknowledgement after the atomic pair write never appends again.
            // Application receipt shares the Execution authority, not a second ledger.
            if (result.Disposition == ManagedExternalInputWriteDisposition.Applied)
                await WriteJsonAtomicallyAsync(path, result.Snapshot!, cancellationToken);
            await ObserveInputStageAsync("apply.after_receipt");
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(ManagedExternalInputWriteDisposition.Unavailable); }
        finally { _gate.Release(); }
    }

    private static bool InputScopeMatches(AgentExecutionSnapshot? current, AgentExecutionScope scope, string executionId) =>
        current is not null && current.Scope == scope && current.Record.AgentExecutionId == executionId;

    private async Task<bool> InputLeaseMatchesAsync(AgentExecutionSnapshot current, AgentRunJobLeaseIdentity lease,
        CancellationToken cancellationToken)
    {
        AgentRunJobDescriptor? job = await ReadJsonAsync<AgentRunJobDescriptor>(RunJobPath(lease.JobId), cancellationToken);
        return current.Admission is { Phase: ExecutionAdmissionPhase.Activated, EntryReceipt: { } entry } &&
            entry.DeliveryKind == ExecutionActivationDeliveryKind.Job && entry.DeliveryId == lease.JobId &&
            current.Admission.Boundary?.HandoffIntent is null && current.Admission.Boundary?.ExitReceipt is null &&
            job is { Status: AgentRunJobStatus.Running } && job.JobId == lease.JobId &&
            job.Attempt == lease.Attempt && job.OwnerId == lease.OwnerId &&
            job.LeaseUntilUtc > DateTimeOffset.UtcNow && job.SessionId == current.Scope.SessionId &&
            job.AgentId == current.Scope.AgentId && job.ThreadId == current.Record.PrimaryThreadId;
    }

    private async Task<bool> HasInputDeclarationAsync(AgentExecutionSnapshot current, ExternalInputRequest request,
        CancellationToken cancellationToken)
    {
        List<MessageDto> messages = await ReadJsonAsync<List<MessageDto>>(
            ThreadMessagesPath(current.Record.PrimaryThreadId), cancellationToken) ?? [];
        return messages.LastOrDefault()?.MessageId == request.Checkpoint.LastAssistantMessageId &&
            HasInputDeclaration(messages, request) &&
            !messages.Any(m => m.Role == MessageRole.Tool && m.ToolCallId == request.SourceToolCallId);
    }

    private static bool HasInputDeclaration(List<MessageDto> messages, ExternalInputRequest request)
    {
        MessageDto[] declaration = messages.Where(m => m.MessageId == request.Checkpoint.LastAssistantMessageId).ToArray();
        return declaration.Length == 1 && declaration[0].Role == MessageRole.Assistant &&
            declaration[0].ToolCalls is { Count: 1 } calls &&
            calls[0].CallId == request.SourceToolCallId && calls[0].ToolId == "kernel.request_external_input" &&
            messages.Count(m => m.ToolCalls?.Any(c => c.CallId == request.SourceToolCallId) == true) == 1;
    }

    private async Task<bool> InputCheckpointMatchesAsync(ManagedExternalInputRecord input, CancellationToken cancellationToken)
    {
        WorkflowCheckpoint? checkpoint = await ReadJsonAsync<WorkflowCheckpoint>(
            CheckpointPath(input.Request.Checkpoint.CheckpointId), cancellationToken);
        return checkpoint is not null && SameInputValue(checkpoint, input.Request.Checkpoint) &&
            ExecutionCheckpointIdentity.Compute(checkpoint) == input.CheckpointDigest;
    }

    private static bool InputAuthoritiesSafe(AgentExecutionSnapshot current,
        ExecutionTerminalizationAuthorityView view, string inputRequestId, AgentRunJobLeaseIdentity? active)
    {
        AgentExecutionReferences refs = ExecutionBoundaryRules.Union(current.References,
            current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
        // Union deliberately clears the seal because it only merges references.
        // The accepted predecessor supplies completeness; every live row is checked below.
        if (!current.References.AssociationsComplete || refs.EvidenceIds.Count != 0 ||
            refs.JobIds.Except(view.Jobs.Select(j => j.JobId), StringComparer.Ordinal).Any() ||
            refs.ToolExecutionIds.Except(view.Tools.Select(t => t.ExecutionId), StringComparer.Ordinal).Any() ||
            refs.ApprovalIds.Except(view.Approvals.Select(a => a.Request.ApprovalId), StringComparer.Ordinal).Any()) return false;
        foreach (ToolExecutionState tool in view.Tools)
            if (!refs.ToolExecutionIds.Contains(tool.ExecutionId, StringComparer.Ordinal) ||
                tool.Preparation.SessionId != current.Scope.SessionId || tool.Preparation.AgentId != current.Scope.AgentId ||
                tool.Preparation.ThreadId != current.Record.PrimaryThreadId ||
                !refs.RunIds.Contains(tool.Preparation.RunId, StringComparer.Ordinal) ||
                tool.EffectKnowledge == ToolEffectKnowledge.Unknown || !ToolExecutionStateRules.IsCoherentTerminal(tool)) return false;
        HashSet<string> denied = [];
        foreach (ExecutionTerminalizationApprovalAuthority approval in view.Approvals)
        {
            if (!refs.ApprovalIds.Contains(approval.Request.ApprovalId, StringComparer.Ordinal) ||
                approval.Request.Session.SessionId != current.Scope.SessionId ||
                approval.Request.Thread.AgentId != current.Scope.AgentId ||
                approval.Request.Thread.ThreadId != current.Record.PrimaryThreadId || approval.Resolution is null) return false;
            if (AgentExecutionDeniedApprovalProvenance.HasSettled(current, approval.Request.ApprovalId,
                approval.Resolution, allowCurrentRuntime: active is not null)) denied.Add(approval.Request.ApprovalId);
            else if (approval.Continuation?.State != ApprovalContinuationState.Applied) return false;
        }
        foreach (AgentRunJobDescriptor job in view.Jobs)
        {
            if (!refs.JobIds.Contains(job.JobId, StringComparer.Ordinal) || job.SessionId != current.Scope.SessionId ||
                job.AgentId != current.Scope.AgentId || job.ThreadId != current.Record.PrimaryThreadId) return false;
            if (active is not null && job.JobId == active.JobId && job.Status == AgentRunJobStatus.Running &&
                job.Attempt == active.Attempt && job.OwnerId == active.OwnerId && job.LeaseUntilUtc > DateTimeOffset.UtcNow) continue;
            if (job.LeaseUntilUtc is not null || job.NextAttemptAtUtc is not null ||
                job.Status is AgentRunJobStatus.Queued or AgentRunJobStatus.Running or
                    AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested) return false;
            view.JobResults.TryGetValue(job.JobId, out AgentRunResult? result);
            if (job.Status == AgentRunJobStatus.WaitingForExternalInput)
            {
                ExternalInputRequest? waiting = result?.PendingExternalInput;
                ManagedExternalInputRecord? bound = current.ManagedExternalInputs?.Requests.SingleOrDefault(
                    r => r.Request.RequestId == waiting?.RequestId);
                if (waiting is null || bound is null || !SameInputValue(waiting, bound.Request) ||
                    (waiting.RequestId != inputRequestId && bound.Response?.InputApplied != true)) return false;
            }
            if (job.Status == AgentRunJobStatus.WaitingForApproval)
            {
                string? approvalId = result?.PendingApproval?.ApprovalId;
                if (approvalId is null || !denied.Contains(approvalId) &&
                    view.Approvals.SingleOrDefault(a => a.Request.ApprovalId == approvalId)?.Continuation?.State != ApprovalContinuationState.Applied)
                    return false;
            }
        }
        return true;
    }

    private static bool SameInputValue<T>(T left, T right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private Task ObserveInputStageAsync(string stage) => ManagedExternalInputStageObserver?.Invoke(stage) ?? Task.CompletedTask;
}

