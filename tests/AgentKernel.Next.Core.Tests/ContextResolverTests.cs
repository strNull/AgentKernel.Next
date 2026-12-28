using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ContextResolverTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 7, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Resolve_UniqueValidEvidence_ReturnsResolved()
    {
        DefaultContextResolver resolver = CreateResolver();
        ContextRequest request = CreateRequest();
        ContextEvidence evidence = CreateEvidence("evidence-1", "hash-1", "Rule A");

        ContextResolution result = resolver.Resolve(request, new[] { evidence });

        Assert.Equal(ContextResolutionStatus.Resolved, result.Status);
        Assert.Single(result.Evidence);
        Assert.Equal("evidence-1", result.Evidence[0].EvidenceId);
        Assert.Contains(result.Evaluations, item =>
            item.EvidenceId == "evidence-1" && item.Disposition == ContextEvidenceDisposition.Accepted);
    }

    [Fact]
    public void Resolve_SameLevelConflictingEvidence_ReturnsConflictRegardlessOfConfidence()
    {
        DefaultContextResolver resolver = CreateResolver();
        ContextEvidence first = CreateEvidence("evidence-1", "hash-1", "Rule A", confidence: 0.95);
        ContextEvidence second = CreateEvidence("evidence-2", "hash-2", "Rule B", confidence: 0.40);

        ContextResolution result = resolver.Resolve(CreateRequest(), new[] { first, second });

        Assert.Equal(ContextResolutionStatus.Conflict, result.Status);
        Assert.Empty(result.Evidence);
        Assert.Equal(2, result.CandidateEvidence.Count);
        Assert.All(result.Evaluations, item => Assert.Equal(ContextEvidenceDisposition.Conflict, item.Disposition));
    }

    [Fact]
    public void Resolve_ExpiredEvidence_ReturnsInsufficient()
    {
        DefaultContextResolver resolver = CreateResolver();
        ContextEvidence expired = CreateEvidence("evidence-1", "hash-1", "Rule A") with
        {
            ExpiresAtUtc = Now.AddMinutes(-1)
        };

        ContextResolution result = resolver.Resolve(CreateRequest(), new[] { expired });

        Assert.Equal(ContextResolutionStatus.Insufficient, result.Status);
        Assert.Empty(result.Evidence);
        Assert.Contains(result.Evaluations, item => item.Disposition == ContextEvidenceDisposition.Expired);
    }

    [Fact]
    public void Resolve_ScopeMismatch_RejectsEvidence()
    {
        DefaultContextResolver resolver = CreateResolver();
        ContextEvidence otherScope = CreateEvidence("evidence-1", "hash-1", "Rule A") with
        {
            Scope = new ContextScope("thread", "thread-other")
        };

        ContextResolution result = resolver.Resolve(CreateRequest(), new[] { otherScope });

        Assert.Equal(ContextResolutionStatus.Insufficient, result.Status);
        Assert.Empty(result.CandidateEvidence);
        Assert.Contains(result.Evaluations, item => item.Disposition == ContextEvidenceDisposition.ScopeMismatch);
    }

    [Fact]
    public void Resolve_DuplicateContentHash_MergesProvenance()
    {
        DefaultContextResolver resolver = CreateResolver();
        ContextEvidence first = CreateEvidence(
            "evidence-1",
            "same-hash",
            "Rule A",
            providerId: "provider-a",
            confidence: 0.70);
        ContextEvidence second = CreateEvidence(
            "evidence-2",
            "SAME-HASH",
            "Rule A",
            providerId: "provider-b",
            confidence: 0.90);

        ContextResolution result = resolver.Resolve(CreateRequest(), new[] { first, second });

        Assert.Equal(ContextResolutionStatus.Resolved, result.Status);
        ContextEvidence selected = Assert.Single(result.Evidence);
        Assert.Equal("evidence-2", selected.EvidenceId);
        Assert.Equal(2, selected.Provenance.Count);
        Assert.Contains(selected.Provenance, item => item.ProviderId == "provider-a");
        Assert.Contains(selected.Provenance, item => item.ProviderId == "provider-b");
        Assert.Contains(result.Evaluations, item =>
            item.EvidenceId == "evidence-1" && item.Disposition == ContextEvidenceDisposition.Duplicate);
    }

    private static DefaultContextResolver CreateResolver()
    {
        return new DefaultContextResolver(new FixedTimeProvider(Now));
    }

    private static ContextRequest CreateRequest()
    {
        return new ContextRequest(
            "request-1",
            "run-1",
            "session-1",
            "thread-1",
            "agent-1",
            "Find the applicable rule.",
            DesiredEvidenceKinds: new[] { "rule" },
            Scope: new ContextScope("thread", "thread-1"));
    }

    private static ContextEvidence CreateEvidence(
        string evidenceId,
        string contentHash,
        string text,
        string providerId = "provider-1",
        double confidence = 0.80)
    {
        return new ContextEvidence(
            evidenceId,
            "rule",
            "test",
            new ContextScope("thread", "thread-1"),
            Now.AddMinutes(-5),
            Now.AddMinutes(-10),
            confidence,
            new[]
            {
                new ContextEvidenceProvenance(
                    ProviderId: providerId,
                    ResourceId: $"resource-{evidenceId}",
                    ContentHash: contentHash)
            },
            new MessagePart[] { new TextMessagePart(text) });
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }
    }
}
