using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Internal execution ownership. A fence is a candidate, never a cached dispatch permit.</summary>
internal sealed class AgentExecutionWorkContext
{
    private static readonly AsyncLocal<AgentExecutionWorkContext?> Ambient = new();
    private static readonly AsyncLocal<JobDelivery?> Delivery = new();
    private readonly IAgentExecutionBoundaryStore _store;
    private readonly ExecutionBoundaryFence _fence;
    private readonly string _runtimeWorkId;
    private bool _uncertain;
    private readonly bool _managedExit;
    internal bool ProjectsVerificationBoundary { get; }

    private AgentExecutionWorkContext(IAgentExecutionBoundaryStore store, ExecutionBoundaryFence fence, bool managedExit,
        bool projectsVerificationBoundary)
    {
        _store = store;
        _fence = fence;
        _runtimeWorkId = "runtime:" + fence.EntryFingerprint;
        _managedExit = managedExit;
        ProjectsVerificationBoundary = projectsVerificationBoundary;
    }

    internal static AgentExecutionWorkContext? Current => Ambient.Value;
    internal static JobDelivery? CurrentJobDelivery => Delivery.Value;

    internal sealed record JobDelivery(AgentExecutionActivationFence Fence, AgentRunJobLeaseIdentity Lease);

    internal static IDisposable EnterJobDelivery(AgentExecutionActivationFence fence, AgentRunJobLeaseIdentity lease)
    {
        JobDelivery? previous = Delivery.Value;
        Delivery.Value = new(fence, lease);
        return new Restore(() => Delivery.Value = previous);
    }

    internal static async Task<AgentRunResult> RunAsync(
        IAgentExecutionBoundaryStore store,
        AgentExecutionScope scope,
        AgentExecutionActivationFence activation,
        Func<Task<AgentRunResult>> execute,
        CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot snapshot = await store.GetAsync(
            scope, activation.AgentExecutionId, cancellationToken)
            ?? throw new InvalidOperationException("Execution boundary authority is unavailable.");
        ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(snapshot);
        if (fence.AdmissionId != activation.AdmissionId ||
            fence.AdmissionGeneration != activation.AdmissionGeneration ||
            fence.ActivationId != activation.ActivationId || fence.RunId != activation.RunId)
            throw new InvalidOperationException("Execution boundary owner changed before runtime entry.");
        AgentExecutionWorkContext context = new(store, fence,
            activation.StartRequestId is not null || activation.ContinuationRequestId is not null,
            snapshot.IterationBudget?.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification ==
                ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1);
        RequireUpdated(await store.TryDispatchWorkAsync(
            new(fence, context._runtimeWorkId, ExecutionWorkKind.Runtime),
            static () => { }, cancellationToken));
        AgentExecutionWorkContext? previous = Ambient.Value;
        Ambient.Value = context;
        bool returned = false;
        try
        {
            await context.RegisterReferencesAsync(AgentExecutionReferences.Empty with
            {
                RunIds = [activation.RunId],
                JobIds = CurrentJobDelivery is { } delivery ? [delivery.Lease.JobId] : [],
                ApprovalIds = activation.ApprovalId is { } approvalId ? [approvalId] : []
            }, cancellationToken);
            AgentRunResult result = await execute();
            returned = true;
            return result;
        }
        finally
        {
            Ambient.Value = previous;
            // Closing dispatch precedes quiescence; a return is not a safety proof.
            bool handoffProven = !context._managedExit;
            try
            {
                if (context._managedExit)
                {
                    using CancellationTokenSource handoffTimeout = new(TimeSpan.FromSeconds(5));
                    await context.BeginExitAsync(handoffTimeout.Token);
                    handoffProven = true;
                }
            }
            finally
            {
                await context.SettleAsync(context._runtimeWorkId,
                    returned && !context._uncertain && handoffProven ? ExecutionWorkOutcome.Settled : ExecutionWorkOutcome.Unknown);
            }
        }
    }

    internal static Task<T> DispatchAsync<T>(ExecutionWorkKind kind, Func<Task<T>> invoke, CancellationToken cancellationToken) =>
        Current is { } current ? current.DispatchCoreAsync(kind, invoke, cancellationToken) : invoke();

