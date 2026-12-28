using System.Collections.Concurrent;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class RejectedToolCallProtocolCompletionTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    [Fact]
    public void RejectedAndCancelled_AreDistinctTypedDispositions()
    {
        Assert.NotEqual(
            AuthoritativeToolCallDisposition.RejectedBeforeExecution,
            AuthoritativeToolCallDisposition.CancelledBeforeExecution);
    }

    [Fact]
    public void TypedIdentityRebind_PreservesConsistentHistoricalAgentMetadataAsProvenance()
    {
        AgentProfile sourceAgent = AgentProfile.CreateBasic(
            "agent-source",
            "Source Agent",
            "Original approval owner.");
        AgentProfile reboundAgent = AgentProfile.CreateBasic(
            "agent-rebound",
            "Rebound Agent",
            "Current typed approval owner.");
        SessionDescriptor session = new("session-rebound", reboundAgent.AgentId, Epoch);
        ConversationThread thread = Thread(session, reboundAgent);
        ToolCall call = new("call-rebound", "test.tool", "{}");
        MultimodalMessage assistant = Assistant("assistant-rebound", call);
        const string approvalId = "approval-rebound";
        const string checkpointId = "checkpoint-rebound";
        IReadOnlyDictionary<string, string> sourceMetadata = IdentityMetadata(
            session,
            thread,
            sourceAgent,
            call,
            approvalId,
            checkpointId);
        WorkflowCheckpoint checkpoint = new(
            checkpointId,
            thread.ThreadId,
            session.SessionId,
            reboundAgent.AgentId,
            0,
            WorkflowCheckpointKind.AwaitingApproval,
            Epoch,
            assistant.MessageId,
            approvalId,
            sourceMetadata);
        ApprovalRequest approval = new(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Test Tool",
            "Approve test tool.",
            Epoch,
            checkpoint,
            new ToolDefinition(call.ToolId, "Test Tool", "Test.", ToolRiskLevel.High, true),
            call,
            sourceMetadata);
        MemoryContextRequest request = new(
            session,
            thread,
            reboundAgent,
            User("incoming-rebound", "continue"),
            24);

        AuthorityDerivedToolCallProtocolCompletionComposer.ValidateApprovalIdentity(
            request,
            assistant,
            call,
            approval);
    }

    [Fact]
    public void TypedIdentityRebind_WithDivergentHistoricalAgentMetadata_FailsClosed()
    {
        AgentProfile sourceAgent = AgentProfile.CreateBasic("agent-source", "Source", "Source.");
        AgentProfile reboundAgent = AgentProfile.CreateBasic("agent-rebound", "Rebound", "Rebound.");
        SessionDescriptor session = new("session-rebound", reboundAgent.AgentId, Epoch);
        ConversationThread thread = Thread(session, reboundAgent);
        ToolCall call = new("call-rebound", "test.tool", "{}");
        MultimodalMessage assistant = Assistant("assistant-rebound", call);
        const string approvalId = "approval-rebound";
        const string checkpointId = "checkpoint-rebound";
        IReadOnlyDictionary<string, string> approvalMetadata = IdentityMetadata(
            session,
            thread,
            sourceAgent,
            call,
            approvalId,
            checkpointId);
        IReadOnlyDictionary<string, string> checkpointMetadata = WithMetadata(
            approvalMetadata,
            OrchestrationEventMetadataKeys.AgentId,
            "agent-other-source");
        WorkflowCheckpoint checkpoint = new(
            checkpointId,
            thread.ThreadId,
            session.SessionId,
            reboundAgent.AgentId,
            0,
            WorkflowCheckpointKind.AwaitingApproval,
            Epoch,
            assistant.MessageId,
            approvalId,
            checkpointMetadata);
        ApprovalRequest approval = new(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Test Tool",
            "Approve test tool.",
            Epoch,
            checkpoint,
            new ToolDefinition(call.ToolId, "Test Tool", "Test.", ToolRiskLevel.High, true),
            call,
            approvalMetadata);
        MemoryContextRequest request = new(
            session,
            thread,
            reboundAgent,
            User("incoming-rebound", "continue"),
            24);

        ToolCallProtocolCompletionException exception = Assert.Throws<ToolCallProtocolCompletionException>(() =>
            AuthorityDerivedToolCallProtocolCompletionComposer.ValidateApprovalIdentity(
                request,
                assistant,
                call,
                approval));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Rejected, "rejected")]
    [InlineData(ApprovalDecisionKind.Cancelled, "cancelled")]
    public async Task ExactAuthority_DerivesTypedDeterministicProviderOnlyCompletion(
        ApprovalDecisionKind decision,
        string expectedDisposition)
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(store, store, store, decision);
        string before = Snapshot(await store.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue));

        MemoryContextEnvelope first = await fixture.Pipeline.BuildAsync(fixture.Request);
        MemoryContextEnvelope second = await fixture.Pipeline.BuildAsync(fixture.Request);

        MultimodalMessage completion = Assert.Single(first.ConversationWindow, x => x.Role == MessageRole.Tool);
        Assert.Equal(fixture.Call.CallId, completion.ToolCallId);
        Assert.Equal(fixture.Call.ToolId, completion.Name);
        Assert.Contains(expectedDisposition, completion.GetPrimaryText(), StringComparison.Ordinal);
        Assert.Contains("No tool was run.", completion.GetPrimaryText(), StringComparison.Ordinal);
        Assert.Equal(
            first.ConversationWindow.Select(MessageFingerprint),
            second.ConversationWindow.Select(MessageFingerprint));
        ProviderMessageProtocol.Validate(first.ConversationWindow);
        Assert.Equal(before, Snapshot(await store.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue)));
        Assert.Empty(await store.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(
            fixture.Session.SessionId,
            fixture.Thread.ThreadId,
            fixture.Agent.AgentId,
            CallId: fixture.Call.CallId)));
        Assert.Null(await store.GetContinuationAsync(fixture.Approval.ApprovalId));
    }

    [Fact]
    public async Task ConversationOnlyDisposition_IsExcludedByTypedAuthorityAndDiagnosticsContainNoPayload()
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            includeTrailingMessages: false);
        ApprovalDispositionMessageProvenance provenance = new(
            fixture.Approval.Checkpoint.LastAssistantMessageId!,
            new[] { fixture.Call.CallId },
            fixture.Approval.ApprovalId,
            ApprovalDecisionKind.Rejected);
        MultimodalMessage disposition = ApprovalDispositionConversationMessage.Create(
            provenance,
            Epoch.AddMinutes(2),
            fixture.Agent.AgentId);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, disposition);
        MultimodalMessage sameTextWithoutAuthority = new(
            "assistant-same-text-without-authority",
            MessageRole.Assistant,
            new MessagePart[] { new TextMessagePart(disposition.GetPrimaryText()) },
            Epoch.AddMinutes(5),
            fixture.Agent.AgentId);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, sameTextWithoutAuthority);
        MultimodalMessage sameIdUser = new(
            disposition.MessageId,
            MessageRole.User,
            new MessagePart[] { new TextMessagePart("ordinary user message") },
            Epoch.AddMinutes(6));
        MultimodalMessage sameIdAssistant = new(
            disposition.MessageId,
            MessageRole.Assistant,
            new MessagePart[] { new TextMessagePart("ordinary assistant message") },
            Epoch.AddMinutes(7),
            fixture.Agent.AgentId);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, sameIdUser);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, sameIdAssistant);
        IReadOnlyList<MultimodalMessage> raw = await store.GetMessagesAsync(
            fixture.Thread.ThreadId,
            int.MaxValue);
        string before = Snapshot(raw);
        AuthorityDerivedToolCallProtocolCompletionComposer composer = new(store, store);

        ProviderHistoryProjection projection = await composer.ComposeAsync(fixture.Request, raw);

        Assert.DoesNotContain(
            projection.Messages,
            message => provenance.MatchesConversationMessage(
                message,
                Epoch.AddMinutes(2),
                fixture.Agent.AgentId));
        Assert.Contains(
            projection.Messages,
            message => string.Equals(
                message.MessageId,
                sameTextWithoutAuthority.MessageId,
                StringComparison.Ordinal));
        Assert.Contains(projection.Messages, message => ReferenceEquals(message, sameIdUser));
        Assert.Contains(projection.Messages, message => ReferenceEquals(message, sameIdAssistant));
        Assert.Equal(
            new[]
            {
                MessageRole.User,
                MessageRole.Assistant,
                MessageRole.Tool,
                MessageRole.Assistant,
                MessageRole.User,
                MessageRole.Assistant
            },
            projection.Messages.Select(x => x.Role));
        ProviderMessageProjectionDiagnostic excluded = Assert.Single(
            projection.Diagnostics,
            diagnostic => diagnostic.Origin == ProviderMessageOrigin.ApprovalDisposition);
        Assert.Equal(ProviderMessageVisibility.ConversationOnly, excluded.Visibility);
        Assert.Equal(MessageRole.Assistant, excluded.Role);
        Assert.Null(excluded.ProviderMessageIndex);
        Assert.Null(excluded.CallIdHash);
        Assert.Null(excluded.ToolIdHash);
        Assert.Matches("^[0-9a-f]{24}$", excluded.IdentityHash);
        ProviderMessageProjectionDiagnostic derived = Assert.Single(
            projection.Diagnostics,
            diagnostic => diagnostic.Origin == ProviderMessageOrigin.AuthorityDerivedToolCompletion);
        Assert.Equal(ProviderMessageVisibility.ModelContext, derived.Visibility);
        Assert.NotNull(derived.ProviderMessageIndex);
        Assert.Matches("^[0-9a-f]{24}$", derived.CallIdHash!);
        Assert.Matches("^[0-9a-f]{24}$", derived.ToolIdHash!);
        Assert.Equal(
            new[]
            {
                "SourceMessageIndex",
                "ProviderMessageIndex",
                "Role",
                "CallIdHash",
                "ToolIdHash",
                "Origin",
                "Visibility",
                "IdentityHash"
            },
            typeof(ProviderMessageProjectionDiagnostic)
                .GetProperties()
                .Select(property => property.Name));
        Assert.Equal(before, Snapshot(await store.GetMessagesAsync(
            fixture.Thread.ThreadId,
            int.MaxValue)));
    }

    [Fact]
    public async Task DuplicateExactDispositionIdentity_FailsClosedWithoutChangingRawHistory()
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            includeTrailingMessages: false);
        ApprovalDispositionMessageProvenance provenance = new(
            fixture.Approval.Checkpoint.LastAssistantMessageId!,
            new[] { fixture.Call.CallId },
            fixture.Approval.ApprovalId,
            ApprovalDecisionKind.Rejected);
        MultimodalMessage disposition = ApprovalDispositionConversationMessage.Create(
            provenance,
            Epoch.AddMinutes(2),
            fixture.Agent.AgentId);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, disposition);
        await store.AppendMessageAsync(fixture.Thread.ThreadId, disposition);
        string before = Snapshot(await store.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue));

        ToolCallProtocolCompletionException failure =
            await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
                () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, failure.Code);
        Assert.Equal(before, Snapshot(await store.GetMessagesAsync(
            fixture.Thread.ThreadId,
            int.MaxValue)));
    }

    [Fact]
    public async Task DerivedCompletion_IsAppliedBeforeProtocolGroupingAndPreservedAsSoftOverrun()
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            includeTrailingMessages: false,
            conversationWindowSize: 1);

        MemoryContextEnvelope envelope = await fixture.Pipeline.BuildAsync(fixture.Request);

        Assert.Equal(2, envelope.ConversationWindow.Count);
        Assert.Equal(MessageRole.Assistant, envelope.ConversationWindow[0].Role);
        Assert.Equal(MessageRole.Tool, envelope.ConversationWindow[1].Role);
        ProviderMessageProtocol.Validate(envelope.ConversationWindow);
    }

    [Theory]
    [InlineData("missing-request")]
    [InlineData("missing-resolution")]
    [InlineData("approved-resolution")]
    public async Task MissingOrNonTerminalAuthority_RemainsInvalidAndFailsClosed(string scenario)
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            scenario == "approved-resolution" ? ApprovalDecisionKind.Approved : ApprovalDecisionKind.Rejected,
            saveApproval: scenario != "missing-request",
            saveResolution: scenario is not ("missing-request" or "missing-resolution"));

        ModelMessageStructureException exception = await Assert.ThrowsAsync<ModelMessageStructureException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ModelMessageStructureIssueCodes.UnexpectedMessageInToolGroup, exception.Issue.Code);
    }

    [Fact]
    public async Task AuthorityUnavailable_FailsClosedWithStableCode()
    {
        InMemoryAgentRuntimeStore store = new();
        ThrowingQueryApprovalStore unavailable = new(store);
        Fixture fixture = await CreateFixtureAsync(store, unavailable, store, ApprovalDecisionKind.Rejected);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityUnavailable, exception.Code);
    }

    [Fact]
    public async Task SaturatedApprovalQuery_FailsClosedBecauseUniquenessCannotBeProven()
    {
        InMemoryAgentRuntimeStore store = new();
        SaturatingApprovalStore approvals = new(store);
        Fixture fixture = await CreateFixtureAsync(store, approvals, store, ApprovalDecisionKind.Rejected);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("call")]
    [InlineData("tool")]
    [InlineData("arguments")]
    [InlineData("session")]
    [InlineData("thread")]
    [InlineData("agent")]
    [InlineData("run")]
    [InlineData("checkpoint")]
    [InlineData("assistant")]
    public async Task ApprovalIdentityMismatch_FailsClosed(string mismatch)
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            approvalTransform: approval => MutateApprovalIdentity(approval, mismatch));

        Exception exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.True(
            exception is ToolCallProtocolCompletionException or ModelMessageStructureException,
            $"Unexpected failure type: {exception.GetType().Name}");
        Assert.DoesNotContain(
            await store.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue),
            message => message.Role == MessageRole.Tool);
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("code")]
    [InlineData("run")]
    [InlineData("call")]
    public async Task ResolutionIdentityMismatch_FailsClosed(string mismatch)
    {
        InMemoryAgentRuntimeStore store = new();
        MutatingResolutionApprovalStore approvals = new(
            store,
            resolution => MutateResolutionIdentity(resolution, mismatch));
        Fixture fixture = await CreateFixtureAsync(
            store,
            approvals,
            store,
            ApprovalDecisionKind.Rejected);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
    }

    [Fact]
    public async Task ContradictoryToolExecutionEvidence_FailsClosedWithoutChangingIt()
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(store, store, store, ApprovalDecisionKind.Rejected);
        ToolExecutionPreparation preparation = new(
            "execution-contradiction",
            ToolExecutionSourceKind.Direct,
            fixture.Session.SessionId,
            fixture.Thread.ThreadId,
            fixture.Agent.AgentId,
            "run-contradiction",
            0,
            0,
            fixture.Call.ToolId,
            fixture.Call.CallId,
            fixture.Call.ArgumentsJson,
            Epoch.AddMinutes(3));
        Assert.Equal(
            ToolExecutionPrepareOutcome.Created,
            (await store.TryPrepareAsync(preparation)).Outcome);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
        ToolExecutionState state = Assert.Single(await store.QueryToolExecutionStatesAsync(
            new ToolExecutionStateQuery(CallId: fixture.Call.CallId)));
        Assert.Equal(ToolExecutionLifecycleState.Prepared, state.Lifecycle);
    }

    [Fact]
    public async Task ApprovalLinkedExecutionWithPollutedScopeAndCall_FailsClosed()
    {
        InMemoryAgentRuntimeStore store = new();
        Fixture fixture = await CreateFixtureAsync(store, store, store, ApprovalDecisionKind.Rejected);
        ToolExecutionPreparation preparation = new(
            "execution-linked-contradiction",
            ToolExecutionSourceKind.ApprovedContinuation,
            "session-polluted",
            "thread-polluted",
            "agent-polluted",
            "run-polluted",
            0,
            0,
            "tool.polluted",
            "call-polluted",
            "{}",
            Epoch.AddMinutes(3),
            new ApprovalContinuationClaimIdentity(
                fixture.Approval.ApprovalId,
                "claim-polluted"));
        Assert.Equal(
            ToolExecutionPrepareOutcome.Created,
            (await store.TryPrepareAsync(preparation)).Outcome);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
    }

    [Fact]
    public async Task ContradictoryContinuationAuthority_FailsClosed()
    {
        InMemoryAgentRuntimeStore store = new();
        ContradictoryContinuationApprovalStore approvals = new(store);
        Fixture fixture = await CreateFixtureAsync(
            store,
            approvals,
            store,
            ApprovalDecisionKind.Rejected);

        ToolCallProtocolCompletionException exception = await Assert.ThrowsAsync<ToolCallProtocolCompletionException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ToolCallProtocolCompletionIssueCodes.AuthorityInconsistent, exception.Code);
        Assert.Empty(await store.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(
            CallId: fixture.Call.CallId)));
    }

    [Fact]
    public async Task ExistingFirstResultAndRejectedSecond_AreProjectedInDeclarationOrder()
    {
        InMemoryAgentRuntimeStore store = new();
        ToolCall firstCall = new("call-first", "test.tool", "{\"first\":true}");
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            leadingCall: firstCall);

        MemoryContextEnvelope envelope = await fixture.Pipeline.BuildAsync(fixture.Request);

        MultimodalMessage assistant = Assert.Single(envelope.ConversationWindow, x => x.ToolCalls?.Count == 2);
        int assistantIndex = envelope.ConversationWindow.ToList().IndexOf(assistant);
        Assert.Equal(firstCall.CallId, envelope.ConversationWindow[assistantIndex + 1].ToolCallId);
        Assert.Equal(fixture.Call.CallId, envelope.ConversationWindow[assistantIndex + 2].ToolCallId);
        ProviderMessageProtocol.Validate(envelope.ConversationWindow);
    }

    [Fact]
    public async Task RejectedFirstWithUnresolvedSibling_DoesNotInventSiblingCompletion()
    {
        InMemoryAgentRuntimeStore store = new();
        ToolCall unresolved = new("call-unresolved", "test.tool", "{}");
        Fixture fixture = await CreateFixtureAsync(
            store,
            store,
            store,
            ApprovalDecisionKind.Rejected,
            trailingCall: unresolved);

        ModelMessageStructureException exception = await Assert.ThrowsAsync<ModelMessageStructureException>(
            () => fixture.Pipeline.BuildAsync(fixture.Request));

        Assert.Equal(ModelMessageStructureIssueCodes.UnexpectedMessageInToolGroup, exception.Issue.Code);
        Assert.DoesNotContain(
            await store.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue),
            message => message.Role == MessageRole.Tool);
    }

    [Fact]
    public async Task CompleteHistory_PerformsNoAuthorityReads()
    {
        InMemoryAgentRuntimeStore inner = new();
        CountingApprovalStore approvals = new(inner);
        AgentProfile agent = AgentProfile.CreateBasic("agent-fast-path", "Fast", "Fast path.");
        SessionDescriptor session = new("session-fast-path", agent.AgentId, Epoch);
        ConversationThread thread = Thread(session, agent);
        ToolCall call = new("call-fast-path", "test.tool", "{}");
        await inner.AppendMessageAsync(thread.ThreadId, Assistant("assistant-fast-path", call));
        await inner.AppendMessageAsync(thread.ThreadId, Tool("tool-fast-path", call));
        DefaultMemoryContextPipeline pipeline = Pipeline(inner, approvals, inner);

        await pipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            User("incoming-fast-path", "next"),
            24));

        Assert.Equal(0, approvals.QueryCount);
        Assert.Equal(0, approvals.ResolutionReadCount);
        Assert.Equal(0, approvals.ContinuationReadCount);
    }

    [Fact]
    public async Task IncompleteHistory_UsesOneScopedApprovalQueryNotPerMessageReads()
    {
        InMemoryAgentRuntimeStore inner = new();
        CountingApprovalStore approvals = new(inner);
        Fixture fixture = await CreateFixtureAsync(inner, approvals, inner, ApprovalDecisionKind.Rejected);
        for (int index = 0; index < 100; index++)
        {
            await inner.AppendMessageAsync(fixture.Thread.ThreadId, User($"later-{index}", $"later {index}"));
        }

        await fixture.Pipeline.BuildAsync(fixture.Request);

        Assert.Equal(1, approvals.QueryCount);
        Assert.Equal(1, approvals.ResolutionReadCount);
        Assert.Equal(1, approvals.ContinuationReadCount);
    }

    [Fact]
    public async Task FileSystemRestart_ReconstructsSameCompletionWithoutRawMutation()
    {
        string root = CreateTempDirectory();
        try
        {
            FileSystemAgentStore first = new(root);
            Fixture fixture = await CreateFixtureAsync(first, first, first, ApprovalDecisionKind.Rejected);
            string before = Snapshot(await first.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue));
            MemoryContextEnvelope beforeRestart = await fixture.Pipeline.BuildAsync(fixture.Request);

            FileSystemAgentStore reopened = new(root);
            DefaultMemoryContextPipeline pipeline = Pipeline(reopened, reopened, reopened);
            MemoryContextEnvelope envelope = await pipeline.BuildAsync(fixture.Request);

            ProviderMessageProtocol.Validate(envelope.ConversationWindow);
            Assert.Single(envelope.ConversationWindow, x => x.Role == MessageRole.Tool);
            Assert.Equal(
                beforeRestart.ConversationWindow.Select(MessageFingerprint),
                envelope.ConversationWindow.Select(MessageFingerprint));
            Assert.Equal(before, Snapshot(await reopened.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteRestart_ReconstructsSameCompletionWithoutRawMutation()
    {
        string root = CreateTempDirectory();
        try
        {
            string database = Path.Combine(root, "kernel.db");
            SqliteAgentStore first = new(database);
            Fixture fixture = await CreateFixtureAsync(first, first, first, ApprovalDecisionKind.Cancelled);
            string before = Snapshot(await first.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue));
            MemoryContextEnvelope beforeRestart = await fixture.Pipeline.BuildAsync(fixture.Request);

            SqliteAgentStore reopened = new(database);
            DefaultMemoryContextPipeline pipeline = Pipeline(reopened, reopened, reopened);
            MemoryContextEnvelope envelope = await pipeline.BuildAsync(fixture.Request);

            ProviderMessageProtocol.Validate(envelope.ConversationWindow);
            Assert.Contains("cancelled", Assert.Single(envelope.ConversationWindow, x => x.Role == MessageRole.Tool).GetPrimaryText());
            Assert.Equal(
                beforeRestart.ConversationWindow.Select(MessageFingerprint),
                envelope.ConversationWindow.Select(MessageFingerprint));
            Assert.Equal(before, Snapshot(await reopened.GetMessagesAsync(fixture.Thread.ThreadId, int.MaxValue)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(ApprovalDecisionKind.Rejected, "rejected")]
    [InlineData(ApprovalDecisionKind.Cancelled, "cancelled")]
    public async Task RejectedOrCancelledResume_UsesDerivedCompletionAndNeverExecutes(
        ApprovalDecisionKind decision,
        string expectedDisposition)
    {
        InMemoryAgentRuntimeStore store = new();
        CapturingQueuedModelClient model = new(
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Approval required."),
                new[] { new ToolCall("call-production", "protected.tool", "{\"value\":1}") }),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "Continuation completed."),
                Array.Empty<ToolCall>()));
        CountingToolExecutor executor = new();
        ToolDefinition tool = new(
            "protected.tool",
            "Protected Tool",
            "Requires a human decision.",
            ToolRiskLevel.High,
            RequiresConfirmation: true);
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore(store)
            .WithModelClient(model)
            .WithToolCatalog(new StaticToolCatalog(new[] { tool }))
            .WithToolExecutor(executor)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-production-regression",
            "Production Regression",
            "Exercises a rejected approval followed by an ordinary run.");
        const string sessionId = "session-production-regression";
        const string threadId = "thread-production-regression";

        AgentRunResult pending = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                sessionId,
                User("user-before-rejection", "run the protected tool"),
                threadId));
        Assert.NotNull(pending.PendingApproval);
        AgentRunResult completed = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                sessionId,
                threadId,
                pending.PendingApproval!.ApprovalId,
                decision));
        Assert.True(completed.IsCompleted);

        IReadOnlyList<MultimodalMessage> raw = await store.GetMessagesAsync(threadId, int.MaxValue);
        Assert.Equal(
            new[] { MessageRole.User, MessageRole.Assistant, MessageRole.Assistant, MessageRole.Assistant },
            raw.Select(message => message.Role));
        Assert.DoesNotContain(raw, message => message.Role == MessageRole.Tool);

        Assert.Equal(0, executor.ExecutionCount);
        Assert.Equal(2, model.Requests.Count);
        ModelCompletionRequest request = model.Requests[1];
        ProviderMessageProtocol.Validate(request.Messages);
        int toolCallIndex = request.Messages.ToList().FindIndex(message =>
            message.ToolCalls?.SingleOrDefault()?.CallId == "call-production");
        Assert.True(toolCallIndex >= 0);
        Assert.Equal(MessageRole.Tool, request.Messages[toolCallIndex + 1].Role);
        Assert.Equal("call-production", request.Messages[toolCallIndex + 1].ToolCallId);
        Assert.Contains(expectedDisposition, request.Messages[toolCallIndex + 1].GetPrimaryText(), StringComparison.Ordinal);
        Assert.Equal(toolCallIndex + 2, request.Messages.Count);
        Assert.Equal(MessageRole.Tool, request.Messages[^1].Role);
        Assert.Null(await store.GetContinuationAsync(pending.PendingApproval.ApprovalId));
        Assert.Empty(await store.QueryToolExecutionStatesAsync(new ToolExecutionStateQuery(
            sessionId,
            threadId,
            agent.AgentId,
            CallId: "call-production")));
    }

    private static async Task<Fixture> CreateFixtureAsync(
        IConversationStore conversationStore,
        IApprovalStore approvalStore,
        IToolExecutionStateStore toolExecutionStateStore,
        ApprovalDecisionKind decision,
        bool includeTrailingMessages = true,
        int conversationWindowSize = 24,
        bool saveApproval = true,
        bool saveResolution = true,
        Func<ApprovalRequest, ApprovalRequest>? approvalTransform = null,
        ToolCall? leadingCall = null,
        ToolCall? trailingCall = null)
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-authority", "Authority", "Authority fixture.");
        SessionDescriptor session = new("session-authority", agent.AgentId, Epoch);
        ConversationThread thread = Thread(session, agent);
        ToolCall call = new("call-authority", "test.tool", "{\"value\":1}", "because");
        ToolCall[] declaredCalls = new[] { leadingCall, call, trailingCall }
            .Where(item => item is not null)
            .Cast<ToolCall>()
            .ToArray();
        MultimodalMessage assistant = Assistant("assistant-authority", declaredCalls);
        await conversationStore.AppendMessageAsync(thread.ThreadId, User("user-authority", "use a tool"));
        await conversationStore.AppendMessageAsync(thread.ThreadId, assistant);
        if (leadingCall is not null)
        {
            await conversationStore.AppendMessageAsync(thread.ThreadId, Tool("tool-leading", leadingCall));
        }

        if (includeTrailingMessages)
        {
            await conversationStore.AppendMessageAsync(
                thread.ThreadId,
                new MultimodalMessage(
                    "assistant-rejection-prose",
                    MessageRole.Assistant,
                    new MessagePart[] { new TextMessagePart("The pending action was not approved.") },
                    Epoch.AddMinutes(4)));
            await conversationStore.AppendMessageAsync(thread.ThreadId, User("user-next", "continue"));
        }

        const string approvalId = "approval-authority";
        const string checkpointId = "checkpoint-authority";
        IReadOnlyDictionary<string, string> metadata = IdentityMetadata(
            session,
            thread,
            agent,
            call,
            approvalId,
            checkpointId);
        WorkflowCheckpoint checkpoint = new(
            checkpointId,
            thread.ThreadId,
            session.SessionId,
            agent.AgentId,
            0,
            WorkflowCheckpointKind.AwaitingApproval,
            Epoch.AddMinutes(1),
            assistant.MessageId,
            approvalId,
            metadata);
        ApprovalRequest approval = new(
            approvalId,
            session,
            thread,
            ApprovalSubjectKind.ToolCall,
            "Test Tool",
            "Approve test tool.",
            Epoch.AddMinutes(1),
            checkpoint,
            new ToolDefinition(call.ToolId, "Test Tool", "Test.", ToolRiskLevel.High, true),
            call,
            metadata);
        approval = approvalTransform?.Invoke(approval) ?? approval;
        if (saveApproval)
        {
            await approvalStore.SaveAsync(approval);
        }

        if (saveApproval && saveResolution)
        {
            Dictionary<string, string> resolutionMetadata = new(metadata, StringComparer.OrdinalIgnoreCase)
            {
                [ApprovalMetadataKeys.ApprovalDecision] = decision.ToString(),
                [ApprovalMetadataKeys.ApprovalResolutionCode] = ApprovalResolutionCodes.FromDecision(decision),
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            };
            ApprovalDecisionCommitResult commit = await approvalStore.TryRecordDecisionAsync(
                approval,
                new ApprovalResolution(
                    approval.ApprovalId,
                    decision,
                    Epoch.AddMinutes(2),
                    Code: ApprovalResolutionCodes.FromDecision(decision),
                    Metadata: resolutionMetadata));
            Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, commit.Outcome);
        }

        DefaultMemoryContextPipeline pipeline = Pipeline(
            conversationStore,
            approvalStore,
            toolExecutionStateStore);
        MemoryContextRequest request = new(
            session,
            thread,
            agent,
            User("incoming", "incoming"),
            conversationWindowSize);
        return new Fixture(agent, session, thread, call, approval, pipeline, request);
    }

    private static ApprovalRequest MutateApprovalIdentity(ApprovalRequest approval, string mismatch)
    {
        return mismatch switch
        {
            "approval" => approval with { ApprovalId = "approval-wrong" },
            "call" => approval with { ToolCall = approval.ToolCall! with { CallId = "call-wrong" } },
            "tool" => approval with { ToolCall = approval.ToolCall! with { ToolId = "tool.wrong" } },
            "arguments" => approval with
            {
                ToolCall = approval.ToolCall! with { ArgumentsJson = "{\"changed\":true}" }
            },
            "session" => approval with
            {
                Session = approval.Session with { SessionId = "session-wrong" }
            },
            "thread" => approval with
            {
                Thread = approval.Thread with { ThreadId = "thread-wrong" }
            },
            "agent" => approval with
            {
                Session = approval.Session with { AgentId = "agent-wrong" }
            },
            "run" => approval with
            {
                Metadata = WithMetadata(
                    approval.Metadata!,
                    OrchestrationEventMetadataKeys.RunId,
                    "run-wrong")
            },
            "checkpoint" => approval with
            {
                Checkpoint = approval.Checkpoint with { CheckpointId = "checkpoint-wrong" }
            },
            "assistant" => approval with
            {
                Checkpoint = approval.Checkpoint with { LastAssistantMessageId = "assistant-wrong" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch), mismatch, null)
        };
    }

    private static IReadOnlyDictionary<string, string> WithMetadata(
        IReadOnlyDictionary<string, string> metadata,
        string key,
        string value)
    {
        Dictionary<string, string> changed = new(metadata, StringComparer.OrdinalIgnoreCase)
        {
            [key] = value
        };
        return changed;
    }

    private static ApprovalResolution MutateResolutionIdentity(
        ApprovalResolution resolution,
        string mismatch) =>
        mismatch switch
        {
            "approval" => resolution with { ApprovalId = "approval-wrong" },
            "code" => resolution with { Code = ApprovalResolutionCodes.Cancelled },
            "run" => resolution with
            {
                Metadata = WithMetadata(
                    resolution.Metadata!,
                    OrchestrationEventMetadataKeys.RunId,
                    "run-wrong")
            },
            "call" => resolution with
            {
                Metadata = WithMetadata(
                    resolution.Metadata!,
                    OrchestrationEventMetadataKeys.CallId,
                    "call-wrong")
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch), mismatch, null)
        };

    private static DefaultMemoryContextPipeline Pipeline(
        IConversationStore conversationStore,
        IApprovalStore approvalStore,
        IToolExecutionStateStore toolExecutionStateStore)
    {
        AuthorityDerivedToolCallProtocolCompletionComposer composer = new(
            approvalStore,
            toolExecutionStateStore);
        return new DefaultMemoryContextPipeline(
            conversationStore,
            null,
            null,
            null,
            null,
            composer,
            null);
    }

    private static IReadOnlyDictionary<string, string> IdentityMetadata(
        SessionDescriptor session,
        ConversationThread thread,
        AgentProfile agent,
        ToolCall call,
        string approvalId,
        string checkpointId) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.RunId] = "run-source-authority",
            [OrchestrationEventMetadataKeys.SessionId] = session.SessionId,
            [OrchestrationEventMetadataKeys.ThreadId] = thread.ThreadId,
            [OrchestrationEventMetadataKeys.AgentId] = agent.AgentId,
            [OrchestrationEventMetadataKeys.ToolId] = call.ToolId,
            [OrchestrationEventMetadataKeys.CallId] = call.CallId,
            [OrchestrationEventMetadataKeys.ApprovalId] = approvalId,
            [OrchestrationEventMetadataKeys.CheckpointId] = checkpointId
        };

    private static ConversationThread Thread(SessionDescriptor session, AgentProfile agent) =>
        new(
            "thread-authority",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            Epoch,
            Epoch);

    private static MultimodalMessage User(string id, string text) =>
        new(id, MessageRole.User, new MessagePart[] { new TextMessagePart(text) }, Epoch);

    private static MultimodalMessage Assistant(string id, params ToolCall[] calls) =>
        new(id, MessageRole.Assistant, new MessagePart[] { new TextMessagePart(string.Empty) }, Epoch, ToolCalls: calls);

    private static MultimodalMessage Tool(string id, ToolCall call) =>
        new(id, MessageRole.Tool, new MessagePart[] { new TextMessagePart("executed") }, Epoch, call.ToolId, call.CallId);

    private static string Snapshot(IEnumerable<MultimodalMessage> messages) =>
        string.Join("\n", messages.Select(MessageFingerprint));

    private static string MessageFingerprint(MultimodalMessage message) =>
        string.Join(
            "|",
            message.MessageId,
            message.Role,
            message.CreatedAtUtc.ToUnixTimeMilliseconds(),
            message.Name ?? string.Empty,
            message.ToolCallId ?? string.Empty,
            string.Join(",", message.ToolCalls?.Select(call =>
                $"{call.CallId}:{call.ToolId}:{call.ArgumentsJson}:{call.Reasoning}") ?? Array.Empty<string>()),
            message.GetPrimaryText());

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"AgentKernel-RejectedCompletion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record Fixture(
        AgentProfile Agent,
        SessionDescriptor Session,
        ConversationThread Thread,
        ToolCall Call,
        ApprovalRequest Approval,
        DefaultMemoryContextPipeline Pipeline,
        MemoryContextRequest Request);

    private sealed class CapturingQueuedModelClient : IModelClient
    {
        private readonly ConcurrentQueue<ModelCompletionResponse> _responses;

        public CapturingQueuedModelClient(params ModelCompletionResponse[] responses)
        {
            _responses = new ConcurrentQueue<ModelCompletionResponse>(responses);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (!_responses.TryDequeue(out ModelCompletionResponse? response))
            {
                throw new InvalidOperationException("No model response remains.");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class CountingToolExecutor : IToolExecutor
    {
        public int ExecutionCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "executed"));
        }
    }

    private class ForwardingApprovalStore : IApprovalStore
    {
        protected ForwardingApprovalStore(IApprovalStore inner)
        {
            Inner = inner;
        }

        protected IApprovalStore Inner { get; }

        public virtual Task SaveAsync(ApprovalRequest request, CancellationToken cancellationToken = default) =>
            Inner.SaveAsync(request, cancellationToken);

        public virtual Task<ApprovalRequest?> GetAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Inner.GetAsync(approvalId, cancellationToken);

        public virtual Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default) =>
            Inner.QueryAsync(query, cancellationToken);

        public virtual Task<ApprovalDecisionCommitResult> TryRecordDecisionAsync(
            ApprovalRequest expectedApproval,
            ApprovalResolution resolution,
            CancellationToken cancellationToken = default) =>
            Inner.TryRecordDecisionAsync(expectedApproval, resolution, cancellationToken);

        public virtual Task<ApprovalContinuationClaimResult> TryClaimContinuationAsync(
            ApprovalContinuationClaimRequest claim,
            CancellationToken cancellationToken = default) =>
            Inner.TryClaimContinuationAsync(claim, cancellationToken);

        public virtual Task<ApprovalResolution?> GetResolutionAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Inner.GetResolutionAsync(approvalId, cancellationToken);

        public virtual Task<ApprovalContinuation?> GetContinuationAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Inner.GetContinuationAsync(approvalId, cancellationToken);

        public virtual Task<ApprovalContinuationCompletionOutcome> TryMarkContinuationAppliedAsync(
            ApprovalContinuationClaimIdentity claim,
            DateTimeOffset appliedAtUtc,
            CancellationToken cancellationToken = default) =>
            Inner.TryMarkContinuationAppliedAsync(claim, appliedAtUtc, cancellationToken);
    }

    private sealed class ThrowingQueryApprovalStore : ForwardingApprovalStore
    {
        public ThrowingQueryApprovalStore(IApprovalStore inner)
            : base(inner)
        {
        }

        public override Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default) =>
            throw new IOException("authority unavailable");
    }

    private sealed class SaturatingApprovalStore : ForwardingApprovalStore
    {
        public SaturatingApprovalStore(IApprovalStore inner)
            : base(inner)
        {
        }

        public override async Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default)
        {
            List<ApprovalRequest> approvals = (await base.QueryAsync(query, cancellationToken)).ToList();
            ApprovalRequest template = Assert.Single(approvals);
            while (approvals.Count < 1000)
            {
                int index = approvals.Count;
                approvals.Add(template with
                {
                    ApprovalId = $"approval-padding-{index}",
                    ToolCall = template.ToolCall! with { CallId = $"call-padding-{index}" },
                    Checkpoint = template.Checkpoint with
                    {
                        LastAssistantMessageId = $"assistant-padding-{index}"
                    }
                });
            }

            return approvals;
        }
    }

    private sealed class CountingApprovalStore : ForwardingApprovalStore
    {
        public CountingApprovalStore(IApprovalStore inner)
            : base(inner)
        {
        }

        public int QueryCount { get; private set; }

        public int ResolutionReadCount { get; private set; }

        public int ContinuationReadCount { get; private set; }

        public override Task<IReadOnlyList<ApprovalRequest>> QueryAsync(
            ApprovalQuery query,
            CancellationToken cancellationToken = default)
        {
            QueryCount++;
            return base.QueryAsync(query, cancellationToken);
        }

        public override Task<ApprovalResolution?> GetResolutionAsync(
            string approvalId,
            CancellationToken cancellationToken = default)
        {
            ResolutionReadCount++;
            return base.GetResolutionAsync(approvalId, cancellationToken);
        }

        public override Task<ApprovalContinuation?> GetContinuationAsync(
            string approvalId,
            CancellationToken cancellationToken = default)
        {
            ContinuationReadCount++;
            return base.GetContinuationAsync(approvalId, cancellationToken);
        }
    }

    private sealed class ContradictoryContinuationApprovalStore : ForwardingApprovalStore
    {
        public ContradictoryContinuationApprovalStore(IApprovalStore inner)
            : base(inner)
        {
        }

        public override Task<ApprovalContinuation?> GetContinuationAsync(
            string approvalId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ApprovalContinuation?>(new ApprovalContinuation(
                approvalId,
                "claim-contradiction",
                "session-authority",
                "thread-authority",
                "agent-authority",
                "checkpoint-authority",
                "run-source-authority",
                "call-authority",
                Epoch.AddMinutes(2),
                ApprovalContinuationState.Claimed));
    }

    private sealed class MutatingResolutionApprovalStore : ForwardingApprovalStore
    {
        private readonly Func<ApprovalResolution, ApprovalResolution> _mutation;

        public MutatingResolutionApprovalStore(
            IApprovalStore inner,
            Func<ApprovalResolution, ApprovalResolution> mutation)
            : base(inner)
        {
            _mutation = mutation;
        }

        public override async Task<ApprovalResolution?> GetResolutionAsync(
            string approvalId,
            CancellationToken cancellationToken = default)
        {
            ApprovalResolution? resolution = await base.GetResolutionAsync(approvalId, cancellationToken);
            return resolution is null ? null : _mutation(resolution);
        }
    }
}
