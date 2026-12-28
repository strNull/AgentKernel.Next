using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed partial class AgentDecisionRuntimeTests
{
    [Fact]
    public async Task Decide_MultipleProposals_RegistersWithoutAnyExecutionAuthority()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(2));
        AgentDecisionRequest request = Request();

        AgentDecisionSnapshot snapshot = Snapshot(await f.Kernel.DecideAsync(request));

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.True(snapshot.ProtocolClosed);
        Assert.Equal(1, snapshot.InvocationCount);
        Assert.Equal(2, snapshot.Candidate!.Proposals.Count);
        Assert.Equal(2, snapshot.Candidate.Proposals.Select(p => p.ProposalId).Distinct().Count());
        Assert.All(snapshot.Candidate.Proposals, p => Assert.NotEqual(p.ProposalKey, p.ProposalId));
        Assert.Empty(snapshot.HostReceipts);
        ModelCompletionRequest observed = Assert.Single(f.Model.Requests);
        Assert.Equal("kernel.propose_turn", Assert.Single(observed.AvailableTools).ToolId);
        Assert.Null(observed.Checkpoint);
        Assert.Contains(observed.Messages, m => m.MessageId == request.Input.MessageId);
        Assert.NotEqual(request.Key.Scope.ConversationId, observed.Thread.ThreadId);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Decide_ReplyOnly_IsExplicitCandidateAndEmptyResolutionClosesIt()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(0));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        Assert.Empty(pending.Candidate!.Proposals);
        Assert.Equal("draft reply", Assert.Single(pending.Candidate.ReplyDrafts));

        AgentDecisionSnapshot resolved = Snapshot(await f.Kernel.ResolveDecisionAsync(
            Resolution(pending, "reply-receipt", [])));

        Assert.Equal(AgentDecisionState.Resolved, resolved.State);
        Assert.Empty(Assert.Single(resolved.HostReceipts).Resolutions);
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Decide_SameInputRetry_ReturnsOriginalCandidateWithoutResampling()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionRequest request = Request();
        AgentDecisionSnapshot first = Snapshot(await f.Kernel.DecideAsync(request));

        AgentDecisionResult retry = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
        Assert.Equal(first.DecisionId, retry.Snapshot!.DecisionId);
        Assert.Equal(first.Version, retry.Snapshot.Version);
        Assert.Equal(first.Candidate!.Proposals[0].ProposalId, retry.Snapshot.Candidate!.Proposals[0].ProposalId);
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task Decide_ConcurrentSameInput_DoesNotCreateAnotherModelInvocation()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ModelCompletionResponse> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Fixture f = await Fixture.CreateAsync(async (_, ct) =>
        {
            entered.TrySetResult();
            return await release.Task.WaitAsync(ct);
        });
        AgentDecisionRequest request = Request();
        Task<AgentDecisionResult> firstCall = f.Kernel.DecideAsync(request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        AgentDecisionResult competing = await f.Kernel.DecideAsync(request);
        Assert.Equal(AgentDecisionOutcome.Unknown, competing.Outcome);
        Assert.Single(f.Model.Requests);
        release.TrySetResult(Response(1));
        AgentDecisionSnapshot first = Snapshot(await firstCall);
        AgentDecisionSnapshot retry = Snapshot(await f.Kernel.DecideAsync(request));

        Assert.Equal(first.DecisionId, retry.DecisionId);
        Assert.Equal(first.Version, retry.Version);
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Decide_ChangedSnapshotFence_CannotCreateSecondWinner()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionRequest request = Request();
        AgentDecisionSnapshot original = Snapshot(await f.Kernel.DecideAsync(request));

        AgentDecisionResult conflict = await f.Kernel.DecideAsync(request with { ScopeSnapshotRef = "snapshot-v2" });

        Assert.Equal(AgentDecisionOutcome.Conflict, conflict.Outcome);
        Assert.Equal(original.Version, Snapshot(await f.Kernel.GetDecisionAsync(request.Key)).Version);
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task Decide_SameInputDifferentBody_ConflictsInsteadOfReplacingGoal()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionRequest request = Request();
        await f.Kernel.DecideAsync(request);
        AgentDecisionRequest changed = request with
        {
            Input = request.Input with { Parts = [new TextMessagePart("a different explicit input")] }
        };

        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.DecideAsync(changed)).Outcome);
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task Decide_FullImageBytesParticipateInIdentity()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionRequest request = Request() with
        {
            Input = new("input-message", MessageRole.User,
                [new TextMessagePart("synthetic image"), new ImageMessagePart("image/png", [1, 2, 3])], Timestamp),
            SourceParts = [new("p0", 0, AgentDecisionSourceKind.UserInstruction),
                new("p1", 1, AgentDecisionSourceKind.UserAttachment)]
        };
        await f.Kernel.DecideAsync(request);
        AgentDecisionRequest changed = request with
        {
            Input = request.Input with
            {
                Parts = [new TextMessagePart("synthetic image"), new ImageMessagePart("image/png", [1, 2, 4])]
            }
        };

        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.DecideAsync(changed)).Outcome);
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task Decide_StableScopeIsolation_DoesNotReturnAnotherActorsDecision()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionRequest first = Request();
        AgentDecisionSnapshot one = Snapshot(await f.Kernel.DecideAsync(first));
        AgentDecisionKey otherKey = first.Key with { Scope = first.Key.Scope with { ActorId = "other-actor" } };

        Assert.Equal(AgentDecisionOutcome.NotFound, (await f.Kernel.GetDecisionAsync(otherKey)).Outcome);
        AgentDecisionSnapshot two = Snapshot(await f.Kernel.DecideAsync(first with { Key = otherKey }));

        Assert.NotEqual(one.DecisionId, two.DecisionId);
        Assert.Equal(2, f.Model.Requests.Count);
    }

    [Fact]
    public async Task Resolve_PartialAcceptAndReject_HasSeparateReceiptsAndNoExecution()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(2));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        AgentDecisionProposal[] proposals = pending.Candidate!.Proposals.ToArray();

        AgentDecisionSnapshot partial = Snapshot(await f.Kernel.ResolveDecisionAsync(Resolution(pending, "accept-a",
            [new(proposals[0].ProposalId, AgentDecisionHostDisposition.Accepted, "host:accepted-a")])));
        Assert.Equal(AgentDecisionState.AwaitingHost, partial.State);
        Assert.Single(partial.HostReceipts);
        AgentDecisionSnapshot resolved = Snapshot(await f.Kernel.ResolveDecisionAsync(Resolution(partial, "reject-b",
            [new(proposals[1].ProposalId, AgentDecisionHostDisposition.Rejected, "host:rejected-b")])));

        Assert.Equal(AgentDecisionState.Resolved, resolved.State);
        Assert.Equal(2, resolved.HostReceipts.Count);
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Resolve_ExactRequestRetry_IsIdempotentWithItsOriginalExpectedVersion()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        AgentDecisionResolutionRequest request = Resolution(pending, "accept-once",
            [new(pending.Candidate!.Proposals[0].ProposalId, AgentDecisionHostDisposition.Accepted, "host:accepted")]);
        AgentDecisionSnapshot first = Snapshot(await f.Kernel.ResolveDecisionAsync(request));

        AgentDecisionResult retry = await f.Kernel.ResolveDecisionAsync(request);

        Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
        Assert.Equal(first.Version, retry.Snapshot!.Version);
        Assert.Single(retry.Snapshot.HostReceipts);
    }

    [Fact]
    public async Task Resolve_SameRequestIdChangedDisposition_Conflicts()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        string proposalId = pending.Candidate!.Proposals[0].ProposalId;
        AgentDecisionResolutionRequest request = Resolution(pending, "same-id",
            [new(proposalId, AgentDecisionHostDisposition.Accepted, "host:accepted")]);
        AgentDecisionSnapshot accepted = Snapshot(await f.Kernel.ResolveDecisionAsync(request));

        AgentDecisionResult conflict = await f.Kernel.ResolveDecisionAsync(request with
        {
            Resolutions = [new(proposalId, AgentDecisionHostDisposition.Rejected, "host:rejected")]
        });

        Assert.Equal(AgentDecisionOutcome.Conflict, conflict.Outcome);
        Assert.Equal(accepted.Version, Snapshot(await f.Kernel.GetDecisionAsync(pending.Key)).Version);
    }

    [Fact]
    public async Task Resolve_NewRequestCannotOverwriteAnAlreadyResolvedProposal()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        string proposalId = pending.Candidate!.Proposals[0].ProposalId;
        AgentDecisionSnapshot accepted = Snapshot(await f.Kernel.ResolveDecisionAsync(Resolution(pending, "accept-a",
            [new(proposalId, AgentDecisionHostDisposition.Accepted, "host:accepted")])));

        AgentDecisionResult conflict = await f.Kernel.ResolveDecisionAsync(Resolution(accepted, "reject-a",
            [new(proposalId, AgentDecisionHostDisposition.Rejected, "host:rejected")]));

        Assert.Equal(AgentDecisionOutcome.Conflict, conflict.Outcome);
        Assert.Single(Snapshot(await f.Kernel.GetDecisionAsync(pending.Key)).HostReceipts);
    }

    [Fact]
    public async Task Resolve_StaleVersionAndChangedFence_AreNotPermission()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        AgentDecisionResolutionRequest request = Resolution(pending, "accept-a",
            [new(pending.Candidate!.Proposals[0].ProposalId, AgentDecisionHostDisposition.Accepted, "host:accepted")]);

        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.ResolveDecisionAsync(request with
        {
            ExpectedVersion = pending.Version - 1
        })).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.ResolveDecisionAsync(request with
        {
            ScopeSnapshotRef = "new-snapshot-without-consent"
        })).Outcome);
        Assert.Empty(Snapshot(await f.Kernel.GetDecisionAsync(pending.Key)).HostReceipts);
    }

    [Fact]
    public async Task Resolve_WrongDecisionIdentityOrProposal_CannotChangeRecord()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        AgentDecisionResolutionRequest request = Resolution(pending, "invalid-target",
            [new("unrelated-proposal", AgentDecisionHostDisposition.Accepted, "host:unrelated")]);

        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.ResolveDecisionAsync(request)).Outcome);
        Assert.Equal(AgentDecisionOutcome.Conflict, (await f.Kernel.ResolveDecisionAsync(request with
        {
            DecisionId = "unrelated-decision"
        })).Outcome);
        Assert.Empty(Snapshot(await f.Kernel.GetDecisionAsync(pending.Key)).HostReceipts);
    }

    [Fact]
    public async Task Policy_DenyDecide_DoesNotInvokeModelOrCreateRecord()
    {
        TestPolicy policy = new() { Authorize = (_, _) => false };
        await using Fixture f = await Fixture.CreateAsync(Response(1), policy);
        AgentDecisionRequest request = Request();

        Assert.Equal(AgentDecisionOutcome.Denied, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Policy_DenyInputPersistence_DoesNotPersistInputOrInvokeModel()
    {
        TestPolicy policy = new() { Review = _ => false };
        await using Fixture f = await Fixture.CreateAsync(Response(1), policy);
        AgentDecisionRequest request = Request();

        Assert.Equal(AgentDecisionOutcome.Denied, (await f.Kernel.DecideAsync(request)).Outcome);
        Assert.Null(await f.Store.GetAsync(request.Key));
        Assert.Empty(f.Model.Requests);
    }

    [Fact]
    public async Task Policy_DenyCandidatePersistence_DoesNotLeakCandidateIntoStoreOrDiagnostic()
    {
        const string sensitive = "synthetic-sensitive-candidate-marker";
        TestPolicy policy = new() { Review = review => review.Candidate is null };
        await using Fixture f = await Fixture.CreateAsync(Response(1, sensitive), policy);
        AgentDecisionRequest request = Request();

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        AgentDecisionRecord? stored = await f.Store.GetAsync(request.Key);

        Assert.NotEqual(AgentDecisionState.AwaitingHost, result.Snapshot?.State);
        Assert.Null(stored?.Candidate);
        Assert.DoesNotContain(sensitive, JsonSerializer.Serialize(stored));
        Assert.DoesNotContain(sensitive, JsonSerializer.Serialize(result));
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Policy_CallbackReceivesDetachedInputParts()
    {
        TestPolicy policy = new()
        {
            Review = review =>
            {
                foreach (ImageMessagePart image in review.Messages.SelectMany(m => m.Parts).OfType<ImageMessagePart>())
                    image.Data[0] = 99;
                return true;
            }
        };
        await using Fixture f = await Fixture.CreateAsync(Response(1), policy);
        byte[] callerBytes = [1, 2, 3];
        AgentDecisionRequest request = Request() with
        {
            Input = new("image-input", MessageRole.User,
                [new TextMessagePart("test"), new ImageMessagePart("image/png", callerBytes)], Timestamp),
            SourceParts = [new("p0", 0, AgentDecisionSourceKind.UserInstruction),
                new("p1", 1, AgentDecisionSourceKind.UserAttachment)]
        };

        AgentDecisionSnapshot snapshot = Snapshot(await f.Kernel.DecideAsync(request));

        Assert.Equal(AgentDecisionState.AwaitingHost, snapshot.State);
        Assert.Equal(1, callerBytes[0]);
        ImageMessagePart observed = Assert.Single(Assert.Single(f.Model.Requests).Messages
            .SelectMany(m => m.Parts).OfType<ImageMessagePart>());
        Assert.Equal(1, observed.Data[0]);
    }

    [Fact]
    public async Task Policy_QueryAndResolveRequireTheirOwnAuthorization()
    {
        TestPolicy policy = new();
        await using Fixture f = await Fixture.CreateAsync(Response(1), policy);
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        policy.Authorize = (_, operation) => operation == AgentDecisionAccessKind.Decide;

        AgentDecisionResult query = await f.Kernel.GetDecisionAsync(pending.Key);
        AgentDecisionResult resolve = await f.Kernel.ResolveDecisionAsync(Resolution(pending, "denied",
            [new(pending.Candidate!.Proposals[0].ProposalId, AgentDecisionHostDisposition.Accepted, "host:accepted")]));

        Assert.Equal(AgentDecisionOutcome.Denied, query.Outcome);
        Assert.Null(query.Snapshot);
        Assert.Equal(AgentDecisionOutcome.Denied, resolve.Outcome);
        Assert.Empty((await f.Store.GetAsync(pending.Key))!.HostReceipts);
    }

    [Fact]
    public async Task ModelFailure_RemainsUnknownAndRetryDoesNotResample()
    {
        const string privateError = "synthetic-private-provider-error";
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
            Task.FromException<ModelCompletionResponse>(new ModelProviderException("fake", privateError)));
        AgentDecisionRequest request = Request();

        AgentDecisionResult failed = await f.Kernel.DecideAsync(request);
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Unknown, failed.Outcome);
        Assert.Equal(AgentDecisionOutcome.Unknown, retry.Outcome);
        Assert.Single(f.Model.Requests);
        Assert.Equal(1, (await f.Store.GetAsync(request.Key))!.InvocationCount);
        Assert.DoesNotContain(privateError, JsonSerializer.Serialize(failed));
        Assert.DoesNotContain(privateError, JsonSerializer.Serialize(await f.Store.GetAsync(request.Key)));
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task ProviderException_IsSanitizedBeforeInvocationAuditNotOnlyBeforeSnapshot()
    {
        const string sentinel = "synthetic-secret-in-provider-exception-6192";
        RecordingInvocationRecorder recorder = new();
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
            Task.FromException<ModelCompletionResponse>(new ModelProviderException(
                "fake", sentinel, statusCode: 500, responseBody: sentinel,
                innerException: new InvalidOperationException(sentinel))), recorder: recorder);
        AgentDecisionRequest request = Request();

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        ModelInvocationRecord audit = Assert.Single(recorder.Records);
        AgentDecisionResult queried = await f.Kernel.GetDecisionAsync(request.Key);

        Assert.Equal(AgentDecisionOutcome.Unknown, result.Outcome);
        Assert.False(audit.Success);
        Assert.DoesNotContain(sentinel, audit.ErrorMessage ?? "");
        Assert.DoesNotContain(sentinel, audit.StopReason ?? "");
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(audit.Metadata));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(await f.Store.GetAsync(request.Key)));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(result));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(queried));
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task UntrustedSuccessStopReason_IsSanitizedBeforeInvocationAudit()
    {
        const string sentinel = "synthetic-secret-in-provider-stop-reason-8273";
        RecordingInvocationRecorder recorder = new();
        await using Fixture f = await Fixture.CreateAsync(Response(1) with { StopReason = sentinel }, recorder: recorder);
        AgentDecisionRequest request = Request();

        AgentDecisionResult result = await f.Kernel.DecideAsync(request);
        ModelInvocationRecord audit = Assert.Single(recorder.Records);
        AgentDecisionResult queried = await f.Kernel.GetDecisionAsync(request.Key);

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Equal(AgentDecisionState.Rejected, result.Snapshot!.State);
        Assert.Null(result.Snapshot.Candidate);
        Assert.True(audit.Success);
        Assert.DoesNotContain(sentinel, audit.StopReason ?? "");
        Assert.DoesNotContain(sentinel, audit.ErrorMessage ?? "");
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(audit.Metadata));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(await f.Store.GetAsync(request.Key)));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(result));
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(queried));
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownOrMixedToolBatch_IsRejectedBeforeAnyToolExecutor(bool mixed)
    {
        ToolCall denied = new("call-actual-effect", "synthetic.real_effect", "{}");
        ModelCompletionResponse valid = Response(1);
        ToolCall[] calls = mixed ? [valid.ToolCalls[0], denied] : [denied];
        ModelCompletionResponse response = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls);
        await using Fixture f = await Fixture.CreateAsync(response);

        AgentDecisionResult result = await f.Kernel.DecideAsync(Request());

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Null(result.Snapshot?.Candidate);
        Assert.True(result.Snapshot!.ProtocolClosed);
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task DuplicateCallIdentity_CannotBeRepairedByInventingAnIdentity()
    {
        ToolCall[] calls = [new("duplicate", "kernel.propose_turn", Envelope(1)),
            new("duplicate", "synthetic.real_effect", "{}")];
        await using Fixture f = await Fixture.CreateAsync(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls));

        AgentDecisionResult result = await f.Kernel.DecideAsync(Request());

        Assert.NotEqual(AgentDecisionState.AwaitingHost, result.Snapshot?.State);
        Assert.False(result.Snapshot!.ProtocolClosed);
        Assert.Null(result.Snapshot.Candidate);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task NoEnvelope_IsNotSilentlyDowngradedToOrdinaryRun()
    {
        await using Fixture f = await Fixture.CreateAsync(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "I already did it."), []));

        AgentDecisionResult result = await f.Kernel.DecideAsync(Request());

        Assert.Equal(AgentDecisionOutcome.Rejected, result.Outcome);
        Assert.Null(result.Snapshot?.Candidate);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Repair_UsesSameScopeAndClosesDeniedBatchWithoutExecutingIt()
    {
        int attempt = 0;
        ToolCall[] denied = [new("denied-before-repair", "synthetic.real_effect", "{}")];
        ModelCompletionResponse invalid = new(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: denied), denied);
        await using Fixture f = await Fixture.CreateAsync((_, _) => Task.FromResult(
            Interlocked.Increment(ref attempt) == 1 ? invalid : Response(1)));
        AgentDecisionRequest request = Request() with { MaxRepairAttempts = 1 };

        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(request));

        Assert.Equal(AgentDecisionState.AwaitingHost, pending.State);
        Assert.Equal(2, pending.InvocationCount);
        ModelCompletionRequest[] calls = f.Model.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(calls[0].Thread.ThreadId, calls[1].Thread.ThreadId);
        Assert.Equal(calls[0].Session.SessionId, calls[1].Session.SessionId);
        Assert.Contains(calls[1].Messages, m => m.Role == MessageRole.Tool && m.ToolCallId == "denied-before-repair");
        Assert.Contains(calls[1].Messages, m => m.MessageId == request.Input.MessageId);
        await f.Kernel.DecideAsync(request);
        Assert.Equal(2, f.Model.Requests.Count);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task ExhaustedRepairBudget_DoesNotResetOnRepeatedRequest()
    {
        int attempt = 0;
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
        {
            ToolCall[] denied = [new("denied-attempt-" + Interlocked.Increment(ref attempt), "synthetic.real_effect", "{}")];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: denied), denied));
        });
        AgentDecisionRequest request = Request() with { MaxRepairAttempts = 1 };

        AgentDecisionResult rejected = await f.Kernel.DecideAsync(request);
        AgentDecisionResult retry = await f.Kernel.DecideAsync(request);

        Assert.Equal(AgentDecisionOutcome.Rejected, rejected.Outcome);
        Assert.Equal(AgentDecisionOutcome.Rejected, retry.Outcome);
        Assert.Equal(2, f.Model.Requests.Count);
        Assert.Equal(2, retry.Snapshot!.InvocationCount);
        Assert.Equal(rejected.Snapshot!.Version, retry.Snapshot.Version);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task Repair_ReusesPriorCallIdentity_CannotSealAValidWholeTranscript()
    {
        int attempt = 0;
        await using Fixture f = await Fixture.CreateAsync((_, _) =>
        {
            ToolCall[] calls = Interlocked.Increment(ref attempt) == 1
                ? [new("reused-call-id", "synthetic.real_effect", "{}")]
                : [new("reused-call-id", "kernel.propose_turn", Envelope(1))];
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls));
        });

        AgentDecisionResult result = await f.Kernel.DecideAsync(Request() with { MaxRepairAttempts = 1 });

        Assert.True(result.Outcome is AgentDecisionOutcome.Rejected or AgentDecisionOutcome.Unknown);
        Assert.NotEqual(AgentDecisionState.AwaitingHost, result.Snapshot?.State);
        Assert.False(result.Snapshot!.ProtocolClosed);
        Assert.Null(result.Snapshot.Candidate);
        Assert.Equal(2, f.Model.Requests.Count);
        await f.AssertNoExecutionAsync();
    }

    [Fact]
    public async Task ResolutionResponseLoss_RequeryDoesNotInvokeModelOrEffects()
    {
        await using Fixture f = await Fixture.CreateAsync(Response(1));
        AgentDecisionSnapshot pending = Snapshot(await f.Kernel.DecideAsync(Request()));
        AgentDecisionResolutionRequest request = Resolution(pending, "durable-host-accept",
            [new(pending.Candidate!.Proposals[0].ProposalId, AgentDecisionHostDisposition.Accepted, "host:accept-1")]);
        await f.Kernel.ResolveDecisionAsync(request); // The caller deliberately discards the response.

        AgentDecisionSnapshot queried = Snapshot(await f.Kernel.GetDecisionAsync(pending.Key));
        AgentDecisionResult retry = await f.Kernel.ResolveDecisionAsync(request);

        Assert.Equal(AgentDecisionState.Resolved, queried.State);
        Assert.Single(queried.HostReceipts);
        Assert.Equal(AgentDecisionOutcome.Idempotent, retry.Outcome);
        Assert.Single(f.Model.Requests);
        await f.AssertNoExecutionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundaryAcknowledgementLoss_ReopenedFacadeQueriesInsteadOfResampling(bool committed)
    {
        BoundaryFaultStore store = new(committed);
        AgentDecisionRequest request = Request();
        await using (Fixture first = await Fixture.CreateAsync(Response(1), store: store))
        {
            AgentDecisionResult lost = await first.Kernel.DecideAsync(request);
            Assert.Equal(AgentDecisionOutcome.Unknown, lost.Outcome);
            Assert.Single(first.Model.Requests);
            await first.AssertNoExecutionAsync();
        }

        // This tests coordinator recreation; FileSystem process-reopen is covered by store tests.
        await using Fixture reopened = await Fixture.CreateAsync(Response(1), store: store);
        AgentDecisionResult queried = await reopened.Kernel.GetDecisionAsync(request.Key);
        AgentDecisionResult retried = await reopened.Kernel.DecideAsync(request);

        if (committed)
        {
            Assert.Equal(AgentDecisionState.AwaitingHost, queried.Snapshot!.State);
            Assert.Equal(AgentDecisionOutcome.Idempotent, retried.Outcome);
            Assert.True(retried.Snapshot!.ProtocolClosed);
            Assert.Single(retried.Snapshot.Candidate!.Proposals);
        }
        else
        {
            Assert.Equal(AgentDecisionOutcome.Unknown, queried.Outcome);
            Assert.Equal(AgentDecisionOutcome.Unknown, retried.Outcome);
            Assert.Null(retried.Snapshot!.Candidate);
        }
        Assert.Empty(reopened.Model.Requests);
        Assert.Equal(1, (await store.GetAsync(request.Key))!.InvocationCount);
        await reopened.AssertNoExecutionAsync();
    }

    private static readonly DateTimeOffset Timestamp = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static AgentDecisionRequest Request()
    {
        AgentProfile agent = AgentProfile.CreateBasic("decision-test-agent", "Synthetic agent", "Use only registered proposals.");
        return new(new(new("host-test", "actor-test", "visible-conversation", agent.AgentId), "input-1", 1),
            "snapshot-v1", agent,
            new("input-message", MessageRole.User, [new TextMessagePart("synthetic user goal")], Timestamp),
            [new("p0", 0, AgentDecisionSourceKind.UserInstruction)],
            [new("demo.action", "1", "A synthetic Host action, not a tool.",
                """{"type":"object","properties":{"value":{"type":"string"}},"additionalProperties":false}""")],
            "Return one proposal envelope. Do not execute actions.");
    }

    private static AgentDecisionSnapshot Snapshot(AgentDecisionResult result) =>
        Assert.IsType<AgentDecisionSnapshot>(result.Snapshot);

    private static AgentDecisionResolutionRequest Resolution(AgentDecisionSnapshot snapshot, string requestId,
        IReadOnlyList<AgentDecisionProposalResolution> resolutions) =>
        new(snapshot.Key, snapshot.DecisionId, requestId, snapshot.Version, snapshot.ScopeSnapshotRef, resolutions);

    private static string Envelope(int actions, string value = "synthetic value") => JsonSerializer.Serialize(new
    {
        replyDrafts = new[] { "draft reply" },
        clarificationRequests = Array.Empty<string>(),
        actions = Enumerable.Range(0, actions).Select(i => new
        {
            proposalKey = "action-" + i,
            actionType = "demo.action",
            payload = new { value },
            sourcePartIds = new[] { "p0" },
            dependsOn = Array.Empty<string>(),
            constraints = new[] { "retain the user's scope" }
        }).ToArray()
    });

    private static ModelCompletionResponse Response(int actions, string value = "synthetic value", string callId = "proposal-call")
    {
        ToolCall[] calls = [new(callId, "kernel.propose_turn", Envelope(actions, value))];
        return new(MultimodalMessageFactory.Text(MessageRole.Assistant, "", toolCalls: calls), calls);
    }

    private sealed class TestPolicy : IAgentDecisionPolicy
    {
        public Func<AgentDecisionKey, AgentDecisionAccessKind, bool> Authorize { get; set; } = (_, _) => true;
        public Func<AgentDecisionPersistenceReview, bool> Review { get; set; } = _ => true;

        public Task<bool> AuthorizeAsync(AgentDecisionKey key, AgentDecisionAccessKind access,
            CancellationToken cancellationToken = default) => Task.FromResult(Authorize(key, access));

        public Task<bool> AllowPersistenceAsync(AgentDecisionPersistenceReview review,
            CancellationToken cancellationToken = default) => Task.FromResult(Review(review));
    }

    private sealed class RecordingModel(Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>> respond)
        : IModelClient
    {
        public ConcurrentQueue<ModelCompletionRequest> Requests { get; } = new();
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            return respond(request, cancellationToken);
        }
    }

    private sealed class RecordingInvocationRecorder : IModelInvocationRecorder
    {
        public ConcurrentQueue<ModelInvocationRecord> Records { get; } = new();
        public Task RecordAsync(ModelInvocationRecord record, CancellationToken cancellationToken = default)
        {
            Records.Enqueue(record);
            return Task.CompletedTask;
        }
    }

    private sealed class NeverExecutor : IToolExecutor
    {
        public int Count;
        public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            throw new InvalidOperationException("Decision phase reached an effect executor.");
        }
    }

    private sealed class BoundaryFaultStore(bool committed, int validationVersion = 0,
        Func<AgentDecisionRecord, bool>? faultAt = null, IAgentDecisionStore? inner = null,
        Action? afterCommit = null) : IAgentDecisionStore
    {
        private readonly IAgentDecisionStore _inner = inner ?? new InMemoryAgentDecisionStore();
        private int _faulted;
        public bool Faulted => Volatile.Read(ref _faulted) != 0;
        public bool IsDurable => _inner.IsDurable;
        public int CandidateValidationContractVersion => validationVersion;

        public Task<AgentDecisionRecord?> GetAsync(AgentDecisionKey key, CancellationToken cancellationToken = default) =>
            _inner.GetAsync(key, cancellationToken);

        public Task<AgentDecisionStoreResult> TryCreateAsync(AgentDecisionRecord record,
            CancellationToken cancellationToken = default) => _inner.TryCreateAsync(record, cancellationToken);

        public async Task<AgentDecisionStoreResult> TryUpdateAsync(AgentDecisionRecord record, long expectedVersion,
            CancellationToken cancellationToken = default)
        {
            bool matches = faultAt?.Invoke(record) ?? (record.State == AgentDecisionState.AwaitingHost);
            if (matches && Interlocked.Exchange(ref _faulted, 1) == 0)
            {
                if (committed)
                {
                    await _inner.TryUpdateAsync(record, expectedVersion, cancellationToken);
                    afterCommit?.Invoke();
                }
                throw new IOException("Synthetic boundary acknowledgement loss.");
            }
            return await _inner.TryUpdateAsync(record, expectedVersion, cancellationToken);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public AgentKernel Kernel { get; private set; } = null!;
        public IAgentDecisionStore Store { get; }
        public InMemoryAgentRuntimeStore Runtime { get; } = new();
        public NeverExecutor Executor { get; } = new();
        public RecordingModel Model { get; }

        private Fixture(Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>> respond,
            IAgentDecisionStore? store)
        {
            Model = new(respond);
            Store = store ?? new InMemoryAgentDecisionStore();
        }

        public static Task<Fixture> CreateAsync(ModelCompletionResponse response, TestPolicy? policy = null,
            IAgentDecisionStore? store = null, IModelInvocationRecorder? recorder = null,
            IAgentDecisionCandidateValidator? validator = null) =>
            CreateAsync((_, _) => Task.FromResult(response), policy, store, recorder, validator);

        public static async Task<Fixture> CreateAsync(
            Func<ModelCompletionRequest, CancellationToken, Task<ModelCompletionResponse>> respond, TestPolicy? policy = null,
            IAgentDecisionStore? store = null, IModelInvocationRecorder? recorder = null,
            IAgentDecisionCandidateValidator? validator = null)
        {
            Fixture fixture = new(respond, store);
            AgentKernelBuilder builder = AgentKernelBuilder.Create()
                .WithRuntimeStore(fixture.Runtime)
                .WithModelClient(fixture.Model)
                .WithToolExecutor(fixture.Executor)
                .WithToolCatalog(new StaticToolCatalog([
                    new("synthetic.real_effect", "Effect", "Must never be invoked in the decision phase.", ToolRiskLevel.Low)]))
                .WithAgentDecisions(fixture.Store, policy ?? new TestPolicy());
            if (recorder is not null) builder.WithModelInvocationRecorder(recorder);
            if (validator is not null) builder.WithAgentDecisionCandidateValidator(ValidationProfile, validator);
            fixture.Kernel = await builder.BuildAsync();
            return fixture;
        }

        public async Task AssertNoExecutionAsync()
        {
            Assert.Equal(0, Executor.Count);
            Assert.Empty(await ((IAgentRunJobStore)Runtime).QueryAsync(new()));
            Assert.Empty(await ((IToolExecutionStateStore)Runtime).QueryToolExecutionStatesAsync(new()));
            Assert.Empty(await ((IThreadStateStore)Runtime).QueryAsync(new()));
        }

        public ValueTask DisposeAsync() => Kernel.DisposeAsync();
    }
}
