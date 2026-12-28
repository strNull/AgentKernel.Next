using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ContextProviderTests
{
    [Fact]
    public void Registry_FiltersProvidersByRequestedEvidenceKindWithoutInvokingThem()
    {
        TestContextProvider ruleProvider = new("provider-rule", new[] { "rule" });
        TestContextProvider documentProvider = new("provider-document", new[] { "document" });
        ContextProviderRegistry registry = new(new IContextProvider[] { documentProvider, ruleProvider });

        IReadOnlyList<IContextProvider> providers = registry.GetProviders(CreateRequest("RULE"));

        IContextProvider provider = Assert.Single(providers);
        Assert.Same(ruleProvider, provider);
        Assert.Equal(0, ruleProvider.BuildCallCount);
        Assert.Equal(0, ruleProvider.ConvertResultCount);
        Assert.Equal(0, documentProvider.BuildCallCount);
        Assert.Equal(0, documentProvider.ConvertResultCount);
    }

    [Fact]
    public void Registry_RejectsDuplicateProviderIdsCaseInsensitively()
    {
        IContextProvider first = new TestContextProvider("provider-1", new[] { "rule" });
        IContextProvider duplicate = new TestContextProvider("PROVIDER-1", new[] { "document" });

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            new ContextProviderRegistry(new[] { first, duplicate }));

        Assert.Contains("already been registered", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Registry_LooksUpProviderIdCaseInsensitively()
    {
        TestContextProvider expected = new("provider-1", new[] { "rule" });
        ContextProviderRegistry registry = new(new[] { expected });

        bool found = registry.TryGetProvider("PROVIDER-1", out IContextProvider? provider);

        Assert.True(found);
        Assert.Same(expected, provider);
    }

    [Fact]
    public void Provider_BuildsStandardToolCallWithoutExecutingTool()
    {
        TestContextProvider provider = new("provider-rule", new[] { "rule" });
        ContextRequest request = CreateRequest("rule");

        ToolCall call = provider.BuildToolCall(request);

        Assert.Equal("context.lookup", call.ToolId);
        Assert.Equal(1, provider.BuildCallCount);
        Assert.Equal(0, provider.ConvertResultCount);
        using JsonDocument arguments = JsonDocument.Parse(call.ArgumentsJson);
        Assert.Equal(request.RequestId, arguments.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(request.Query, arguments.RootElement.GetProperty("query").GetString());
    }

    [Fact]
    public void Provider_ConvertsExecutedToolResultToEvidenceWithToolProvenance()
    {
        TestContextProvider provider = new("provider-rule", new[] { "rule" });
        ContextRequest request = CreateRequest("rule");
        ToolCall call = provider.BuildToolCall(request);
        ToolResult result = new(
            call.CallId,
            call.ToolId,
            true,
            "Resolved rule text.",
            CompletedAtUtc: new DateTimeOffset(2026, 8, 8, 1, 0, 0, TimeSpan.Zero));

        IReadOnlyList<ContextEvidence> evidence = provider.ConvertToolResult(request, call, result);

        ContextEvidence item = Assert.Single(evidence);
        Assert.Equal("rule", item.EvidenceKind);
        Assert.Equal("Resolved rule text.", Assert.IsType<TextMessagePart>(Assert.Single(item.Content)).Text);
        ContextEvidenceProvenance provenance = Assert.Single(item.Provenance);
        Assert.Equal(provider.ProviderId, provenance.ProviderId);
        Assert.Equal(call.ToolId, provenance.ToolId);
        Assert.Equal(call.CallId, provenance.ToolCallId);
        Assert.Equal(1, provider.ConvertResultCount);
    }

    private static ContextRequest CreateRequest(string evidenceKind)
    {
        return new ContextRequest(
            "request-1",
            "run-1",
            "session-1",
            "thread-1",
            "agent-1",
            "Find the applicable context.",
            DesiredEvidenceKinds: new[] { evidenceKind },
            Scope: new ContextScope("thread", "thread-1"));
    }

    private sealed class TestContextProvider : IContextProvider
    {
        public TestContextProvider(string providerId, IReadOnlyList<string> supportedEvidenceKinds)
        {
            ProviderId = providerId;
            SupportedEvidenceKinds = supportedEvidenceKinds;
        }

        public string ProviderId { get; }

        public IReadOnlyList<string> SupportedEvidenceKinds { get; }

        public int BuildCallCount { get; private set; }

        public int ConvertResultCount { get; private set; }

        public ToolCall BuildToolCall(ContextRequest request)
        {
            BuildCallCount++;
            string arguments = JsonSerializer.Serialize(new
            {
                requestId = request.RequestId,
                query = request.Query
            });

            return new ToolCall(
                $"call-{request.RequestId}",
                "context.lookup",
                arguments,
                "Acquire context evidence through the existing tool runtime.");
        }

        public IReadOnlyList<ContextEvidence> ConvertToolResult(
            ContextRequest request,
            ToolCall toolCall,
            ToolResult toolResult)
        {
            ConvertResultCount++;
            if (!toolResult.Success)
            {
                return Array.Empty<ContextEvidence>();
            }

            return new[]
            {
                new ContextEvidence(
                    $"evidence-{toolResult.CallId}",
                    SupportedEvidenceKinds[0],
                    ProviderId,
                    request.Scope,
                    toolResult.CompletedAtUtc ?? DateTimeOffset.UnixEpoch,
                    toolResult.CompletedAtUtc,
                    0.8,
                    new[]
                    {
                        new ContextEvidenceProvenance(
                            ProviderId: ProviderId,
                            ToolId: toolCall.ToolId,
                            ToolCallId: toolCall.CallId,
                            ContentHash: "test-hash")
                    },
                    new MessagePart[] { new TextMessagePart(toolResult.Output) })
            };
        }
    }
}
