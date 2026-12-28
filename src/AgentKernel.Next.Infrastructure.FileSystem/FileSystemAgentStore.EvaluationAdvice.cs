using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore : IExecutionEvaluationAdviceStore
{
    ExecutionBudgetStoreDescriptor IExecutionEvaluationAdviceStore.EvaluationAdviceStoreDescriptor =>
        new(BudgetStoreDescriptor.StorageIdentity, ExecutionIterationBudgetRules.AdviceStoreProtocol);

    // Internal barriers allow isolated tests to exercise response loss without widening the public API.
    internal Func<string, Task>? EvaluationAdviceStageObserver { get; set; }

    async Task<EvaluationAdviceWriteDisposition> IExecutionEvaluationAdviceStore.TryChargeOnceAsync(
        EvaluationDispatchContext context, ExecutionBudgetStorageReadiness readiness, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Request);
        AgentExecutionStoreRules.ValidateScope(context.Request.Scope);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(context.Request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (!AdviceConfigurationMatches(current, context, readiness))
                return EvaluationAdviceWriteDisposition.Unavailable;
            if (!AdviceBoundaryMatches(current!, context.Request))
                return EvaluationAdviceWriteDisposition.Stale;
            ExecutionIterationBudgetState budget = current!.IterationBudget!;
            ExecutionEvaluationAdviceRecord slot = budget.EvaluationAdviceSlot!;
            if (slot.State != ExecutionEvaluationAdviceState.Unused)
                return slot.Context!.Request.VerificationRequestId != context.Request.VerificationRequestId
                    ? EvaluationAdviceWriteDisposition.SpentForAnotherBoundary
                    : SameAdviceValue(slot.Context, context)
                        ? EvaluationAdviceWriteDisposition.Existing : EvaluationAdviceWriteDisposition.Conflict;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            ExecutionEvaluationAdviceRecord charged = new(2, ExecutionEvaluationAdviceState.Charged,
                context, null, false, null, null, now, now);
            if (!ExecutionEvaluationAdviceRules.ValidateSlot(charged, budget.Policy.EvaluationAdvicePolicy!))
                return EvaluationAdviceWriteDisposition.Conflict;
            AgentExecutionSnapshot updated = current with
            { IterationBudget = budget with { EvaluationAdviceSlot = charged } };
            if (!ExecutionIterationBudgetRules.ValidateSnapshot(updated))
                return EvaluationAdviceWriteDisposition.Conflict;
            await ObserveAdviceStageAsync("charge.before_commit");
            cancellationToken.ThrowIfCancellationRequested();
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            await ObserveAdviceStageAsync("charge.after_commit");
            return EvaluationAdviceWriteDisposition.Charged;
        }
        finally { _gate.Release(); }
    }

    async Task<EvaluationAdviceWriteDisposition> IExecutionEvaluationAdviceStore.TryFinishAsync(
        EvaluationDispatchContext context, ExecutionBudgetStorageReadiness readiness,
        ExecutionEvaluationAdviceRecord completed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Request);
        ArgumentNullException.ThrowIfNull(completed);
        AgentExecutionStoreRules.ValidateScope(context.Request.Scope);
        completed = completed with
        {
            Advice = completed.Advice is { } advice
                ? advice with { EvidenceIndices = advice.EvidenceIndices.ToArray(), Gaps = advice.Gaps.ToArray() }
                : null
        };
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using FileStream executionLock = await AcquireExclusiveFileLockAsync(AgentExecutionLockPath, cancellationToken);
            await using FileStream closureGuard = await AcquireClosureGuardAsync(cancellationToken);
            string path = AgentExecutionPath(context.Request.AgentExecutionId);
            AgentExecutionSnapshot? current = await ReadJsonAsync<AgentExecutionSnapshot>(path, cancellationToken);
            if (!AdviceConfigurationMatches(current, context, readiness))
                return EvaluationAdviceWriteDisposition.Unavailable;
            ExecutionIterationBudgetState budget = current!.IterationBudget!;
            ExecutionEvaluationAdviceRecord slot = budget.EvaluationAdviceSlot!;
            if (slot.State is ExecutionEvaluationAdviceState.Recorded or ExecutionEvaluationAdviceState.Unknown)
                return SameAdviceValue(slot, completed)
                    ? EvaluationAdviceWriteDisposition.Existing : EvaluationAdviceWriteDisposition.Conflict;
            if (slot.State != ExecutionEvaluationAdviceState.Charged || slot.Version != 2 ||
                completed.Version != 3 || !SameAdviceValue(slot.Context, context) ||
                !SameAdviceValue(completed.Context, context) || completed.CreatedAtUtc != slot.CreatedAtUtc ||
                completed.UpdatedAtUtc < slot.UpdatedAtUtc ||
                completed.State is not (ExecutionEvaluationAdviceState.Recorded or ExecutionEvaluationAdviceState.Unknown) ||
                !ExecutionEvaluationAdviceRules.ValidateSlot(completed, budget.Policy.EvaluationAdvicePolicy!))
                return EvaluationAdviceWriteDisposition.Conflict;
            if (completed.State == ExecutionEvaluationAdviceState.Recorded &&
                !AdviceBoundaryMatches(current, context.Request))
                return EvaluationAdviceWriteDisposition.Stale;
            AgentExecutionSnapshot updated = current with
            { IterationBudget = budget with { EvaluationAdviceSlot = completed } };
            if (!ExecutionIterationBudgetRules.ValidateSnapshot(updated))
                return EvaluationAdviceWriteDisposition.Conflict;
            await ObserveAdviceStageAsync("finish.before_commit");
            cancellationToken.ThrowIfCancellationRequested();
            await WriteJsonAtomicallyAsync(path, updated, cancellationToken);
            await ObserveAdviceStageAsync("finish.after_commit");
            return EvaluationAdviceWriteDisposition.Finished;
        }
        finally { _gate.Release(); }
    }

    private bool AdviceConfigurationMatches(AgentExecutionSnapshot? current, EvaluationDispatchContext context,
        ExecutionBudgetStorageReadiness readiness) =>
        current is not null && current.Scope == context.Request.Scope &&
        current.Record.AgentExecutionId == context.Request.AgentExecutionId &&
        current.Start?.RequestId == context.Request.StartRequestId &&
        current.IterationBudget is { Policy.EvaluationAdvicePolicy: { } policy, EvaluationAdviceSlot: not null } budget &&
        ExecutionIterationBudgetRules.ValidateSnapshot(current) &&
        budget.PolicyFingerprint == context.Request.PolicyFingerprint && policy == context.Policy &&
        budget.Environment.Runtime == context.Runtime && budget.StorageReadiness == readiness &&
        readiness.StorageIdentity == BudgetStoreDescriptor.StorageIdentity &&
        readiness.Kind is ExecutionBudgetWriterReadinessKind.HomogeneousWriterSet or ExecutionBudgetWriterReadinessKind.IsolatedNewStore;

    private static bool AdviceBoundaryMatches(AgentExecutionSnapshot current, ExecutionVerificationRequest request) =>
        current.Record.LifecycleState == AgentExecutionLifecycleState.Active &&
        current.Record.Version == request.ExpectedExecutionVersion &&
        current.AcceptedExitReceipt is { Classification: ExecutionExitClassification.Returned } exit &&
        exit.ExitReceiptId == request.AcceptedExitReceiptId &&
        current.Admission is { Phase: ExecutionAdmissionPhase.Closed, Boundary: { } boundary } &&
        boundary.WorkItems.All(item => item.Outcome == ExecutionWorkOutcome.Settled) &&
        current.References.AssociationsComplete &&
        ExecutionVerificationFeedbackRules.CreateRequest(current) == request;

    private static bool SameAdviceValue<T>(T left, T right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);

    private Task ObserveAdviceStageAsync(string stage) =>
        EvaluationAdviceStageObserver?.Invoke(stage) ?? Task.CompletedTask;
}
