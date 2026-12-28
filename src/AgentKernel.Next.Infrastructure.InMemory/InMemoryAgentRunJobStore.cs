using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.InMemory;

/// <summary>
/// In-memory durable job store for tests, demos, and lightweight hosts.
/// </summary>
public sealed partial class InMemoryAgentRunJobStore : IAgentRunJobStore
{
    private readonly ConcurrentDictionary<string, AgentRunJobDescriptor> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PersistedJobResult> _results = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentRunJobPayload> _payloads = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<bool> CreateAsync(
        AgentRunJobDescriptor job,
        AgentRunJobPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(payload);
        ValidateCreation(job, payload);
        lock (_gate)
        {
            if (_jobs.ContainsKey(job.JobId))
            {
                return Task.FromResult(false);
            }

            _payloads[job.JobId] = payload;
            _jobs[job.JobId] = job;
            return Task.FromResult(true);
        }
    }

    public Task<AgentRunJobDescriptor?> GetAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _jobs.TryGetValue(jobId, out AgentRunJobDescriptor? job);
            return Task.FromResult(job);
        }
    }

    public Task<IReadOnlyList<AgentRunJobDescriptor>> QueryAsync(
        AgentRunJobQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Take <= 0)
        {
            return Task.FromResult<IReadOnlyList<AgentRunJobDescriptor>>(Array.Empty<AgentRunJobDescriptor>());
        }

        lock (_gate)
        {
            int take = Math.Min(query.Take, 1000);
            IReadOnlyList<AgentRunJobDescriptor> result = _jobs.Values
                .Where(job => MatchesQuery(job, query))
                .OrderByDescending(job => job.CreatedAtUtc)
                .ThenBy(job => job.JobId, StringComparer.Ordinal)
                .Take(take)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<AgentRunJobPayload?> GetPayloadAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _payloads.TryGetValue(jobId, out AgentRunJobPayload? payload);
            return Task.FromResult(payload);
        }
    }

    public Task<AgentRunJobDescriptor?> TryAcquireAsync(
        string jobId,
        string ownerId,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ValidateAcquire(ownerId, leaseDuration);
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out AgentRunJobDescriptor? job) ||
                !CanAcquire(job, nowUtc))
            {
                return Task.FromResult<AgentRunJobDescriptor?>(null);
            }

            int attempt = checked(job.Attempt + 1);
            AgentRunJobDescriptor acquired = job with
            {
                Status = AgentRunJobStatus.Running,
                StartedAtUtc = job.StartedAtUtc ?? nowUtc,
                CompletedAtUtc = null,
                OwnerId = ownerId,
                LeaseUntilUtc = nowUtc.Add(leaseDuration),
                HeartbeatAtUtc = nowUtc,
                NextAttemptAtUtc = null,
                Attempt = attempt
            };
            _jobs[jobId] = acquired;
            return Task.FromResult<AgentRunJobDescriptor?>(acquired);
        }
    }

    public Task<AgentRunJobDescriptor> RenewLeaseAsync(
        AgentRunJobLeaseIdentity lease,
        TimeSpan leaseDuration,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ValidateLease(lease, leaseDuration);
        lock (_gate)
        {
            if (!_jobs.TryGetValue(lease.JobId, out AgentRunJobDescriptor? job))
            {
                throw new AgentRunJobLeaseOwnershipLostException(
                    lease,
                    $"Agent run job '{lease.JobId}' was not found.");
            }

            if (!HasCurrentUnexpiredLease(job, lease, nowUtc))
            {
                throw new AgentRunJobLeaseOwnershipLostException(
                    lease,
                    $"Agent run job lease '{lease.JobId}/{lease.Attempt}/{lease.OwnerId}' is stale or expired.");
            }

            AgentRunJobDescriptor renewed = job with
            {
                LeaseUntilUtc = nowUtc.Add(leaseDuration),
                HeartbeatAtUtc = nowUtc
            };
            _jobs[lease.JobId] = renewed;
            return Task.FromResult(renewed);
        }
    }

    public Task<AgentRunJobDescriptor?> TryFinalizeAttemptAsync(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(finalJob);
        ValidateFinalization(lease, finalJob, result);

        lock (_gate)
        {
            if (!_jobs.TryGetValue(lease.JobId, out AgentRunJobDescriptor? current) ||
                !HasSameJobIdentity(current, finalJob) ||
                !HasCurrentUnexpiredLease(current, lease, nowUtc))
            {
                return Task.FromResult<AgentRunJobDescriptor?>(null);
            }

            AgentRunJobDescriptor published = NormalizeFinalJob(lease, finalJob);
            if (result is not null)
            {
                _results[lease.JobId] = new PersistedJobResult(lease, result);
            }
            else
            {
                _results.TryRemove(lease.JobId, out _);
            }

            _jobs[lease.JobId] = published;
            return Task.FromResult<AgentRunJobDescriptor?>(published);
        }
    }

    public Task<AgentRunJobDescriptor?> TryRecoverAsync(
        AgentRunJobDescriptor observedExpiredJob,
        AgentRunJobDescriptor recoveredJob,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observedExpiredJob);
        ArgumentNullException.ThrowIfNull(recoveredJob);
        ValidateRecovery(observedExpiredJob, recoveredJob);

        lock (_gate)
        {
            if (!_jobs.TryGetValue(observedExpiredJob.JobId, out AgentRunJobDescriptor? current) ||
                !MatchesSnapshot(current, observedExpiredJob) ||
                !IsExecutable(current.Status) ||
                current.LeaseUntilUtc is null ||
                current.LeaseUntilUtc > nowUtc)
            {
                return Task.FromResult<AgentRunJobDescriptor?>(null);
            }

            _results.TryRemove(current.JobId, out _);
            _jobs[current.JobId] = recoveredJob;
            return Task.FromResult<AgentRunJobDescriptor?>(recoveredJob);
        }
    }

    public Task<AgentRunJobDescriptor?> TryRequestControlAsync(
        AgentRunJobDescriptor observedJob,
        AgentRunJobDescriptor requestedJob,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observedJob);
        ArgumentNullException.ThrowIfNull(requestedJob);
        ValidateControlRequest(observedJob, requestedJob);

        lock (_gate)
        {
            if (!_jobs.TryGetValue(observedJob.JobId, out AgentRunJobDescriptor? current) ||
                !MatchesSnapshot(current, observedJob) ||
                !HasActiveControlLease(current, DateTimeOffset.UtcNow))
            {
                return Task.FromResult<AgentRunJobDescriptor?>(null);
            }

            _jobs[current.JobId] = requestedJob;
            return Task.FromResult<AgentRunJobDescriptor?>(requestedJob);
        }
    }

    public Task<AgentRunResult?> GetResultAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out AgentRunJobDescriptor? job) ||
                !IsPublished(job.Status) ||
                !_results.TryGetValue(jobId, out PersistedJobResult? persisted) ||
                !ResultMatches(job, persisted.Lease))
            {
                return Task.FromResult<AgentRunResult?>(null);
            }

            return Task.FromResult<AgentRunResult?>(persisted.Result);
        }
    }

    private static bool MatchesQuery(AgentRunJobDescriptor job, AgentRunJobQuery query)
    {
        return Matches(job.SessionId, query.SessionId) &&
               Matches(job.ThreadId, query.ThreadId) &&
               Matches(job.AgentId, query.AgentId) &&
               (query.Status is null || job.Status == query.Status) &&
               (query.FromUtc is null || job.CreatedAtUtc >= query.FromUtc) &&
               (query.ToUtc is null || job.CreatedAtUtc <= query.ToUtc);
    }

    private static bool CanAcquire(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        if (job.Status == AgentRunJobStatus.Queued)
        {
            return job.OwnerId is null || job.LeaseUntilUtc is null || job.LeaseUntilUtc <= nowUtc;
        }

        return IsExecutable(job.Status) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc <= nowUtc;
    }

    private static bool IsExecutable(AgentRunJobStatus status)
    {
        return status is AgentRunJobStatus.Running
            or AgentRunJobStatus.CancelRequested
            or AgentRunJobStatus.SuspendRequested;
    }

    private static bool IsPublished(AgentRunJobStatus status)
    {
        return status is AgentRunJobStatus.WaitingForApproval
            or AgentRunJobStatus.Completed
            or AgentRunJobStatus.Failed
            or AgentRunJobStatus.Cancelled
            or AgentRunJobStatus.Suspended;
    }

    private static bool HasCurrentUnexpiredLease(
        AgentRunJobDescriptor job,
        AgentRunJobLeaseIdentity lease,
        DateTimeOffset nowUtc)
    {
        return IsExecutable(job.Status) &&
               string.Equals(job.JobId, lease.JobId, StringComparison.Ordinal) &&
               job.Attempt == lease.Attempt &&
               string.Equals(job.OwnerId, lease.OwnerId, StringComparison.Ordinal) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static bool HasActiveControlLease(AgentRunJobDescriptor job, DateTimeOffset nowUtc)
    {
        return job.Status == AgentRunJobStatus.Running &&
               job.Attempt > 0 &&
               !string.IsNullOrWhiteSpace(job.OwnerId) &&
               job.LeaseUntilUtc is not null &&
               job.LeaseUntilUtc > nowUtc;
    }

    private static bool MatchesSnapshot(AgentRunJobDescriptor current, AgentRunJobDescriptor observed)
    {
        return HasSameJobIdentity(current, observed) &&
               current.Status == observed.Status &&
               current.StartedAtUtc == observed.StartedAtUtc &&
               current.CompletedAtUtc == observed.CompletedAtUtc &&
               string.Equals(current.Error, observed.Error, StringComparison.Ordinal) &&
               SameMetadata(current.Metadata, observed.Metadata) &&
               string.Equals(current.OwnerId, observed.OwnerId, StringComparison.Ordinal) &&
               current.LeaseUntilUtc == observed.LeaseUntilUtc &&
               current.HeartbeatAtUtc == observed.HeartbeatAtUtc &&
               current.NextAttemptAtUtc == observed.NextAttemptAtUtc;
    }

    private static bool SameMetadata(
        IReadOnlyDictionary<string, string>? current,
        IReadOnlyDictionary<string, string>? observed)
    {
        if (ReferenceEquals(current, observed))
        {
            return true;
        }

        if (current is null || observed is null || current.Count != observed.Count)
        {
            return false;
        }

        return current.All(pair => observed.Any(candidate =>
            string.Equals(pair.Key, candidate.Key, StringComparison.Ordinal) &&
            string.Equals(pair.Value, candidate.Value, StringComparison.Ordinal)));
    }

    private static bool ResultMatches(AgentRunJobDescriptor job, AgentRunJobLeaseIdentity lease)
    {
        return string.Equals(job.JobId, lease.JobId, StringComparison.Ordinal) &&
               job.Attempt == lease.Attempt &&
               string.Equals(job.OwnerId, lease.OwnerId, StringComparison.Ordinal);
    }

    private static void ValidateAcquire(string ownerId, TimeSpan leaseDuration)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ArgumentException("Lease owner cannot be empty.", nameof(ownerId));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        }
    }

    private static void ValidateCreation(AgentRunJobDescriptor job, AgentRunJobPayload payload)
    {
        bool requestMatches = payload.Kind switch
        {
            AgentRunJobKind.Run => payload.RunRequest is not null &&
                payload.ApprovalResumeRequest is null &&
                payload.RunRequest.SessionId == job.SessionId &&
                payload.RunRequest.ThreadId == job.ThreadId,
            AgentRunJobKind.ResumeApproval => payload.ApprovalResumeRequest is not null &&
                payload.RunRequest is null &&
                payload.ApprovalResumeRequest.SessionId == job.SessionId &&
                payload.ApprovalResumeRequest.ThreadId == job.ThreadId,
            _ => false
        };
        if (string.IsNullOrWhiteSpace(job.JobId) ||
            string.IsNullOrWhiteSpace(payload.JobId) ||
            !string.Equals(payload.JobId, job.JobId, StringComparison.Ordinal) ||
            payload.Kind != job.Kind ||
            payload.Agent.AgentId != job.AgentId ||
            !requestMatches)
        {
            throw new ArgumentException("Job descriptor and executable payload identities do not match.", nameof(payload));
        }
    }

    private static void ValidateLease(AgentRunJobLeaseIdentity lease, TimeSpan leaseDuration)
    {
        ValidateAcquire(lease.OwnerId, leaseDuration);
        if (string.IsNullOrWhiteSpace(lease.JobId) || lease.Attempt <= 0)
        {
            throw new ArgumentException("Lease identity must contain a job id and positive attempt.", nameof(lease));
        }
    }

    private static void ValidateFinalization(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob,
        AgentRunResult? result)
    {
        ValidateLease(lease, TimeSpan.FromTicks(1));
        if (!string.Equals(finalJob.JobId, lease.JobId, StringComparison.Ordinal) || finalJob.Attempt != lease.Attempt)
        {
            throw new ArgumentException("The final descriptor must identify the fenced attempt.", nameof(finalJob));
        }

        if (finalJob.Status != AgentRunJobStatus.Queued && !IsPublished(finalJob.Status))
        {
            throw new ArgumentException("The final descriptor must publish or requeue the attempt.", nameof(finalJob));
        }

        if (result is not null && !IsPublished(finalJob.Status))
        {
            throw new ArgumentException("A result cannot be published for a queued attempt.", nameof(result));
        }
    }

    private static AgentRunJobDescriptor NormalizeFinalJob(
        AgentRunJobLeaseIdentity lease,
        AgentRunJobDescriptor finalJob)
    {
        return finalJob.Status == AgentRunJobStatus.Queued
            ? finalJob with { OwnerId = null, LeaseUntilUtc = null, HeartbeatAtUtc = null }
            : finalJob with { OwnerId = lease.OwnerId, LeaseUntilUtc = null };
    }

    private static void ValidateRecovery(AgentRunJobDescriptor observed, AgentRunJobDescriptor recovered)
    {
        if (!HasSameJobIdentity(observed, recovered) ||
            recovered.Status is not (AgentRunJobStatus.Queued or AgentRunJobStatus.Failed) ||
            recovered.OwnerId is not null ||
            recovered.LeaseUntilUtc is not null ||
            recovered.HeartbeatAtUtc is not null)
        {
            throw new ArgumentException("Recovery must preserve the observed attempt and transition it to Queued or Failed.", nameof(recovered));
        }
    }

    private static void ValidateControlRequest(AgentRunJobDescriptor observed, AgentRunJobDescriptor requested)
    {
        if (!HasActiveControlLease(observed, DateTimeOffset.UtcNow) ||
            !HasSameJobIdentity(observed, requested) ||
            requested.Status is not (AgentRunJobStatus.CancelRequested or AgentRunJobStatus.SuspendRequested) ||
            !string.Equals(requested.OwnerId, observed.OwnerId, StringComparison.Ordinal) ||
            requested.LeaseUntilUtc != observed.LeaseUntilUtc ||
            requested.HeartbeatAtUtc != observed.HeartbeatAtUtc)
        {
            throw new ArgumentException("Control transition requires an active running lease, must preserve the observed attempt, and must request cancel or suspend.", nameof(requested));
        }
    }

    private static bool HasSameJobIdentity(AgentRunJobDescriptor first, AgentRunJobDescriptor second)
    {
        return string.Equals(first.JobId, second.JobId, StringComparison.Ordinal) &&
               first.Kind == second.Kind &&
               first.AgentId == second.AgentId &&
               first.SessionId == second.SessionId &&
               first.ThreadId == second.ThreadId &&
               first.CreatedAtUtc == second.CreatedAtUtc &&
               first.Attempt == second.Attempt;
    }

    private static bool Matches(string? actual, string? expected)
    {
        return string.IsNullOrWhiteSpace(expected) ||
               (actual is not null && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record PersistedJobResult(
        AgentRunJobLeaseIdentity Lease,
        AgentRunResult Result);
}
