using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// Process-local implementation of the authoritative Tool execution state protocol.
/// It is linearizable within this store instance but intentionally not durable across process restarts.
/// </summary>
public sealed class InMemoryToolExecutionStateStore : IToolExecutionStateStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ToolExecutionState> _states = new(StringComparer.Ordinal);

    public Task<ToolExecutionPrepareResult> TryPrepareAsync(
        ToolExecutionPreparation preparation,
        CancellationToken cancellationToken = default)
    {
        ToolExecutionStateRules.ValidatePreparation(preparation);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ToolExecutionState? approvalConflict = FindApprovalClaimConflict(preparation);
            if (approvalConflict is not null)
            {
                return Task.FromResult(new ToolExecutionPrepareResult(
                    ToolExecutionPrepareOutcome.Conflict,
                    approvalConflict));
            }

            if (_states.TryGetValue(preparation.ExecutionId, out ToolExecutionState? existing))
            {
                return Task.FromResult(new ToolExecutionPrepareResult(
                    ToolExecutionStateRules.SamePreparation(existing.Preparation, preparation)
                        ? ToolExecutionPrepareOutcome.Idempotent
                        : ToolExecutionPrepareOutcome.Conflict,
                    existing));
            }

            ToolExecutionState created = new(
                preparation,
                ToolExecutionLifecycleState.Prepared,
                ToolEffectKnowledge.KnownNotExecuted);
            _states.Add(preparation.ExecutionId, created);
            return Task.FromResult(new ToolExecutionPrepareResult(ToolExecutionPrepareOutcome.Created, created));
        }
    }

    public Task<ToolExecutionStartResult> TryStartAsync(
        ToolExecutionStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ExecutionId) || string.IsNullOrWhiteSpace(request.StartClaimId))
        {
            throw new ArgumentException("Tool execution start identity cannot be empty.", nameof(request));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_states.TryGetValue(request.ExecutionId, out ToolExecutionState? current))
            {
                return Task.FromResult(new ToolExecutionStartResult(ToolExecutionStartOutcome.NotFound));
            }

            if (current.Lifecycle == ToolExecutionLifecycleState.Terminal)
            {
                return Task.FromResult(new ToolExecutionStartResult(
                    ToolExecutionStartOutcome.AlreadyTerminal,
                    current));
            }

            if (current.Lifecycle == ToolExecutionLifecycleState.Started)
            {
                return Task.FromResult(new ToolExecutionStartResult(
                    string.Equals(current.StartClaimId, request.StartClaimId, StringComparison.Ordinal)
                        ? ToolExecutionStartOutcome.Idempotent
                        : ToolExecutionStartOutcome.AlreadyStarted,
                    current));
            }

            ToolExecutionState started = current with
            {
                Lifecycle = ToolExecutionLifecycleState.Started,
                EffectKnowledge = ToolEffectKnowledge.Unknown,
                StartClaimId = request.StartClaimId,
                StartedAtUtc = request.StartedAtUtc
            };
            _states[request.ExecutionId] = started;
            return Task.FromResult(new ToolExecutionStartResult(ToolExecutionStartOutcome.Started, started));
        }
    }

    public Task<ToolExecutionCompleteResult> TryCompleteAsync(
        ToolExecutionCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_states.TryGetValue(completion.ExecutionId, out ToolExecutionState? current))
            {
                return Task.FromResult(new ToolExecutionCompleteResult(ToolExecutionCompleteOutcome.NotFound));
            }

            ToolExecutionCompleteOutcome outcome =
                ToolExecutionStateRules.ValidateCompletion(current, completion);
            if (outcome != ToolExecutionCompleteOutcome.Completed)
            {
                return Task.FromResult(new ToolExecutionCompleteResult(outcome, current));
            }

            ToolExecutionState completed = current with
            {
                Lifecycle = ToolExecutionLifecycleState.Terminal,
                EffectKnowledge = completion.EffectKnowledge,
                CompletedAtUtc = completion.CompletedAtUtc,
                Result = completion.Result,
                EffectEvidence = completion.EffectEvidence
            };
            _states[completion.ExecutionId] = completed;
            return Task.FromResult(new ToolExecutionCompleteResult(
                ToolExecutionCompleteOutcome.Completed,
                completed));
        }
    }

    public Task<ToolExecutionState?> GetToolExecutionStateAsync(
        string executionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _states.TryGetValue(executionId, out ToolExecutionState? state);
            return Task.FromResult(state);
        }
    }

    public Task<IReadOnlyList<ToolExecutionState>> QueryToolExecutionStatesAsync(
        ToolExecutionStateQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<ToolExecutionState>>(Array.Empty<ToolExecutionState>());
        }

        lock (_sync)
        {
            IReadOnlyList<ToolExecutionState> result = _states.Values
                .Where(state => ToolExecutionStateRules.Matches(state, query))
                .OrderByDescending(state => state.Preparation.PreparedAtUtc)
                .ThenBy(state => state.ExecutionId, StringComparer.Ordinal)
                .Take(Math.Min(query.Take, 1000))
                .ToArray();
            return Task.FromResult(result);
        }
    }

    private ToolExecutionState? FindApprovalClaimConflict(ToolExecutionPreparation preparation)
    {
        return preparation.ApprovalClaim is null
            ? null
            : _states.Values.FirstOrDefault(state =>
                ToolExecutionStateRules.SameApprovalClaim(state.Preparation, preparation) &&
                !string.Equals(state.ExecutionId, preparation.ExecutionId, StringComparison.Ordinal));
    }
}
