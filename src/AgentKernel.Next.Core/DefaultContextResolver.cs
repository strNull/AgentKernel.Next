using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Conservative, deterministic resolver for context evidence that has already been acquired.
/// </summary>
public sealed class DefaultContextResolver : IContextResolver
{
    private readonly TimeProvider _timeProvider;

    public DefaultContextResolver(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ContextResolution Resolve(
        ContextRequest request,
        IReadOnlyList<ContextEvidence> evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(evidence);

        if (cancellationToken.IsCancellationRequested)
        {
            return new ContextResolution(
                ContextResolutionStatus.Cancelled,
                Array.Empty<ContextEvidence>(),
                Array.Empty<ContextEvidence>(),
                Array.Empty<ContextEvidenceEvaluation>(),
                "Context resolution was cancelled.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<ContextEvidenceEvaluation> evaluations = new();
        List<ContextEvidence> eligible = new();

        foreach (ContextEvidence candidate in evidence)
        {
            if (!IsValid(candidate, out string? validationError))
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    candidate.EvidenceId,
                    ContextEvidenceDisposition.Invalid,
                    validationError!));

                return new ContextResolution(
                    ContextResolutionStatus.Failed,
                    Array.Empty<ContextEvidence>(),
                    Array.Empty<ContextEvidence>(),
                    evaluations,
                    "One or more context evidence items are invalid.");
            }

            if (!ScopeMatches(request.Scope, candidate.Scope))
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    candidate.EvidenceId,
                    ContextEvidenceDisposition.ScopeMismatch,
                    "Evidence scope does not match the requested context scope."));
                continue;
            }

            if (!KindMatches(request.DesiredEvidenceKinds, candidate.EvidenceKind))
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    candidate.EvidenceId,
                    ContextEvidenceDisposition.EvidenceKindMismatch,
                    "Evidence kind was not requested."));
                continue;
            }

            if (IsExpired(candidate, now))
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    candidate.EvidenceId,
                    ContextEvidenceDisposition.Expired,
                    "Evidence is expired or no longer effective."));
                continue;
            }

            if (candidate.EffectiveFromUtc is not null && candidate.EffectiveFromUtc > now)
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    candidate.EvidenceId,
                    ContextEvidenceDisposition.NotYetEffective,
                    "Evidence is not effective yet."));
                continue;
            }

            eligible.Add(candidate);
        }

        IReadOnlyList<ContextEvidence> deduplicated = Deduplicate(eligible, evaluations);

        if (deduplicated.Count == 0 || HasMissingRequestedKinds(request.DesiredEvidenceKinds, deduplicated))
        {
            return new ContextResolution(
                ContextResolutionStatus.Insufficient,
                Array.Empty<ContextEvidence>(),
                deduplicated,
                evaluations,
                "No complete set of valid context evidence satisfies the request.");
        }

        IReadOnlyList<IGrouping<EvidenceLevel, ContextEvidence>> conflictingGroups = deduplicated
            .GroupBy(CreateEvidenceLevel)
            .Where(group => group.Count() > 1)
            .ToArray();

        if (conflictingGroups.Count > 0)
        {
            HashSet<string> conflictingIds = conflictingGroups
                .SelectMany(group => group)
                .Select(item => item.EvidenceId)
                .ToHashSet(StringComparer.Ordinal);

            evaluations = evaluations
                .Where(evaluation => !conflictingIds.Contains(evaluation.EvidenceId))
                .ToList();

            foreach (string evidenceId in conflictingIds)
            {
                evaluations.Add(new ContextEvidenceEvaluation(
                    evidenceId,
                    ContextEvidenceDisposition.Conflict,
                    "Evidence conflicts with another valid item at the same kind and scope."));
            }

            return new ContextResolution(
                ContextResolutionStatus.Conflict,
                Array.Empty<ContextEvidence>(),
                SortEvidence(deduplicated),
                evaluations,
                "Multiple valid evidence items conflict at the same kind and scope.");
        }

        IReadOnlyList<ContextEvidence> selected = SortEvidence(deduplicated);
        return new ContextResolution(
            ContextResolutionStatus.Resolved,
            selected,
            selected,
            evaluations,
            "Context evidence satisfies the request.");
    }

    private static bool IsValid(ContextEvidence evidence, out string? error)
    {
        if (string.IsNullOrWhiteSpace(evidence.EvidenceId))
        {
            error = "EvidenceId is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(evidence.EvidenceKind))
        {
            error = "EvidenceKind is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(evidence.Source))
        {
            error = "Source is required.";
            return false;
        }

        if (evidence.Content is null || evidence.Content.Count == 0)
        {
            error = "At least one content part is required.";
            return false;
        }

        if (evidence.Provenance is null)
        {
            error = "Provenance is required.";
            return false;
        }

        if (evidence.Confidence is double confidence &&
            (double.IsNaN(confidence) || confidence < 0 || confidence > 1))
        {
            error = "Confidence must be between 0 and 1 when supplied.";
            return false;
        }

        if (evidence.EffectiveFromUtc is not null &&
            evidence.EffectiveToUtc is not null &&
            evidence.EffectiveFromUtc > evidence.EffectiveToUtc)
        {
            error = "EffectiveFromUtc cannot be later than EffectiveToUtc.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool ScopeMatches(ContextScope? requested, ContextScope? actual)
    {
        if (requested is null)
        {
            return true;
        }

        return actual is not null &&
               requested.ScopeType.Equals(actual.ScopeType, StringComparison.OrdinalIgnoreCase) &&
               requested.ScopeValue.Equals(actual.ScopeValue, StringComparison.OrdinalIgnoreCase);
    }

    private static bool KindMatches(IReadOnlyList<string>? desiredKinds, string actualKind)
    {
        return desiredKinds is not { Count: > 0 } ||
               desiredKinds.Contains(actualKind, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsExpired(ContextEvidence evidence, DateTimeOffset now)
    {
        return evidence.ExpiresAtUtc is not null && evidence.ExpiresAtUtc <= now ||
               evidence.EffectiveToUtc is not null && evidence.EffectiveToUtc < now;
    }

    private static bool HasMissingRequestedKinds(
        IReadOnlyList<string>? desiredKinds,
        IReadOnlyList<ContextEvidence> evidence)
    {
        if (desiredKinds is not { Count: > 0 })
        {
            return false;
        }

        return desiredKinds.Any(desiredKind =>
            !evidence.Any(item => item.EvidenceKind.Equals(desiredKind, StringComparison.OrdinalIgnoreCase)));
    }

    private static IReadOnlyList<ContextEvidence> Deduplicate(
        IReadOnlyList<ContextEvidence> evidence,
        ICollection<ContextEvidenceEvaluation> evaluations)
    {
        List<ContextEvidence> result = new();

        foreach (IGrouping<EvidenceLevel, ContextEvidence> level in evidence.GroupBy(CreateEvidenceLevel))
        {
            List<ContextEvidence> withoutHash = level
                .Where(item => string.IsNullOrWhiteSpace(GetContentHash(item)))
                .ToList();

            foreach (ContextEvidence item in withoutHash)
            {
                result.Add(item);
                evaluations.Add(new ContextEvidenceEvaluation(
                    item.EvidenceId,
                    ContextEvidenceDisposition.Accepted,
                    "Evidence is valid."));
            }

            foreach (IGrouping<string, ContextEvidence> hashGroup in level
                         .Where(item => !string.IsNullOrWhiteSpace(GetContentHash(item)))
                         .GroupBy(item => GetContentHash(item)!, StringComparer.OrdinalIgnoreCase))
            {
                List<ContextEvidence> duplicates = SortEvidence(hashGroup.ToArray()).ToList();
                ContextEvidence canonical = duplicates[0];
                IReadOnlyList<ContextEvidenceProvenance> provenance = duplicates
                    .SelectMany(item => item.Provenance)
                    .GroupBy(CreateProvenanceKey, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToArray();

                result.Add(canonical with { Provenance = provenance });
                evaluations.Add(new ContextEvidenceEvaluation(
                    canonical.EvidenceId,
                    ContextEvidenceDisposition.Accepted,
                    "Evidence is valid."));

                foreach (ContextEvidence duplicate in duplicates.Skip(1))
                {
                    evaluations.Add(new ContextEvidenceEvaluation(
                        duplicate.EvidenceId,
                        ContextEvidenceDisposition.Duplicate,
                        $"Evidence duplicates '{canonical.EvidenceId}' by content hash."));
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<ContextEvidence> SortEvidence(IEnumerable<ContextEvidence> evidence)
    {
        return evidence
            .OrderByDescending(item => item.Confidence ?? double.MinValue)
            .ThenByDescending(item => item.ObservedAtUtc ?? item.AcquiredAtUtc)
            .ThenBy(item => item.EvidenceId, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? GetContentHash(ContextEvidence evidence)
    {
        return evidence.Provenance
            .Select(item => item.ContentHash)
            .FirstOrDefault(hash => !string.IsNullOrWhiteSpace(hash));
    }

    private static string CreateProvenanceKey(ContextEvidenceProvenance provenance)
    {
        return string.Join(
            "\u001f",
            provenance.ProviderId,
            provenance.ToolId,
            provenance.ToolCallId,
            provenance.ResourceId,
            provenance.Uri,
            provenance.Locator,
            provenance.ContentHash);
    }

    private static EvidenceLevel CreateEvidenceLevel(ContextEvidence evidence)
    {
        return new EvidenceLevel(
            evidence.EvidenceKind,
            evidence.Scope?.ScopeType,
            evidence.Scope?.ScopeValue);
    }

    private sealed record EvidenceLevel(
        string EvidenceKind,
        string? ScopeType,
        string? ScopeValue)
    {
        public bool Equals(EvidenceLevel? other)
        {
            return other is not null &&
                   EvidenceKind.Equals(other.EvidenceKind, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(ScopeType, other.ScopeType, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(ScopeValue, other.ScopeValue, StringComparison.OrdinalIgnoreCase);
        }

        public override int GetHashCode()
        {
            HashCode hash = new();
            hash.Add(EvidenceKind, StringComparer.OrdinalIgnoreCase);
            hash.Add(ScopeType, StringComparer.OrdinalIgnoreCase);
            hash.Add(ScopeValue, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }
}
