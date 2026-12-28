using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using Disposition = AgentKernel.Next.Abstractions.AgentDecisionValidationDisposition;
using IssueKind = AgentKernel.Next.Abstractions.AgentDecisionValidationIssueKind;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionRuntimeTests
{
    private static readonly AgentDecisionValidationProfile ValidationProfile = new("test-source-binding", "1");
    private static AgentDecisionRequest ValidatedRequest(int repairs = 0) =>
        Request() with { ValidationProfile = ValidationProfile, MaxRepairAttempts = repairs };

    private sealed class Validator(Func<AgentDecisionValidationContext, CancellationToken,
        Task<AgentDecisionValidationFeedback>> callback) : IAgentDecisionCandidateValidator
    {
        internal ConcurrentQueue<AgentDecisionValidationContext> Calls { get; } = new();

        public Task<AgentDecisionValidationFeedback> ValidateAsync(AgentDecisionValidationContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(context);
            return callback(context, cancellationToken);
        }
    }

    private static AgentDecisionValidationFeedback Feedback(Disposition disposition) =>
        new(disposition, disposition is Disposition.NeedsClarification or Disposition.Correctable
            ? [new(IssueKind.SourceNotBound, 0, 0)] : []);

    private static Validator Returning(Disposition disposition) =>
        new((_, _) => Task.FromResult(Feedback(disposition)));

    [Fact]
    public async Task Validation_LegacyRequestIgnoresConfiguredValidatorAndPreservesItsIdentity()
    {
        Validator validator = Returning(Disposition.Rejected);
        AgentDecisionRequest request = Request();
        await using Fixture ordinary = await Fixture.CreateAsync(Response(1));
        await using Fixture registered = await Fixture.CreateAsync(Response(1), validator: validator);
        AgentDecisionSnapshot old = Snapshot(await ordinary.Kernel.DecideAsync(request));
        AgentDecisionSnapshot current = Snapshot(await registered.Kernel.DecideAsync(request));

        Assert.Equal(old.RequestFingerprint, current.RequestFingerprint);
        Assert.Equal(old.DecisionId, current.DecisionId);
        Assert.Equal(AgentDecisionState.AwaitingHost, current.State);
        Assert.Null(current.Validation);
        Assert.Empty(validator.Calls);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await registered.Kernel.DecideAsync(ValidatedRequest())).Outcome);
        Assert.Single(registered.Model.Requests);
    }

    [Theory]
    [InlineData("unregistered")]
    [InlineData("wrong-version")]
    [InlineData("old-store")]
    [InlineData("privacy")]
    public async Task Validation_RequiredProfileCannotFallBackToLegacyHandoff(string condition)
    {
        Validator validator = Returning(Disposition.Ready);
        TestPolicy policy = new()
        {
            Review = review => condition != "privacy" || !HasReviewProperty(review, "ValidationProfile")
        };
        await using Fixture f = await Fixture.CreateAsync(Response(1), policy,
            store: condition == "old-store" ? new BoundaryFaultStore(committed: false) : null,
            validator: condition == "unregistered" ? null : validator);
        AgentDecisionRequest request = ValidatedRequest();
        if (condition == "wrong-version") request = request with { ValidationProfile = ValidationProfile with { RulesVersion = "2" } };

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        Assert.Equal(condition == "privacy" ? AgentDecisionOutcome.Denied : AgentDecisionOutcome.Unavailable, result.Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(validator.Calls);
        Assert.Empty(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(Disposition.Ready, AgentDecisionState.AwaitingHost, 0)]
    [InlineData(Disposition.Ready, AgentDecisionState.AwaitingHost, 2)]
    [InlineData(Disposition.Correctable, AgentDecisionState.Rejected, 2)]
    [InlineData(Disposition.NeedsClarification, AgentDecisionState.Rejected, 2)]
    [InlineData(Disposition.Rejected, AgentDecisionState.Rejected, 2)]
    [InlineData(Disposition.Unavailable, AgentDecisionState.Unknown, 2)]
    public async Task Validation_OnlyReadySealsTheWholeCandidate(Disposition disposition, AgentDecisionState expected,
        int numberOfActions)
    {
        Validator validator = Returning(disposition);
        TestPolicy policy = new();
        await using Fixture f = await Fixture.CreateAsync(Response(numberOfActions), policy, validator: validator);
        AgentDecisionRequest request = ValidatedRequest(disposition == Disposition.Correctable ? 0 : 1);
        AgentDecisionSnapshot result = Snapshot(await f.Kernel.DecideAsync(request));
        var context = Assert.Single(validator.Calls);
        Assert.Equal(request.Key, context.Key);
        Assert.Equal(result.DecisionId, context.DecisionId);
        Assert.Equal(result.RequestFingerprint, context.RequestFingerprint);
        Assert.Equal(request.ScopeSnapshotRef, context.ScopeSnapshotRef);
        Assert.Equal(expected, result.State);
        Assert.True(result.ProtocolClosed);
        Assert.Empty(result.HostReceipts);
        Assert.Equal(expected == AgentDecisionState.AwaitingHost, result.Candidate is not null);
        Assert.Equal(ValidationProfile, result.Validation!.Profile);
        var checkedCandidate = Assert.Single(result.Validation.Attempts);
        Assert.Equal(1, checkedCandidate.InvocationOrdinal);
        Assert.Equal(context.CandidateDigest, checkedCandidate.CandidateDigest);
        Assert.Equal(disposition, checkedCandidate.Disposition);
        Assert.Single(f.Model.Requests);
        if (disposition == Disposition.Ready)
        {
            policy.Authorize = (_, access) => access != AgentDecisionAccessKind.Resolve;
            Assert.Equal(AgentDecisionOutcome.Denied, (await f.Kernel.ResolveDecisionAsync(
                Resolution(result, "no-current-authority", []))).Outcome);
        }
        Assert.Empty((await f.Store.GetAsync(request.Key))!.HostReceipts);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("format", "correctable", false)]
    [InlineData("correctable", "format", false)]
    [InlineData("correctable", "correctable", false)]
    [InlineData("correctable", "ready", true)]
    public async Task Validation_FormatAndSemanticRepairShareOneChargeAndCannotReplaceOriginalInput(
        string first, string second, bool seals)
    {
        var scenarios = new[] { first, second };
        int call = 0;
        Validator validator = new((c, _) => Task.FromResult(Feedback(
            scenarios[c.InvocationOrdinal - 1] == "ready" ? Disposition.Ready : Disposition.Correctable)));
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
        {
            int index = call++;
            if (scenarios[index] != "format")
                return Task.FromResult(Response(1, "draft-" + index, "call-" + index));
            ToolCall[] invalid = [new("call-" + index, "kernel.propose_turn", "{}")];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: invalid), invalid));
        }, validator: validator);
        AgentDecisionRequest request = ValidatedRequest(repairs: 1);
        var snapshot = Snapshot(await f.Kernel.DecideAsync(request));
        Assert.Equal(seals ? AgentDecisionState.AwaitingHost : AgentDecisionState.Rejected, snapshot.State);
        Assert.Equal(2, snapshot.InvocationCount);
        Assert.Equal(2, snapshot.InvocationLimit);
        Assert.Equal(Enumerable.Range(1, 2).Where(n => scenarios[n - 1] != "format").ToArray(),
            snapshot.Validation!.Attempts.Select(a => a.InvocationOrdinal).ToArray());
        Assert.Equal(snapshot.Validation.Attempts.Count, validator.Calls.Count);
        foreach (var c in validator.Calls)
        {
            Assert.Equal(request.Key, c.Key);
            Assert.Equal(request.Input.MessageId, c.Input.MessageId);
            Assert.Equal(request.SourceParts.ToArray(), c.SourceParts.ToArray());
            Assert.Equal(snapshot.RequestFingerprint, c.RequestFingerprint);
            Assert.Equal(snapshot.DecisionId, c.DecisionId);
        }
        if (seals)
        {
            Assert.Contains("draft-1", Assert.Single(snapshot.Candidate!.Proposals).PayloadJson);
            Assert.Equal(2, snapshot.Validation.Attempts.Select(x => x.CandidateDigest).Distinct().Count());
        }
        else Assert.Null(snapshot.Candidate);
        var retry = Snapshot(await f.Kernel.DecideAsync(request));
        Assert.Equal(snapshot.Version, retry.Version);
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(snapshot.Validation.Attempts.Count, validator.Calls.Count);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("attempt")]
    [InlineData("repair-notice")]
    public async Task Validation_PrivacyCanVetoEachDisclosureWithoutASecondInvocation(string deniedAt)
    {
        TestPolicy policy = new() { Review = r => deniedAt switch
        {
            "candidate" => r.Candidate is null,
            "attempt" => !HasReviewProperty(r, "ValidationAttempt"),
            _ => !r.Messages.Any(m => m.Role == MessageRole.User && m.Name == "kernel")
        }};
        Validator validator = Returning(Disposition.Correctable);
        await using Fixture f = await Fixture.CreateAsync(Response(2), policy, validator: validator);
        var request = ValidatedRequest(1);
        var snapshot = Snapshot(await f.Kernel.DecideAsync(request));
        Assert.Equal(AgentDecisionState.Rejected, snapshot.State);
        Assert.Null(snapshot.Candidate);
        Assert.Single(f.Model.Requests);
        Assert.Equal(deniedAt == "candidate" ? 0 : 1, validator.Calls.Count);
        Assert.Equal(deniedAt == "repair-notice" ? 1 : 0, snapshot.Validation!.Attempts.Count);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Validation_UsesIssueCopyAcrossHostPrivacyCallbackAndCommitsOriginalCandidate()
    {
        AgentDecisionValidationIssue original = new(IssueKind.ConstraintMismatch, 0, 0);
        List<AgentDecisionValidationIssue> returned = [original];
        bool mutatedAfterReturn = false;
        TestPolicy policy = new() { Review = r =>
        {
            if (HasReviewProperty(r, "ValidationAttempt"))
            {
                returned.Clear();
                returned.Add(new(IssueKind.UnsupportedProposal, 999, 999));
                mutatedAfterReturn = true;
            }
            return true;
        }};
        Validator validator = new((ctx, _) =>
        {
            Assert.Single(ctx.Input.Parts.OfType<ImageMessagePart>()).Data[0] = 77;
            return Task.FromResult(ctx.InvocationOrdinal == 1
                ? new AgentDecisionValidationFeedback(Disposition.Correctable, returned)
                : Feedback(Disposition.Ready));
        });
        int counter = 0;
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
            Task.FromResult(Response(1, "original", "call-" + ++counter)), policy, validator: validator);
        byte[] bytes = [3, 4];
        AgentDecisionRequest request = ValidatedRequest(1) with
        {
            Input = new("image", MessageRole.User, [new TextMessagePart("input"), new ImageMessagePart("image/png", bytes)], Timestamp),
            SourceParts = [new("p0", 0, AgentDecisionSourceKind.UserInstruction),
                new("p1", 1, AgentDecisionSourceKind.UserAttachment)]
        };
        var snapshot = Snapshot(await f.Kernel.DecideAsync(request));
        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.True(mutatedAfterReturn);
        Assert.Equal(original, Assert.Single(snapshot.Validation!.Attempts[0].Issues));
        Assert.Equal(3, bytes[0]);
        Assert.Equal(2, f.Model.Requests.Count);
        foreach (var wire in f.Model.Requests)
            Assert.Equal(3, Assert.Single(wire.Messages.SelectMany(m => m.Parts).OfType<ImageMessagePart>()).Data[0]);
        var feedback = f.Model.Requests.Last().Messages.Last();
        Assert.Equal(MessageRole.User, feedback.Role);
        Assert.Equal("kernel", feedback.Name);
        Assert.DoesNotContain("999", Assert.Single(feedback.Parts.OfType<TextMessagePart>()).Text);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("null")]
    [InlineData("enum")]
    [InlineData("kind")]
    [InlineData("no-issues")]
    [InlineData("ready-with-issues")]
    [InlineData("proposal-index")]
    [InlineData("source-index")]
    [InlineData("duplicate")]
    [InlineData("bad-enumerator")]
    [InlineData("too-many")]
    public async Task Validation_MalformedFeedbackAndExceptionsCloseAsUnavailableWithoutLeaking(string failure)
    {
        const string secret = "private-validator-sentinel";
        AgentDecisionValidationIssue issue = new(IssueKind.SourceNotBound, 0, 0);
        HostIssueList hostList = new(failure == "bad-enumerator", secret);
        Validator validator = new((_, _) => Task.FromResult<AgentDecisionValidationFeedback>(failure switch
        {
            "throws" => throw new InvalidOperationException(secret),
            "null" => null!,
            "enum" => new((Disposition)971, []),
            "kind" => new(Disposition.Correctable, [new((IssueKind)971, 0, 0)]),
            "no-issues" => new(Disposition.Correctable, []),
            "ready-with-issues" => new(Disposition.Ready, [issue]),
            "proposal-index" => new(Disposition.Correctable, [issue with { ProposalIndex = 1 }]),
            "source-index" => new(Disposition.Correctable, [issue with { SourcePartIndex = -1 }]),
            "duplicate" => new(Disposition.Correctable, [issue, issue]),
            _ => new(Disposition.Correctable, hostList)
        }));
        var request = ValidatedRequest(1);
        await using Fixture f = await Fixture.CreateAsync(Response(1), validator: validator);
        var snapshot = Snapshot(await f.Kernel.DecideAsync(request));
        Assert.Equal(AgentDecisionState.Unknown, snapshot.State);
        Assert.Null(snapshot.Candidate);
        var attempt = Assert.Single(snapshot.Validation!.Attempts);
        Assert.Equal(Disposition.Unavailable, attempt.Disposition);
        Assert.Empty(attempt.Issues);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(await f.Store.GetAsync(request.Key)));
        Assert.Single(f.Model.Requests);
        Assert.Single(validator.Calls);
        if (failure == "too-many") Assert.InRange(hostList.Reads, 1, 9);
        Assert.False(hostList.UsedHostCountOrIndexer);
        await f.AssertNoExecutionAsync();
    }

    private sealed class HostIssueList(bool throwOnEnumeration, string secret)
        : IReadOnlyList<AgentDecisionValidationIssue>
    {
        internal int Reads { get; private set; }
        internal bool UsedHostCountOrIndexer { get; private set; }
        public int Count { get { UsedHostCountOrIndexer = true; throw new InvalidOperationException(secret); } }
        public AgentDecisionValidationIssue this[int index]
        {
            get { UsedHostCountOrIndexer = true; throw new InvalidOperationException(secret); }
        }
        public IEnumerator<AgentDecisionValidationIssue> GetEnumerator()
        {
            while (++Reads <= 10 && !throwOnEnumeration)
                yield return new(IssueKind.ConstraintMismatch, Reads - 1, null);
            throw new InvalidOperationException(secret);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task Validation_ConcurrentRetryCannotTakeOverCallbackAndLateReadyCannotWinAfterCancel()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource observedCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Validator validator = new(async (_, token) =>
        {
            using var registration = token.Register(() => observedCancel.TrySetResult());
            entered.TrySetResult();
            await release.Task; // Host still owns resources during cancellation.
            return Feedback(Disposition.Ready);
        });
        await using Fixture f = await Fixture.CreateAsync(Response(1), validator: validator);
        using CancellationTokenSource cts = new();
        var request = ValidatedRequest(1);
        var first = f.Kernel.DecideAsync(request, cts.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var inFlight = await f.Kernel.DecideAsync(request);
            Assert.Equal(AgentDecisionOutcome.Unknown, inFlight.Outcome);
            Assert.Null(inFlight.Snapshot!.Candidate);
            Assert.Empty(inFlight.Snapshot.Validation!.Attempts);
            cts.Cancel();
            await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(first.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var cancelled = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AgentDecisionOutcome.Unknown, cancelled.Outcome);
        var query = Snapshot(await f.Kernel.GetDecisionAsync(request.Key));
        Assert.Null(query.Candidate);
        Assert.DoesNotContain(query.Validation!.Attempts, a => a.Disposition == Disposition.Ready);
        Assert.Single(f.Model.Requests);
        Assert.Single(validator.Calls);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData("ready", false)]
    [InlineData("ready", true)]
    [InlineData("correctable", false)]
    [InlineData("correctable", true)]
    [InlineData("second-charge", false)]
    [InlineData("second-charge", true)]
    public async Task Validation_ReopenAfterLostWriteAcknowledgementReadsDurableFactsWithoutResampling(
        string boundary, bool committed)
    {
        var directory = Directory.CreateTempSubdirectory("decision-validation-");
        try
        {
            var request = ValidatedRequest(1);
            Validator validator = Returning(boundary == "ready" ? Disposition.Ready : Disposition.Correctable);
            bool FaultAt(AgentDecisionRecord record) => boundary switch
            {
                "ready" => record.State == AgentDecisionState.AwaitingHost,
                "correctable" => record.State == AgentDecisionState.Sampling && record.ProtocolClosed &&
                    record.Validation?.Attempts.Count == 1,
                _ => record.InvocationCount == 2 && !record.ProtocolClosed
            };
            using var cts = new CancellationTokenSource();
            var store = new BoundaryFaultStore(committed, 1, FaultAt, new FileSystemAgentDecisionStore(directory.FullName),
                afterCommit: boundary == "ready" ? cts.Cancel : null);
            await using (Fixture first = await Fixture.CreateAsync(Response(1), store: store, validator: validator))
            {
                try { await first.Kernel.DecideAsync(request, cts.Token); }
                catch (IOException) { /* Simulated process stopped inside the charge CAS. */ }
                Assert.True(store.Faulted);
                Assert.Equal(boundary == "ready" && committed, cts.IsCancellationRequested);
                Assert.Single(first.Model.Requests);
                Assert.Single(validator.Calls);
                await first.AssertNoExecutionAsync();
            }

            await using Fixture reopened = await Fixture.CreateAsync(Response(1),
                store: new FileSystemAgentDecisionStore(directory.FullName)); // Validator registration intentionally absent.
            AgentDecisionSnapshot query = Snapshot(await reopened.Kernel.GetDecisionAsync(request.Key));
            AgentDecisionResult retry = await reopened.Kernel.DecideAsync(request);
            bool handedOff = boundary == "ready" && committed;
            Assert.Equal(handedOff ? AgentDecisionOutcome.Idempotent : AgentDecisionOutcome.Unknown, retry.Outcome);
            Assert.Equal(handedOff ? AgentDecisionState.AwaitingHost : AgentDecisionState.Sampling, query.State);
            Assert.Equal(boundary == "second-charge" && committed ? 2 : 1, query.InvocationCount);
            Assert.Equal(boundary == "second-charge" || committed ? 1 : 0, query.Validation!.Attempts.Count);
            Assert.Equal(handedOff, query.Candidate is not null);
            Assert.Equal(query.Version, retry.Snapshot!.Version);
            Assert.Equal(AgentDecisionOutcome.Conflict, (await reopened.Kernel.DecideAsync(
                request with { ValidationProfile = ValidationProfile with { RulesVersion = "2" } })).Outcome);
            Assert.Equal(AgentDecisionOutcome.Conflict,
                (await reopened.Kernel.DecideAsync(request with { ValidationProfile = null })).Outcome);
            Assert.Empty(reopened.Model.Requests);
            await reopened.AssertNoExecutionAsync();
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool HasReviewProperty(AgentDecisionPersistenceReview review, string name) =>
        review.Messages.Any(m => m.Role == MessageRole.System && m.Parts.OfType<TextMessagePart>()
            .Any(p => p.Text.Contains("\"" + name + "\"", StringComparison.Ordinal)));
}
