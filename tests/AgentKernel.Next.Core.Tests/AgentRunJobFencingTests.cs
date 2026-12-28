using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentRunJobFencingTests
{
    [Fact]
    public async Task InMemoryStore_FencesStaleAttemptsAndPublishesOnlyCurrentResult()
    {
        InMemoryAgentRunJobStore store = new();
        await AssertFencingScenarioAsync(store, store, "memory");
    }

    [Fact]
    public async Task InMemoryStore_ConcurrentFinalizationPublishesExactlyOnce()
    {
        InMemoryAgentRunJobStore store = new();
        await AssertConcurrentCreationAsync(store, store, "memory-create");
        await AssertConcurrentFinalizationAsync(store, store, "memory-concurrent");
    }

    [Fact]
    public async Task InMemoryStore_RecoveryUsesObservedLeaseSnapshot()
    {
        InMemoryAgentRunJobStore store = new();
        await AssertRecoveryCasAsync(store, store, "memory-recovery");
    }

    [Fact]
    public async Task FileSystemStore_TwoInstancesFencePersistAndPublishExactlyOnce()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore first = new(root);
            FileSystemAgentStore second = new(root);
            await AssertConcurrentCreationAsync(first, second, "fs-create");
            await AssertFencingScenarioAsync(first, second, "fs");
            await AssertConcurrentFinalizationAsync(first, second, "fs-concurrent");
            await AssertRecoveryCasAsync(first, second, "fs-recovery");

            FileSystemAgentStore reopened = new(root);
            AgentRunResult? persisted = await reopened.GetResultAsync("fs-job");
            Assert.Equal("current", persisted?.AssistantMessage?.GetPrimaryText());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task SqliteStore_TwoInstancesFenceAndCommitResultWithDescriptor()
    {
        string root = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(root, "fencing.db");
            SqliteAgentStore first = new(databasePath);
            SqliteAgentStore second = new(databasePath);
            await AssertConcurrentCreationAsync(first, second, "sqlite-create");
            await AssertFencingScenarioAsync(first, second, "sqlite");
            await AssertConcurrentFinalizationAsync(first, second, "sqlite-concurrent");
            await AssertRecoveryCasAsync(first, second, "sqlite-recovery");

            SqliteAgentStore reopened = new(databasePath);
            AgentRunResult? persisted = await reopened.GetResultAsync("sqlite-job");
            Assert.Equal("current", persisted?.AssistantMessage?.GetPrimaryText());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task SqliteStore_AdditiveMigrationBackfillsJobFenceAndHidesLegacyUnstampedResult()
    {
        string root = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(root, "legacy.db");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentRunJobDescriptor legacy = CreateQueuedJob("legacy-job") with
            {
                Status = AgentRunJobStatus.Running,
                StartedAtUtc = now.AddMinutes(-5),
                OwnerId = "legacy-owner",
                LeaseUntilUtc = now.AddMinutes(-1),
                HeartbeatAtUtc = now.AddMinutes(-2),
                Attempt = 4
            };
            AgentRunResult legacyResult = CreateResult(legacy, "legacy-result");

            string directConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false
            }.ToString();
            await using (SqliteConnection connection = new(directConnectionString))
            {
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText =
                    """
                    CREATE TABLE run_jobs (
                        job_id TEXT PRIMARY KEY,
                        kind INTEGER NOT NULL,
                        status INTEGER NOT NULL,
                        agent_id TEXT NOT NULL,
                        session_id TEXT NOT NULL,
                        thread_id TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL,
                        lease_until_utc TEXT NULL,
                        next_attempt_at_utc TEXT NULL,
                        json TEXT NOT NULL);
                    CREATE TABLE run_job_results (job_id TEXT PRIMARY KEY, json TEXT NOT NULL);
                    INSERT INTO run_jobs (
                        job_id, kind, status, agent_id, session_id, thread_id,
                        created_at_utc, lease_until_utc, next_attempt_at_utc, json)
                    VALUES (
                        $job_id, $kind, $status, $agent_id, $session_id, $thread_id,
                        $created_at_utc, $lease_until_utc, NULL, $job_json);
                    INSERT INTO run_job_results (job_id, json) VALUES ($job_id, $result_json);
                    """;
                command.Parameters.AddWithValue("$job_id", legacy.JobId);
                command.Parameters.AddWithValue("$kind", (int)legacy.Kind);
                command.Parameters.AddWithValue("$status", (int)legacy.Status);
                command.Parameters.AddWithValue("$agent_id", legacy.AgentId);
                command.Parameters.AddWithValue("$session_id", legacy.SessionId);
                command.Parameters.AddWithValue("$thread_id", legacy.ThreadId);
                command.Parameters.AddWithValue("$created_at_utc", legacy.CreatedAtUtc.ToUniversalTime().ToString("O"));
                command.Parameters.AddWithValue("$lease_until_utc", legacy.LeaseUntilUtc!.Value.ToUniversalTime().ToString("O"));
                command.Parameters.AddWithValue("$job_json", JsonSerializer.Serialize(legacy));
                command.Parameters.AddWithValue("$result_json", JsonSerializer.Serialize(legacyResult));
                await command.ExecuteNonQueryAsync();
            }

            SqliteAgentStore[] migratedStores = await Task.WhenAll(
                Enumerable.Range(0, 4)
                    .Select(_ => Task.Run(() => new SqliteAgentStore(databasePath))));
            SqliteAgentStore migrated = migratedStores[0];
            Assert.Null(await migrated.GetResultAsync(legacy.JobId));

            AgentRunJobDescriptor reacquired = Assert.IsType<AgentRunJobDescriptor>(
                await migrated.TryAcquireAsync(
                    legacy.JobId,
                    "new-owner",
                    TimeSpan.FromMinutes(1),
                    now));
            Assert.Equal(5, reacquired.Attempt);
            Assert.Equal("new-owner", reacquired.OwnerId);

            await using (SqliteConnection verify = new(directConnectionString))
            {
                await verify.OpenAsync();
                Assert.Contains("owner_id", await ReadColumnNamesAsync(verify, "run_jobs"));
                Assert.Contains("attempt", await ReadColumnNamesAsync(verify, "run_jobs"));
                Assert.Contains("heartbeat_at_utc", await ReadColumnNamesAsync(verify, "run_jobs"));
                Assert.Contains("owner_id", await ReadColumnNamesAsync(verify, "run_job_results"));
                Assert.Contains("attempt", await ReadColumnNamesAsync(verify, "run_job_results"));
            }
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void LeaseIdentity_FromDescriptorRejectsBlankJobId()
    {
        AgentRunJobDescriptor invalid = CreateQueuedJob(" ") with
        {
            Status = AgentRunJobStatus.Running,
            OwnerId = "owner",
            Attempt = 1
        };

        Assert.Throws<ArgumentException>(() => AgentRunJobLeaseIdentity.FromDescriptor(invalid));
    }

    private static async Task AssertFencingScenarioAsync(
        IAgentRunJobStore first,
        IAgentRunJobStore second,
        string prefix)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor blankJob = CreateQueuedJob(" ");
        await Assert.ThrowsAsync<ArgumentException>(() => first.CreateAsync(
            blankJob,
            CreatePayload(blankJob, "blank")));
        Assert.Null(await first.GetAsync(blankJob.JobId));
        Assert.Null(await first.GetPayloadAsync(blankJob.JobId));

        AgentRunJobDescriptor job = CreateQueuedJob($"{prefix}-job");
        string caseVariantJobId = job.JobId.ToUpperInvariant();
        AgentRunJobPayload originalPayload = CreatePayload(job, "original");
        await Assert.ThrowsAsync<ArgumentException>(() => first.CreateAsync(
            job,
            originalPayload with { JobId = caseVariantJobId }));
        Assert.Null(await first.GetAsync(job.JobId));
        Assert.Null(await first.GetPayloadAsync(job.JobId));
        await Assert.ThrowsAsync<ArgumentException>(() => first.CreateAsync(
            job,
            originalPayload with { JobId = $"{job.JobId}-mismatch" }));
        Assert.Null(await first.GetAsync(job.JobId));
        Assert.True(await first.CreateAsync(job, originalPayload));
        Assert.Null(await first.GetAsync(caseVariantJobId));
        Assert.Null(await first.GetPayloadAsync(caseVariantJobId));
        Assert.Null(await first.TryAcquireAsync(
            caseVariantJobId,
            "case-variant-owner",
            TimeSpan.FromMinutes(1),
            now));
        await Assert.ThrowsAsync<ArgumentException>(() => first.TryRequestControlAsync(
            job,
            job with { Status = AgentRunJobStatus.CancelRequested }));
        Assert.Equal(AgentRunJobStatus.Queued, (await first.GetAsync(job.JobId))?.Status);
        Assert.False(await second.CreateAsync(job, CreatePayload(job, "replacement")));
        Assert.Equal("original", (await second.GetPayloadAsync(job.JobId))?.RunRequest?.UserMessage.GetPrimaryText());

        AgentRunJobDescriptor expiredControl = CreateQueuedJob($"{prefix}-expired-control") with
        {
            Status = AgentRunJobStatus.Running,
            StartedAtUtc = now.AddMinutes(-5),
            OwnerId = "expired-control-owner",
            LeaseUntilUtc = now.AddMinutes(-1),
            HeartbeatAtUtc = now.AddMinutes(-2),
            Attempt = 1
        };
        Assert.True(await first.CreateAsync(expiredControl, CreatePayload(expiredControl)));
        await Assert.ThrowsAsync<ArgumentException>(() => first.TryRequestControlAsync(
            expiredControl,
            expiredControl with { Status = AgentRunJobStatus.SuspendRequested }));
        Assert.Equal(AgentRunJobStatus.Running, (await first.GetAsync(expiredControl.JobId))?.Status);

        AgentRunJobDescriptor attemptA = Assert.IsType<AgentRunJobDescriptor>(
            await first.TryAcquireAsync(job.JobId, "owner-a", TimeSpan.FromMinutes(1), now));
        Assert.Equal(AgentRunJobStatus.Running, attemptA.Status);
        Assert.Equal(1, attemptA.Attempt);
        Assert.Null(await second.TryAcquireAsync(
            job.JobId,
            "owner-a",
            TimeSpan.FromMinutes(1),
            now.AddSeconds(10)));

        AgentRunJobDescriptor sameOwnerNewGeneration = Assert.IsType<AgentRunJobDescriptor>(
            await second.TryAcquireAsync(
                job.JobId,
                "owner-a",
                TimeSpan.FromMinutes(1),
                now.AddMinutes(2)));
        Assert.Equal(2, sameOwnerNewGeneration.Attempt);

        AgentRunJobDescriptor attemptB = Assert.IsType<AgentRunJobDescriptor>(
            await first.TryAcquireAsync(
                job.JobId,
                "owner-b",
                TimeSpan.FromMinutes(1),
                now.AddMinutes(4)));
        Assert.Equal(3, attemptB.Attempt);
        AgentRunJobLeaseIdentity staleLease = AgentRunJobLeaseIdentity.FromDescriptor(attemptA);
        AgentRunJobLeaseIdentity currentLease = AgentRunJobLeaseIdentity.FromDescriptor(attemptB);

        AgentRunJobDescriptor caseVariantAttempt = attemptB with { JobId = caseVariantJobId };
        await Assert.ThrowsAsync<ArgumentException>(() => first.TryRequestControlAsync(
            attemptB,
            caseVariantAttempt with { Status = AgentRunJobStatus.CancelRequested }));
        Assert.Null(await first.TryRequestControlAsync(
            caseVariantAttempt,
            caseVariantAttempt with { Status = AgentRunJobStatus.CancelRequested }));

        AgentRunJobDescriptor? controlRequested = await second.TryRequestControlAsync(
            attemptB,
            attemptB with { Status = AgentRunJobStatus.CancelRequested });
        Assert.Equal(AgentRunJobStatus.CancelRequested, controlRequested?.Status);

        AgentRunJobLeaseIdentity caseVariantLease = currentLease with { JobId = caseVariantJobId };
        await Assert.ThrowsAsync<AgentRunJobLeaseOwnershipLostException>(() => first.RenewLeaseAsync(
            caseVariantLease,
            TimeSpan.FromMinutes(1),
            now.AddMinutes(4).AddSeconds(1)));
        AgentRunJobDescriptor caseVariantFinal = caseVariantAttempt with
        {
            Status = AgentRunJobStatus.Completed,
            CompletedAtUtc = now.AddMinutes(4).AddSeconds(2)
        };
        await Assert.ThrowsAsync<ArgumentException>(() => first.TryFinalizeAttemptAsync(
            currentLease,
            caseVariantFinal,
            CreateResult(attemptB, "case-mutated-final"),
            now.AddMinutes(4).AddSeconds(2)));
        Assert.Null(await first.TryFinalizeAttemptAsync(
            caseVariantLease,
            caseVariantFinal,
            CreateResult(attemptB, "case-mutated-lease-and-final"),
            now.AddMinutes(4).AddSeconds(3)));
        Assert.Null(await first.GetAsync(caseVariantJobId));
        Assert.Equal(AgentRunJobStatus.CancelRequested, (await first.GetAsync(job.JobId))?.Status);

        await Assert.ThrowsAsync<AgentRunJobLeaseOwnershipLostException>(() => first.RenewLeaseAsync(
            staleLease,
            TimeSpan.FromMinutes(1),
            now.AddMinutes(4).AddSeconds(5)));

        AgentRunJobDescriptor staleComplete = attemptA with
        {
            Status = AgentRunJobStatus.Completed,
            CompletedAtUtc = now.AddMinutes(4).AddSeconds(5)
        };
        Assert.Null(await first.TryFinalizeAttemptAsync(
            staleLease,
            staleComplete,
            CreateResult(attemptA, "stale"),
            now.AddMinutes(4).AddSeconds(5)));
        Assert.Null(await first.GetResultAsync(job.JobId));

        AgentRunJobDescriptor staleFailed = staleComplete with
        {
            Status = AgentRunJobStatus.Failed,
            Error = "stale failure"
        };
        Assert.Null(await first.TryFinalizeAttemptAsync(
            staleLease,
            staleFailed,
            result: null,
            now.AddMinutes(4).AddSeconds(6)));
        AgentRunJobDescriptor staleRetry = staleFailed with
        {
            Status = AgentRunJobStatus.Queued,
            CompletedAtUtc = null,
            NextAttemptAtUtc = now.AddMinutes(5)
        };
        Assert.Null(await first.TryFinalizeAttemptAsync(
            staleLease,
            staleRetry,
            result: null,
            now.AddMinutes(4).AddSeconds(7)));

        AgentRunJobLeaseIdentity wrongAttempt = currentLease with { Attempt = currentLease.Attempt - 1 };
        Assert.Null(await first.TryFinalizeAttemptAsync(
            wrongAttempt,
            attemptB with { Status = AgentRunJobStatus.Failed, Attempt = wrongAttempt.Attempt },
            result: null,
            now.AddMinutes(4).AddSeconds(8)));
        AgentRunJobLeaseIdentity wrongOwner = currentLease with { OwnerId = "owner-c" };
        Assert.Null(await first.TryFinalizeAttemptAsync(
            wrongOwner,
            attemptB with { Status = AgentRunJobStatus.Failed },
            result: null,
            now.AddMinutes(4).AddSeconds(9)));

        AgentRunJobDescriptor renewed = await second.RenewLeaseAsync(
            currentLease,
            TimeSpan.FromMinutes(2),
            now.AddMinutes(4).AddSeconds(10));
        Assert.True(renewed.LeaseUntilUtc > attemptB.LeaseUntilUtc);
        Assert.Equal(AgentRunJobStatus.CancelRequested, renewed.Status);
        AgentRunJobDescriptor? completed = await second.TryFinalizeAttemptAsync(
            currentLease,
            renewed with
            {
                Status = AgentRunJobStatus.Completed,
                CompletedAtUtc = now.AddMinutes(4).AddSeconds(20)
            },
            CreateResult(job, "current"),
            now.AddMinutes(4).AddSeconds(20));
        Assert.NotNull(completed);
        Assert.Equal(currentLease.Attempt, completed.Attempt);
        Assert.Equal(currentLease.OwnerId, completed.OwnerId);
        Assert.Equal("current", (await first.GetResultAsync(job.JobId))?.AssistantMessage?.GetPrimaryText());
        Assert.Null(await first.GetResultAsync(caseVariantJobId));
    }

    private static async Task AssertConcurrentFinalizationAsync(
        IAgentRunJobStore first,
        IAgentRunJobStore second,
        string jobId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor job = CreateQueuedJob(jobId);
        Assert.True(await first.CreateAsync(job, CreatePayload(job)));
        AgentRunJobDescriptor acquired = Assert.IsType<AgentRunJobDescriptor>(
            await first.TryAcquireAsync(job.JobId, "race-owner", TimeSpan.FromMinutes(5), now));
        AgentRunJobLeaseIdentity lease = AgentRunJobLeaseIdentity.FromDescriptor(acquired);
        AgentRunJobDescriptor final = acquired with
        {
            Status = AgentRunJobStatus.Completed,
            CompletedAtUtc = now.AddSeconds(1)
        };

        Task<AgentRunJobDescriptor?> firstFinalization = first.TryFinalizeAttemptAsync(
            lease, final, CreateResult(job, "first"), now.AddSeconds(1));
        Task<AgentRunJobDescriptor?> secondFinalization = second.TryFinalizeAttemptAsync(
            lease, final, CreateResult(job, "second"), now.AddSeconds(1));
        AgentRunJobDescriptor?[] finalizations = await Task.WhenAll(firstFinalization, secondFinalization);

        Assert.Single(finalizations, value => value is not null);
        AgentRunResult? result = await first.GetResultAsync(job.JobId);
        Assert.Contains(result?.AssistantMessage?.GetPrimaryText(), new[] { "first", "second" });
        Assert.Equal(AgentRunJobStatus.Completed, (await second.GetAsync(job.JobId))?.Status);
    }

    private static async Task AssertConcurrentCreationAsync(
        IAgentRunJobStore first,
        IAgentRunJobStore second,
        string jobId)
    {
        AgentRunJobDescriptor job = CreateQueuedJob(jobId);
        AgentRunJobPayload firstPayload = CreatePayload(job, "creator-first");
        AgentRunJobPayload secondPayload = CreatePayload(job, "creator-second");
        bool[] created = await Task.WhenAll(
            first.CreateAsync(job, firstPayload),
            second.CreateAsync(job, secondPayload));

        Assert.Single(created, value => value);
        AgentRunJobDescriptor? storedJob = await second.GetAsync(job.JobId);
        AgentRunJobPayload? storedPayload = await first.GetPayloadAsync(job.JobId);
        Assert.NotNull(storedJob);
        Assert.NotNull(storedPayload);
        Assert.Equal(
            created[0] ? "creator-first" : "creator-second",
            storedPayload.RunRequest?.UserMessage.GetPrimaryText());
    }

    private static async Task AssertRecoveryCasAsync(
        IAgentRunJobStore first,
        IAgentRunJobStore second,
        string jobId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRunJobDescriptor expired = CreateQueuedJob(jobId) with
        {
            Status = AgentRunJobStatus.Running,
            StartedAtUtc = now.AddMinutes(-3),
            OwnerId = "expired-owner",
            LeaseUntilUtc = now.AddMinutes(-1),
            HeartbeatAtUtc = now.AddMinutes(-2),
            Attempt = 1
        };
        Assert.True(await first.CreateAsync(expired, CreatePayload(expired)));
        AgentRunJobDescriptor observed = Assert.IsType<AgentRunJobDescriptor>(await first.GetAsync(jobId));
        AgentRunJobDescriptor reacquired = Assert.IsType<AgentRunJobDescriptor>(
            await second.TryAcquireAsync(jobId, "recovery-winner", TimeSpan.FromMinutes(5), now));

        AgentRunJobDescriptor recoveryCandidate = observed with
        {
            Status = AgentRunJobStatus.Queued,
            StartedAtUtc = null,
            OwnerId = null,
            LeaseUntilUtc = null,
            HeartbeatAtUtc = null
        };
        string caseVariantJobId = observed.JobId.ToUpperInvariant();
        AgentRunJobDescriptor caseVariantObserved = observed with { JobId = caseVariantJobId };
        AgentRunJobDescriptor caseVariantRecovery = recoveryCandidate with { JobId = caseVariantJobId };
        await Assert.ThrowsAsync<ArgumentException>(() => first.TryRecoverAsync(
            observed,
            caseVariantRecovery,
            now));
        Assert.Null(await first.TryRecoverAsync(
            caseVariantObserved,
            caseVariantRecovery,
            now));
        Assert.Null(await first.GetAsync(caseVariantJobId));
        Assert.Null(await first.TryRecoverAsync(observed, recoveryCandidate, now));
        AgentRunJobDescriptor current = Assert.IsType<AgentRunJobDescriptor>(await first.GetAsync(jobId));
        Assert.Equal(reacquired.Attempt, current.Attempt);
        Assert.Equal("recovery-winner", current.OwnerId);
        Assert.Equal(AgentRunJobStatus.Running, current.Status);

        AgentRunJobDescriptor recoverable = expired with
        {
            JobId = $"{jobId}-positive",
            ThreadId = $"thread-{jobId}-positive",
            Metadata = new Dictionary<string, string> { ["AuthoritativeKey"] = "value" }
        };
        Assert.True(await first.CreateAsync(recoverable, CreatePayload(recoverable)));
        AgentRunJobDescriptor caseInsensitiveObservation = recoverable with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["authoritativekey"] = "value"
            }
        };
        AgentRunJobDescriptor caseInsensitiveRecovery = caseInsensitiveObservation with
        {
            Status = AgentRunJobStatus.Queued,
            StartedAtUtc = null,
            OwnerId = null,
            LeaseUntilUtc = null,
            HeartbeatAtUtc = null
        };
        Assert.Null(await second.TryRecoverAsync(caseInsensitiveObservation, caseInsensitiveRecovery, now));

        AgentRunJobDescriptor fabricatedObservation = recoverable with
        {
            Error = "not-present-in-authoritative-state",
            Metadata = new Dictionary<string, string> { ["fabricated"] = "true" }
        };
        AgentRunJobDescriptor fabricatedRecovery = fabricatedObservation with
        {
            Status = AgentRunJobStatus.Queued,
            StartedAtUtc = null,
            OwnerId = null,
            LeaseUntilUtc = null,
            HeartbeatAtUtc = null
        };
        Assert.Null(await second.TryRecoverAsync(fabricatedObservation, fabricatedRecovery, now));
        AgentRunJobDescriptor stillAuthoritative = Assert.IsType<AgentRunJobDescriptor>(
            await first.GetAsync(recoverable.JobId));
        Assert.Equal(recoverable.Status, stillAuthoritative.Status);
        Assert.Equal(recoverable.Error, stillAuthoritative.Error);
        Assert.Equal("value", stillAuthoritative.Metadata?["AuthoritativeKey"]);

        AgentRunJobDescriptor positiveCandidate = recoverable with
        {
            Status = AgentRunJobStatus.Queued,
            StartedAtUtc = null,
            OwnerId = null,
            LeaseUntilUtc = null,
            HeartbeatAtUtc = null
        };
        AgentRunJobDescriptor? recovered = await second.TryRecoverAsync(recoverable, positiveCandidate, now);
        Assert.Equal(AgentRunJobStatus.Queued, recovered?.Status);
        Assert.Null(recovered?.OwnerId);
    }

    private static AgentRunJobDescriptor CreateQueuedJob(string jobId)
    {
        return new AgentRunJobDescriptor(
            jobId,
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            "agent-fencing",
            "session-fencing",
            $"thread-{jobId}",
            DateTimeOffset.UtcNow);
    }

    private static AgentRunResult CreateResult(AgentRunJobDescriptor job, string text)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SessionDescriptor session = new(job.SessionId, job.AgentId, now);
        ConversationThread thread = new(
            job.ThreadId,
            job.SessionId,
            job.AgentId,
            ConversationThreadStatus.Completed,
            now,
            now);
        return new AgentRunResult(
            session,
            thread,
            MultimodalMessageFactory.Text(MessageRole.Assistant, text),
            Array.Empty<ToolResult>(),
            null,
            null,
            true);
    }

    private static AgentRunJobPayload CreatePayload(AgentRunJobDescriptor job, string text = "execute")
    {
        return new AgentRunJobPayload(
            job.JobId,
            job.Kind,
            AgentProfile.CreateBasic(job.AgentId, "Fencing", "Fencing test agent."),
            RunRequest: new AgentRunRequest(
                job.SessionId,
                MultimodalMessageFactory.Text(MessageRole.User, text),
                job.ThreadId));
    }

    private static async Task<IReadOnlyList<string>> ReadColumnNamesAsync(
        SqliteConnection connection,
        string tableName)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName})";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<string> names = new();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agent-kernel-fencing-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        for (int attempt = 0; attempt < 10 && Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(25);
            }
        }
    }
}
