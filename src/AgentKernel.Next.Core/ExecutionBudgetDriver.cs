using System.Threading.Channels;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Explicitly enabled, scope-bound discovery and durable-completion wakes. No timer or replay loop.</summary>
internal sealed class ExecutionBudgetDriver(IAgentExecutionIterationBudgetStore store,
    ExecutionBudgetAuthority authority, ExecutionBudgetCoordinator coordinator,
    ExecutionVerificationCoordinator? verification = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<AgentExecutionScope, Handle> _handles = [];
    private bool _disposed;

    internal Task<ExecutionBudgetDriverStartResult> StartAsync(ExecutionBudgetDriverStartRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        lock (_gate)
        {
            if (_disposed)
                return Task.FromResult(new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Unavailable));
            if (_handles.TryGetValue(request.Scope, out Handle? existing) && !existing.IsDisposed)
                return Task.FromResult(existing.RuntimeBinding == request.CurrentRuntimeBinding &&
                    existing.Readiness == request.StorageWriterReadiness
                    ? authority.MatchesDriverBinding(request.CurrentRuntimeBinding, request.StorageWriterReadiness)
                        ? new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.AlreadyStarted, existing)
                        : new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Unavailable)
                    : new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Conflict));
            if (!authority.MatchesDriverBinding(request.CurrentRuntimeBinding, request.StorageWriterReadiness))
                return Task.FromResult(new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Unavailable));
            Handle handle = new(request, store, coordinator, verification);
            _handles[request.Scope] = handle;
            handle.Start();
            return Task.FromResult(new ExecutionBudgetDriverStartResult(ExecutionBudgetDriverStartDisposition.Started, handle));
        }
    }

    internal Task WakeAsync(AgentExecutionScope scope, string executionId)
    {
        lock (_gate)
            return !_disposed && _handles.TryGetValue(scope, out Handle? handle) && !handle.IsDisposed
                ? handle.EnqueueAsync(executionId) : Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Handle[] handles;
        lock (_gate) { _disposed = true; handles = _handles.Values.ToArray(); }
        foreach (Handle handle in handles) await handle.DisposeAsync();
    }

    private sealed class Handle(ExecutionBudgetDriverStartRequest request,
        IAgentExecutionIterationBudgetStore store, ExecutionBudgetCoordinator coordinator,
        ExecutionVerificationCoordinator? verification) : IExecutionBudgetDriverHandle
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
            { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private readonly object _pendingGate = new();
        private Task _pump = Task.CompletedTask;
        private Task _scan = Task.CompletedTask;
        private int _disposed;
        public AgentExecutionScope Scope => request.Scope;
        public ExecutionBudgetRuntimeBinding RuntimeBinding => request.CurrentRuntimeBinding;
        internal ExecutionBudgetStorageReadiness Readiness => request.StorageWriterReadiness;
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal void Start()
        {
            _pump = Task.Run(PumpAsync);
            _scan = Task.Run(DiscoverAsync);
        }

        internal async Task EnqueueAsync(string executionId)
        {
            lock (_pendingGate)
            {
                if (IsDisposed || !_pending.Add(executionId)) return;
            }
            try { await _queue.Writer.WriteAsync(executionId, _stop.Token); }
            catch (OperationCanceledException) { lock (_pendingGate) _pending.Remove(executionId); }
            catch (ChannelClosedException) { lock (_pendingGate) _pending.Remove(executionId); }
        }

        private async Task DiscoverAsync()
        {
            try
            {
                string? cursor = null;
                do
                {
                    ExecutionBudgetExecutionPage page = await store.ListOptedInExecutionsAsync(new(Scope, cursor, 100), _stop.Token);
                    if (page.ExecutionIds.Count > 100 || page.ExecutionIds.Distinct(StringComparer.Ordinal).Count() != page.ExecutionIds.Count ||
                        page.ExecutionIds.Any(id => string.IsNullOrWhiteSpace(id) || cursor is not null && StringComparer.Ordinal.Compare(id, cursor) <= 0) ||
                        page.NextCursor is not null && (cursor is not null && StringComparer.Ordinal.Compare(page.NextCursor, cursor) <= 0 ||
                            page.ExecutionIds.Any(id => StringComparer.Ordinal.Compare(id, page.NextCursor) > 0))) return;
                    foreach (string id in page.ExecutionIds) await EnqueueAsync(id);
                    cursor = page.NextCursor;
                } while (cursor is not null && !_stop.IsCancellationRequested);
            }
            catch (Exception) { /* Discovery is a hint. Failed reads never become an execution permit. */ }
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (string id in _queue.Reader.ReadAllAsync(_stop.Token))
                {
                    lock (_pendingGate) _pending.Remove(id);
                    try
                    {
                        AgentExecutionSnapshot? snapshot = await store.GetAsync(Scope, id, _stop.Token);
                        if (snapshot?.IterationBudget is null || !ExecutionIterationBudgetRules.ValidateSnapshot(snapshot)) continue;
                        // A pending automatic operation re-enters its original identity. Never mint a replacement request.
                        ExecutionContinuationRecord? pending = snapshot.Continuations.SingleOrDefault(x =>
                            x.Intent is ExecutionContinuationIntent.BudgetSegment or ExecutionContinuationIntent.VerificationFeedback &&
                            x.PredecessorExitReceiptId == snapshot.AcceptedExitReceipt?.ExitReceiptId);
                        if (pending?.Intent == ExecutionContinuationIntent.VerificationFeedback)
                        {
                            if (verification is not null)
                                await verification.AdvanceAsync(new(Scope, id, pending.ExpectedExecutionVersion,
                                    pending.PredecessorExitReceiptId), _stop.Token);
                        }
                        else if (pending is not null)
                            await coordinator.AdvanceAsync(new(Scope, id, pending.ExpectedExecutionVersion, pending.PredecessorExitReceiptId), _stop.Token);
                        else if (snapshot.AcceptedExitReceipt is { } exit)
                        {
                            if (snapshot.IterationBudget.Policy.VerificationFeedbackPolicy is not null)
                            {
                                if (verification is null) continue;
                                ExecutionVerificationAdvanceResult outcome = await verification.AdvanceAsync(
                                    new(Scope, id, exit.CommittedExecutionVersion, exit.ExitReceiptId), _stop.Token);
                                // A different eligible reason is considered only after the strong verification predicate declined.
                                if (outcome.Disposition != ExecutionVerificationAdvanceDisposition.IneligibleBoundary) continue;
                            }
                            await coordinator.AdvanceAsync(new(Scope, id, snapshot.Record.Version, exit.ExitReceiptId), _stop.Token);
                        }
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                    catch (Exception) { /* No automatic retry, new request, or leaked payload diagnostics. */ }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _stop.Cancel();
                _queue.Writer.TryComplete();
            }
            // Cancels only future scheduling; it neither cancels nor claims to stop a submitted Job/Tool.
            await Task.WhenAll(_pump, _scan);
        }
    }
}
