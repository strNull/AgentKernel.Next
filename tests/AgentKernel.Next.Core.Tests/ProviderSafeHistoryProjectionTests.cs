using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ProviderSafeHistoryProjectionTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(26, 3)]
    [InlineData(30, 8)]
    public void ProductShapedUnsafeCutoffs_SelectValidCompleteSuffix(
        int rawMessageCount,
        int expectedFirstRawIndex)
    {
        IReadOnlyList<MultimodalMessage> fullTranscript = CreateProductShapedTranscript();
        IReadOnlyList<MultimodalMessage> rawTranscript = fullTranscript.Take(rawMessageCount).ToArray();
        string before = Snapshot(rawTranscript);

        Assert.Equal(MessageRole.Tool, rawTranscript.TakeLast(24).First().Role);

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            rawTranscript,
            targetMessageCount: 24);

        Assert.Equal($"message-{expectedFirstRawIndex:00}", selection.Messages[0].MessageId);
        Assert.NotEqual(MessageRole.Tool, selection.Messages[0].Role);
        Assert.True(selection.Messages.Count <= 24);
        Assert.False(selection.ExceedsTargetMessageCount);
        ProviderMessageProtocol.Validate(selection.Messages);
        Assert.Equal(before, Snapshot(rawTranscript));
    }

    [Fact]
    public void Convergence_ExactProductThirtyMessageShapeRemainsProtocolSafeAndReadOnly()
    {
        IReadOnlyList<MultimodalMessage> rawTranscript = CreateProductShapedTranscript();
        string before = Snapshot(rawTranscript);

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            rawTranscript,
            targetMessageCount: 24);

        Assert.Equal(30, rawTranscript.Count);
        Assert.Equal("message-08", selection.Messages[0].MessageId);
        Assert.Equal(22, selection.Messages.Count);
        Assert.Equal(before, Snapshot(rawTranscript));
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(12)]
    [InlineData(11)]
    public void CutoffInsideAnyMultiToolResult_DropsProtocolUnitWhole(int targetMessageCount)
    {
        List<MultimodalMessage> transcript = new();
        for (int index = 0; index < 10; index++)
        {
            transcript.Add(Text(index, index % 2 == 0 ? MessageRole.User : MessageRole.Assistant));
        }

        ToolCall[] calls =
        [
            Call("multi-a"),
            Call("multi-b"),
            Call("multi-c")
        ];
        transcript.Add(Assistant(10, calls));
        transcript.Add(Tool(11, calls[0].CallId));
        transcript.Add(Tool(12, calls[1].CallId));
        transcript.Add(Tool(13, calls[2].CallId));
        for (int index = 14; index < 24; index++)
        {
            transcript.Add(Text(index, index % 2 == 0 ? MessageRole.User : MessageRole.Assistant));
        }

        Assert.Equal(MessageRole.Tool, transcript.TakeLast(targetMessageCount).First().Role);

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            transcript,
            targetMessageCount);

        Assert.Equal("message-14", selection.Messages[0].MessageId);
        Assert.DoesNotContain(selection.Messages, message => message.MessageId is "message-10" or "message-11" or "message-12" or "message-13");
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    [Fact]
    public void PureChat_PreservesExactTakeLastSemantics()
    {
        MultimodalMessage[] transcript = Enumerable.Range(0, 40)
            .Select(index => Text(index, index % 2 == 0 ? MessageRole.User : MessageRole.Assistant))
            .ToArray();

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            transcript,
            targetMessageCount: 24);

        Assert.Equal(transcript.TakeLast(24).Select(message => message.MessageId), selection.Messages.Select(message => message.MessageId));
        Assert.Equal(24, selection.SelectedProtocolUnitCount);
        Assert.False(selection.ExceedsTargetMessageCount);
    }

    [Fact]
    public void LatestOversizedToolGroup_IsIncludedWholeAsSoftOverrun()
    {
        List<MultimodalMessage> transcript = [Text(0, MessageRole.User)];
        ToolCall[] calls = Enumerable.Range(0, 25)
            .Select(index => Call($"oversized-{index:00}"))
            .ToArray();
        transcript.Add(Assistant(1, calls));
        for (int index = 0; index < calls.Length; index++)
        {
            transcript.Add(Tool(index + 2, calls[index].CallId));
        }

        ProtocolHistorySelection selection = ProviderMessageProtocol.SelectConversationHistory(
            transcript,
            targetMessageCount: 24);

        Assert.Equal(26, selection.Messages.Count);
        Assert.Equal(MessageRole.Assistant, selection.Messages[0].Role);
        Assert.Equal(25, selection.Messages[0].ToolCalls?.Count);
        Assert.Equal(25, selection.Messages.Count(message => message.Role == MessageRole.Tool));
        Assert.True(selection.ExceedsTargetMessageCount);
        Assert.Equal(1, selection.SelectedProtocolUnitCount);
        ProviderMessageProtocol.Validate(selection.Messages);
    }

    [Fact]
    public void RepeatedSelection_IsDeterministicAndReadOnly()
    {
        IReadOnlyList<MultimodalMessage> transcript = CreateProductShapedTranscript();
        string before = Snapshot(transcript);

        ProtocolHistorySelection first = ProviderMessageProtocol.SelectConversationHistory(transcript, 24);
        ProtocolHistorySelection second = ProviderMessageProtocol.SelectConversationHistory(transcript, 24);

        Assert.Equal(first.RawMessageCount, second.RawMessageCount);
        Assert.Equal(first.ProtocolUnitCount, second.ProtocolUnitCount);
        Assert.Equal(first.SelectedProtocolUnitCount, second.SelectedProtocolUnitCount);
        Assert.Equal(first.TargetMessageCount, second.TargetMessageCount);
        Assert.Equal(first.ExceedsTargetMessageCount, second.ExceedsTargetMessageCount);
        Assert.Equal(
            first.Messages.Select(message => message.MessageId),
            second.Messages.Select(message => message.MessageId));
        Assert.Equal(before, Snapshot(transcript));
    }

    [Theory]
    [MemberData(nameof(InvalidHistoryCases))]
    public void InvalidRawHistory_FailsWithStableLocalCode(
        IReadOnlyList<MultimodalMessage> transcript,
        string expectedCode)
    {
        ModelMessageStructureException exception = Assert.Throws<ModelMessageStructureException>(
            () => ProviderMessageProtocol.SelectConversationHistory(transcript, 24));

        Assert.Equal(expectedCode, exception.Issue.Code);
        Assert.StartsWith(expectedCode, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-output", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pipeline_ReadsRawHistoryOnce_SelectsLinearlyAndPreservesRagOrdering()
    {
        MultimodalMessage[] transcript = Enumerable.Range(0, 5000)
            .Select(index => Text(index, index % 2 == 0 ? MessageRole.User : MessageRole.Assistant))
            .ToArray();
        RecordingConversationStore store = new(transcript);
        DefaultMemoryContextPipeline pipeline = new(
            store,
            new FixedEmbeddingGenerator(),
            new FixedVectorMemoryStore());
        (AgentProfile agent, SessionDescriptor session, ConversationThread thread) = CreateContext("linear");

        MemoryContextEnvelope envelope = await pipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            Text(5000, MessageRole.User),
            ConversationWindowSize: 24,
            Collection: "memory"));

        Assert.Equal(1, store.GetMessagesCallCount);
        Assert.Equal(int.MaxValue, store.LastRequestedTake);
        Assert.Equal(24, envelope.ConversationWindow.Count);
        Assert.Equal("message-4976", envelope.ConversationWindow[0].MessageId);
        Assert.Equal(MessageRole.System, envelope.ModelMessages[0].Role);
        Assert.Equal("memory", envelope.ModelMessages[0].Name);
        Assert.Equal(
            envelope.ConversationWindow.Select(message => message.MessageId),
            envelope.ModelMessages.Skip(1).Select(message => message.MessageId));
    }

    [Fact]
    public async Task BuiltInStores_ProjectSameProductShapedSuffixWithoutRawMutation()
    {
        await AssertStoreProjectionAsync(new InMemoryConversationStore());

        string fileRoot = CreateTempDirectory();
        try
        {
            await AssertStoreProjectionAsync(new FileSystemAgentStore(fileRoot));
        }
        finally
        {
            Directory.Delete(fileRoot, recursive: true);
        }

        string sqliteRoot = CreateTempDirectory();
        try
        {
            await AssertStoreProjectionAsync(new SqliteAgentStore(Path.Combine(sqliteRoot, "kernel.db")));
        }
        finally
        {
            Directory.Delete(sqliteRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteStore_DoesNotSilentlyClampExistingTakeContractAtOneThousand()
    {
        string root = CreateTempDirectory();
        try
        {
            SqliteAgentStore store = new(Path.Combine(root, "kernel.db"));
            const string threadId = "thread-sqlite-full-history";
            for (int index = 0; index < 1001; index++)
            {
                await store.AppendMessageAsync(threadId, Text(index, MessageRole.User));
            }

            IReadOnlyList<MultimodalMessage> messages = await store.GetMessagesAsync(threadId, int.MaxValue);

            Assert.Equal(1001, messages.Count);
            Assert.Equal("message-00", messages[0].MessageId);
            Assert.Equal("message-1000", messages[^1].MessageId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static IEnumerable<object[]> InvalidHistoryCases()
    {
        ToolCall callA = Call("invalid-a");
        ToolCall callB = Call("invalid-b");

        yield return
        [
            new[] { Tool(0, callA.CallId, "secret-output") },
            ModelMessageStructureIssueCodes.OrphanToolResult
        ];
        yield return
        [
            new[] { Assistant(0, callA, callB), Tool(1, callA.CallId, "secret-output") },
            ModelMessageStructureIssueCodes.IncompleteToolGroup
        ];
        yield return
        [
            new[] { Assistant(0, callA, callA), Tool(1, callA.CallId), Tool(2, callA.CallId) },
            ModelMessageStructureIssueCodes.DuplicateToolCallId
        ];
        yield return
        [
            new[]
            {
                Assistant(0, callA),
                Tool(1, callA.CallId),
                Text(2, MessageRole.User),
                Assistant(3, callA),
                Tool(4, callA.CallId)
            },
            ModelMessageStructureIssueCodes.DuplicateToolCallId
        ];
        yield return
        [
            new[] { Assistant(0, callA, callB), Tool(1, callA.CallId), Tool(2, callA.CallId) },
            ModelMessageStructureIssueCodes.DuplicateToolResult
        ];
        yield return
        [
            new[] { Assistant(0, callA), Tool(1, "unknown-call", "secret-output") },
            ModelMessageStructureIssueCodes.UnknownToolResultCallId
        ];
        yield return
        [
            new[] { Assistant(0, callA, callB), Tool(1, callB.CallId), Tool(2, callA.CallId) },
            ModelMessageStructureIssueCodes.ToolResultOrderMismatch
        ];
        yield return
        [
            new[] { Assistant(0, callA), Text(1, MessageRole.User) },
            ModelMessageStructureIssueCodes.UnexpectedMessageInToolGroup
        ];
        yield return
        [
            new[] { Assistant(0, new ToolCall(string.Empty, "test.tool", "{}")) },
            ModelMessageStructureIssueCodes.ToolCallIdRequired
        ];
        yield return
        [
            new[] { Assistant(0, callA), Tool(1, string.Empty, "secret-output") },
            ModelMessageStructureIssueCodes.ToolResultCallIdRequired
        ];
    }

    private static async Task AssertStoreProjectionAsync(IConversationStore store)
    {
        IReadOnlyList<MultimodalMessage> transcript = CreateProductShapedTranscript();
        const string threadId = "thread-product-shape";
        foreach (MultimodalMessage message in transcript)
        {
            await store.AppendMessageAsync(threadId, message);
        }

        string before = Snapshot(await store.GetMessagesAsync(threadId, int.MaxValue));
        (AgentProfile agent, SessionDescriptor session, ConversationThread thread) = CreateContext("product-shape");
        thread = thread with { ThreadId = threadId };
        DefaultMemoryContextPipeline pipeline = new(store);

        MemoryContextEnvelope envelope = await pipeline.BuildAsync(new MemoryContextRequest(
            session,
            thread,
            agent,
            Text(30, MessageRole.User),
            ConversationWindowSize: 24));

        Assert.Equal("message-08", envelope.ConversationWindow[0].MessageId);
        ProviderMessageProtocol.Validate(envelope.ConversationWindow);
        Assert.Equal(before, Snapshot(await store.GetMessagesAsync(threadId, int.MaxValue)));
    }

    private static IReadOnlyList<MultimodalMessage> CreateProductShapedTranscript()
    {
        ToolCall single = Call("single");
        ToolCall multiA = Call("multi-a");
        ToolCall multiB = Call("multi-b");
        List<MultimodalMessage> messages =
        [
            Text(0, MessageRole.User),
            Assistant(1, single),
            Tool(2, single.CallId),
            Text(3, MessageRole.User),
            Text(4, MessageRole.Assistant),
            Assistant(5, multiA, multiB),
            Tool(6, multiA.CallId),
            Tool(7, multiB.CallId)
        ];

        for (int index = 8; index < 30; index++)
        {
            messages.Add(Text(index, index % 2 == 0 ? MessageRole.User : MessageRole.Assistant));
        }

        return messages;
    }

    private static MultimodalMessage Text(int index, MessageRole role)
    {
        return new MultimodalMessage(
            $"message-{index:00}",
            role,
            new[] { new TextMessagePart($"text-{index:00}") },
            Epoch.AddSeconds(index));
    }

    private static MultimodalMessage Assistant(int index, params ToolCall[] calls)
    {
        return new MultimodalMessage(
            $"message-{index:00}",
            MessageRole.Assistant,
            new[] { new TextMessagePart(string.Empty) },
            Epoch.AddSeconds(index),
            ToolCalls: calls);
    }

    private static MultimodalMessage Tool(int index, string callId, string text = "result")
    {
        return new MultimodalMessage(
            $"message-{index:00}",
            MessageRole.Tool,
            new[] { new TextMessagePart(text) },
            Epoch.AddSeconds(index),
            "test.tool",
            callId);
    }

    private static ToolCall Call(string callId)
    {
        return new ToolCall(callId, "test.tool", "{}");
    }

    private static string Snapshot(IEnumerable<MultimodalMessage> messages)
    {
        return string.Join(
            "\n",
            messages.Select(message => string.Join(
                "|",
                message.MessageId,
                message.Role,
                message.ToolCallId ?? string.Empty,
                string.Join(",", message.ToolCalls?.Select(call => call.CallId) ?? Array.Empty<string>()),
                message.GetPrimaryText())));
    }

    private static (AgentProfile Agent, SessionDescriptor Session, ConversationThread Thread) CreateContext(string suffix)
    {
        AgentProfile agent = AgentProfile.CreateBasic($"agent-{suffix}", "F0 Test", "F0 test agent.");
        SessionDescriptor session = new($"session-{suffix}", agent.AgentId, Epoch);
        ConversationThread thread = new(
            $"thread-{suffix}",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            Epoch,
            Epoch);
        return (agent, session, thread);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"AgentKernel-Formal-F0-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class RecordingConversationStore : IConversationStore
    {
        private readonly IReadOnlyList<MultimodalMessage> _messages;

        public RecordingConversationStore(IReadOnlyList<MultimodalMessage> messages)
        {
            _messages = messages;
        }

        public int GetMessagesCallCount { get; private set; }

        public int LastRequestedTake { get; private set; }

        public Task<SessionDescriptor> GetOrCreateSessionAsync(
            string sessionId,
            AgentProfile agent,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SessionDescriptor(sessionId, agent.AgentId, Epoch));
        }

        public Task<SessionDescriptor?> GetSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<SessionDescriptor?>(null);
        }

        public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
            SessionQuery query,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<SessionDescriptor>>(Array.Empty<SessionDescriptor>());
        }

        public Task AppendMessageAsync(
            string threadId,
            MultimodalMessage message,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<MultimodalMessage>> GetMessagesAsync(
            string threadId,
            int take,
            CancellationToken cancellationToken = default)
        {
            GetMessagesCallCount++;
            LastRequestedTake = take;
            return Task.FromResult<IReadOnlyList<MultimodalMessage>>(
                _messages.TakeLast(Math.Max(take, 1)).ToArray());
        }
    }

    private sealed class FixedEmbeddingGenerator : IEmbeddingGenerator
    {
        public Task<IReadOnlyList<float>> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<float>>(new[] { 1f });
        }
    }

    private sealed class FixedVectorMemoryStore : IVectorMemoryStore
    {
        public Task UpsertAsync(
            MemoryDocument document,
            IReadOnlyList<float> embedding,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<MemoryDocument?> GetAsync(
            string collection,
            string documentId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<MemoryDocument?>(null);
        }

        public Task<IReadOnlyList<MemoryDocument>> QueryAsync(
            MemoryDocumentQuery query,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<MemoryDocument>>(Array.Empty<MemoryDocument>());
        }

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            VectorMemorySearchRequest request,
            CancellationToken cancellationToken = default)
        {
            MemoryDocument document = new("memory-1", request.Collection, "bounded memory evidence");
            return Task.FromResult<IReadOnlyList<MemorySearchResult>>(
                new[] { new MemorySearchResult(document, 1) });
        }

        public Task<bool> DeleteAsync(
            string collection,
            string documentId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(false);
        }
    }
}