    internal async Task<T> DispatchCoreAsync<T>(ExecutionWorkKind kind, Func<Task<T>> invoke, CancellationToken cancellationToken)
    {
        string workId = Guid.NewGuid().ToString("N");
        Task<T>? dispatched = null;
        ExecutionAdmissionWriteResult admitted = await _store.TryDispatchWorkAsync(
            new(_fence, workId, kind), () =>
            {
                try { dispatched = invoke(); }
                catch (Exception exception) { dispatched = Task.FromException<T>(exception); }
            }, cancellationToken);
        RequireUpdated(admitted);
        bool settled = false;
        try
        {
            T result = await (dispatched ?? throw new InvalidOperationException("Dispatch callback was not invoked."));
            settled = true;
            return result;
        }
        finally
        {
            await SettleAsync(workId, settled ? ExecutionWorkOutcome.Settled : ExecutionWorkOutcome.Unknown);
        }
    }

    internal async Task<string> BeginDispatchAsync(ExecutionWorkKind kind, Action invoke, CancellationToken cancellationToken)
    {
        string workId = Guid.NewGuid().ToString("N");
        RequireUpdated(await _store.TryDispatchWorkAsync(new(_fence, workId, kind), invoke, cancellationToken));
        return workId;
    }

    internal Task EndDispatchAsync(string workId, bool settled) =>
        SettleAsync(workId, settled ? ExecutionWorkOutcome.Settled : ExecutionWorkOutcome.Unknown);

    internal ExecutionBoundaryFence Fence => _fence;

    internal static string ExitReceiptId(ExecutionBoundaryFence fence) => "managed-exit:" + fence.EntryFingerprint;

    internal async Task BeginExitForCheckpointAsync(WorkflowCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        if (_managedExit && checkpoint.Kind is WorkflowCheckpointKind.Completed or WorkflowCheckpointKind.AwaitingApproval or WorkflowCheckpointKind.AwaitingExternalInput)
            await BeginExitAsync(cancellationToken);
    }

    private async Task BeginExitAsync(CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? current = await _store.GetAsync(_fence.Scope, _fence.AgentExecutionId, cancellationToken);
        if (current is null || !ExecutionBoundaryRules.Matches(current, _fence))
            throw new InvalidOperationException("Managed execution handoff owner changed.");
        if (current.Admission?.Boundary?.HandoffIntent is { } intent)
        {
            if (intent.ExitReceiptId == ExitReceiptId(_fence)) return;
            throw new InvalidOperationException("Managed execution has another handoff owner.");
        }
        // Work registrations advance the aggregate version, never its ownership.
        // Refresh only the version after proving the immutable entry identity.
        ExecutionBoundaryFence currentFence = ExecutionBoundaryRules.CreateFence(current);
        ExecutionAdmissionWriteResult result = await _store.BeginHandoffAsync(
            new(currentFence, ExitReceiptId(_fence)), cancellationToken);
        if (result.Outcome is not (ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent))
            throw new InvalidOperationException("Managed execution handoff is fenced: " + result.Outcome);
    }

    internal async Task RegisterReferencesAsync(AgentExecutionReferences references, CancellationToken cancellationToken,
        ExecutionCheckpointBinding? checkpoint = null)
    {
        try
        {
            ExecutionAdmissionWriteResult result = await _store.RegisterAuthorityReferencesAsync(
                new(_fence, _runtimeWorkId, references, checkpoint), cancellationToken);
            if (result.Outcome is not (ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent))
                throw new InvalidOperationException("Execution authority association was rejected: " + result.Outcome);
        }
        catch
        {
            _uncertain = true;
            throw;
        }
    }

    internal void MarkUncertain() => _uncertain = true;

    private async Task SettleAsync(string workId, ExecutionWorkOutcome outcome)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        ExecutionAdmissionWriteResult result = await _store.SettleWorkAsync(new(_fence, workId, outcome), timeout.Token);
        if (result.Outcome is not (ExecutionAdmissionWriteOutcome.Updated or ExecutionAdmissionWriteOutcome.Idempotent))
            throw new InvalidOperationException("Execution work settlement was rejected: " + result.Outcome);
    }

    private static void RequireUpdated(ExecutionAdmissionWriteResult result)
    {
        if (result.Outcome != ExecutionAdmissionWriteOutcome.Updated)
            throw new InvalidOperationException("Execution work is fenced or already dispatched: " + result.Outcome);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
