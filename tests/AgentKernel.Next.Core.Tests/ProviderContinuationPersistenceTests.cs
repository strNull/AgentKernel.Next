using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentKernel.Next.Core.Tests;

public sealed class ProviderContinuationPersistenceTests
{
    private const string SessionId = "continuation-session";
    private const string ThreadId = "continuation-thread";
    private const string OpaqueMarker = "opaque-reasoning-sentinel-79563";
    private const string PayloadJson = "{\"items\":[{\"type\":\"reasoning\",\"encrypted_content\":\"" + OpaqueMarker + "\"}]}";

    [Theory]
    [InlineData("memory", false)]
    [InlineData("memory", true)]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    public async Task RawHistory_PreservesContinuationAndMessageAcrossReadsAndDurableReopen(
        string backend,
        bool includeResponseId)
    {
        using StoreFixture fixture = new(backend);
        await fixture.CreateThreadAsync();
        MultimodalMessage original = CreateMessage(includeResponseId);
        await fixture.Store.AppendMessageAsync(ThreadId, MultimodalMessageFactory.Text(MessageRole.User, "request"));
        await fixture.Store.AppendMessageAsync(ThreadId, original);
        await fixture.Store.AppendMessageAsync(ThreadId, MultimodalMessageFactory.ToolResult(
            new ToolResult("call-1", "test.tool", true, "tool result")));

        IReadOnlyList<MultimodalMessage> firstRead = await fixture.Store.GetMessagesAsync(ThreadId, int.MaxValue);
        Assert.Equal(3, firstRead.Count);
        Assert.Null(firstRead[0].ProviderContinuation);
        AssertMessage(original, firstRead[1]);
        Assert.Null(firstRead[2].ProviderContinuation);

        IAgentRuntimeStore reopened = fixture.Reopen();
        IReadOnlyList<MultimodalMessage> reopenedHistory = await reopened.GetMessagesAsync(ThreadId, int.MaxValue);
        Assert.Equal(firstRead.Select(message => message.MessageId), reopenedHistory.Select(message => message.MessageId));
        AssertMessage(original, reopenedHistory[1]);
        IReadOnlyList<MultimodalMessage> reread = await reopened.GetMessagesAsync(ThreadId, int.MaxValue);
        AssertMessage(original, reread[1]);
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    public async Task LegacyMessage_WithMissingOrNullContinuation_ReopensWithoutState(
        string backend,
        bool explicitNull)
    {
        using StoreFixture fixture = new(backend);
        await fixture.CreateThreadAsync();
        DateTimeOffset created = DateTimeOffset.Parse("2026-10-01T02:03:04+00:00");
        Dictionary<string, object?> legacy = new()
        {
            ["MessageId"] = "legacy-message",
            ["Role"] = MessageRole.Assistant,
            ["Parts"] = new[] { new { Kind = "text", Text = "legacy assistant" } },
            ["CreatedAtUtc"] = created,
            ["Name"] = "legacy-name",
            ["ToolCallId"] = null,
            ["ToolCalls"] = null
        };
        if (explicitNull)
            legacy["ProviderContinuation"] = null;

        await fixture.WriteLegacyMessageAsync(JsonSerializer.Serialize(legacy), created);
        MultimodalMessage restored = Assert.Single(await fixture.Reopen().GetMessagesAsync(ThreadId, int.MaxValue));

        Assert.Equal("legacy-message", restored.MessageId);
        Assert.Equal(MessageRole.Assistant, restored.Role);
        Assert.Equal("legacy assistant", restored.GetPrimaryText());
        Assert.Equal(created, restored.CreatedAtUtc);
        Assert.Equal("legacy-name", restored.Name);
        Assert.Null(restored.ProviderContinuation);
    }

    [Fact]
    public void PublicSerializationAndDiagnostics_DoNotExposeOpaquePayload()
    {
        MultimodalMessage message = CreateMessage(includeResponseId: true);
        ModelProviderContinuation continuation = Assert.IsType<ModelProviderContinuation>(message.ProviderContinuation);

        string messageJson = JsonSerializer.Serialize(message);
        Assert.DoesNotContain(nameof(MultimodalMessage.ProviderContinuation), messageJson);
        Assert.DoesNotContain(OpaqueMarker, messageJson);
        string continuationJson = JsonSerializer.Serialize(continuation);
        Assert.DoesNotContain(nameof(ModelProviderContinuation.PayloadJson), continuationJson);
        Assert.DoesNotContain(OpaqueMarker, continuationJson);
        Assert.DoesNotContain(OpaqueMarker, continuation.ToString());
        Assert.DoesNotContain(OpaqueMarker, message.ToString());
    }

    private static MultimodalMessage CreateMessage(bool includeResponseId)
    {
        const string messageId = "assistant-message";
        return new MultimodalMessage(
            messageId,
            MessageRole.Assistant,
            [
                new TextMessagePart("visible assistant text 蓝桥"),
                new StructuredDataMessagePart("application/json", "{\"visible\":true}"),
                new ImageMessagePart("image/png", [1, 2, 3], "image"),
                new BinaryMessagePart("application/octet-stream", [4, 5], "binary", "description"),
                new FileReferenceMessagePart("test-only-path", "file"),
                new ArtifactMessagePart(new("artifact", "test:artifact", "test", "display", "text/plain", 7), "artifact")
            ],
            DateTimeOffset.Parse("2026-10-01T02:03:04+00:00"),
            Name: "named-assistant",
            ToolCalls: [new ToolCall("call-1", "test.tool", "{\"value\":1}", "public tool reason")])
        {
            ProviderContinuation = new ModelProviderContinuation(
                "openai-responses-v1",
                "provider-configuration-fingerprint",
                SessionId,
                ThreadId,
                messageId,
                "sha256:" + new string('a', 64),
                PayloadJson,
                includeResponseId ? "response-1" : null)
        };
    }

    private static void AssertMessage(MultimodalMessage expected, MultimodalMessage actual)
    {
        Assert.Equal(expected.MessageId, actual.MessageId);
        Assert.Equal(expected.Role, actual.Role);
        Assert.Equal(expected.CreatedAtUtc, actual.CreatedAtUtc);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.ToolCallId, actual.ToolCallId);
        Assert.Equal(JsonSerializer.Serialize(expected.ToolCalls), JsonSerializer.Serialize(actual.ToolCalls));
        Assert.Equal(expected.Parts.Count, actual.Parts.Count);
        for (int index = 0; index < expected.Parts.Count; index++)
        {
            Assert.Equal(expected.Parts[index].GetType(), actual.Parts[index].GetType());
            Assert.Equal(
                JsonSerializer.Serialize(expected.Parts[index], expected.Parts[index].GetType()),
                JsonSerializer.Serialize(actual.Parts[index], actual.Parts[index].GetType()));
        }

        ModelProviderContinuation expectedState = Assert.IsType<ModelProviderContinuation>(expected.ProviderContinuation);
        ModelProviderContinuation actualState = Assert.IsType<ModelProviderContinuation>(actual.ProviderContinuation);
        Assert.Equal(expectedState.Format, actualState.Format);
        Assert.Equal(expectedState.ProviderConfigurationFingerprint, actualState.ProviderConfigurationFingerprint);
        Assert.Equal(expectedState.SessionId, actualState.SessionId);
        Assert.Equal(expectedState.ThreadId, actualState.ThreadId);
        Assert.Equal(expectedState.MessageId, actualState.MessageId);
        Assert.Equal(expectedState.CanonicalMessageFingerprint, actualState.CanonicalMessageFingerprint);
        Assert.Equal(expectedState.PayloadJson, actualState.PayloadJson);
        Assert.Equal(expectedState.ProviderResponseId, actualState.ProviderResponseId);
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _backend;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-continuation-" + Guid.NewGuid().ToString("N"));
        private string DatabasePath => Path.Combine(_root, "kernel.db");

        public StoreFixture(string backend)
        {
            _backend = backend;
            Directory.CreateDirectory(_root);
            Store = Open();
        }

        public IAgentRuntimeStore Store { get; }

        public IAgentRuntimeStore Reopen() => _backend == "memory" ? Store : Open();

        public async Task CreateThreadAsync()
        {
            SessionDescriptor session = await Store.GetOrCreateSessionAsync(
                SessionId, AgentProfile.CreateBasic("agent", "Agent", "test"));
            await Store.GetOrCreateAsync(session, ThreadId);
        }

        public async Task WriteLegacyMessageAsync(string json, DateTimeOffset created)
        {
            if (_backend == "file")
            {
                await File.WriteAllTextAsync(Path.Combine(_root, "threads", ThreadId, "messages.json"), "[" + json + "]");
                return;
            }

            Assert.Equal("sqlite", _backend);
            await using SqliteConnection connection = new(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Pooling = false
            }.ToString());
            await connection.OpenAsync();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "INSERT INTO messages (thread_id, message_id, created_at_utc, json) VALUES ($thread, $message, $created, $json)";
            command.Parameters.AddWithValue("$thread", ThreadId);
            command.Parameters.AddWithValue("$message", "legacy-message");
            command.Parameters.AddWithValue("$created", created.ToString("O"));
            command.Parameters.AddWithValue("$json", json);
            await command.ExecuteNonQueryAsync();
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private IAgentRuntimeStore Open() => _backend switch
        {
            "memory" => new InMemoryAgentRuntimeStore(),
            "file" => new FileSystemAgentStore(_root),
            "sqlite" => new SqliteAgentStore(DatabasePath),
            _ => throw new ArgumentOutOfRangeException(nameof(_backend))
        };
    }
}
