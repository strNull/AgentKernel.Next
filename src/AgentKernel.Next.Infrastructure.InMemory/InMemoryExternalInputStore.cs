using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// Process-local external-input store used by synchronous runtime hosts and tests.
/// </summary>
public sealed class InMemoryExternalInputStore : IExternalInputStore
{
    private readonly ConcurrentDictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);

    public Task SaveRequestAsync(
        ExternalInputRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_entries.TryAdd(request.RequestId, new Entry(request)))
        {
            throw new InvalidOperationException(
                $"External input request '{request.RequestId}' already exists.");
        }

        return Task.CompletedTask;
    }

    public Task<ExternalInputRequest?> GetRequestAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _entries.TryGetValue(requestId, out Entry? entry);
        return Task.FromResult(entry?.Request);
    }

    public Task<IReadOnlyList<ExternalInputRequest>> QueryRequestsAsync(
        ExternalInputQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        int take = query.Take <= 0 ? 100 : query.Take;
        IReadOnlyList<ExternalInputRequest> requests = _entries.Values
            .Where(entry => query.State is null || entry.State == query.State)
            .Select(entry => entry.Request)
            .Where(request => query.SessionId is null ||
                request.SessionId.Equals(query.SessionId, StringComparison.OrdinalIgnoreCase))
            .Where(request => query.ThreadId is null ||
                request.ThreadId.Equals(query.ThreadId, StringComparison.OrdinalIgnoreCase))
            .Where(request => query.AgentId is null ||
                request.AgentId.Equals(query.AgentId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(request => request.CreatedAtUtc)
            .Take(take)
            .ToArray();

        return Task.FromResult(requests);
    }

    public Task<ExternalInputResolutionBeginResult> TryBeginResolutionAsync(
        ExternalInputResolution resolution,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_entries.TryGetValue(resolution.RequestId, out Entry? entry))
        {
            return Task.FromResult(new ExternalInputResolutionBeginResult(
                ExternalInputResolutionBeginStatus.RequestNotFound,
                Error: $"External input request '{resolution.RequestId}' was not found."));
        }

        lock (entry.Gate)
        {
            if (entry.Resolution is not null)
            {
                bool idempotent = entry.Resolution.IdempotencyKey.Equals(
                    resolution.IdempotencyKey,
                    StringComparison.Ordinal);
                ExternalInputResolutionBeginStatus status = idempotent
                    ? entry.State == ExternalInputRequestState.Resolved
                        ? ExternalInputResolutionBeginStatus.AlreadyResolved
                        : ExternalInputResolutionBeginStatus.IdempotentReplay
                    : ExternalInputResolutionBeginStatus.Conflict;

                return Task.FromResult(new ExternalInputResolutionBeginResult(
                    status,
                    entry.Request,
                    entry.Resolution,
                    entry.State,
                    idempotent ? null : "A different idempotency key already owns this request."));
            }

            entry.Resolution = resolution;
            entry.State = ExternalInputRequestState.Resolving;
            return Task.FromResult(new ExternalInputResolutionBeginResult(
                ExternalInputResolutionBeginStatus.Started,
                entry.Request,
                resolution,
                entry.State));
        }
    }

    public Task MarkInputAppliedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        return TransitionAsync(
            requestId,
            idempotencyKey,
            ExternalInputRequestState.InputApplied,
            cancellationToken);
    }

    public Task MarkResolvedAsync(
        string requestId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        return TransitionAsync(
            requestId,
            idempotencyKey,
            ExternalInputRequestState.Resolved,
            cancellationToken);
    }

    public Task<ExternalInputResolution?> GetResolutionAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(requestId, out Entry? entry))
        {
            return Task.FromResult<ExternalInputResolution?>(null);
        }

        lock (entry.Gate)
        {
            return Task.FromResult(entry.Resolution);
        }
    }

    private Task TransitionAsync(
        string requestId,
        string idempotencyKey,
        ExternalInputRequestState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(requestId, out Entry? entry))
        {
            throw new InvalidOperationException(
                $"External input request '{requestId}' was not found.");
        }

        lock (entry.Gate)
        {
            if (entry.Resolution is null ||
                !entry.Resolution.IdempotencyKey.Equals(idempotencyKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"External input request '{requestId}' is owned by a different resolution.");
            }

            if (state < entry.State)
            {
                return Task.CompletedTask;
            }

            entry.State = state;
            return Task.CompletedTask;
        }
    }

    private sealed class Entry
    {
        public Entry(ExternalInputRequest request)
        {
            Request = request;
        }

        public object Gate { get; } = new();

        public ExternalInputRequest Request { get; }

        public ExternalInputRequestState State { get; set; } = ExternalInputRequestState.Pending;

        public ExternalInputResolution? Resolution { get; set; }
    }
}
