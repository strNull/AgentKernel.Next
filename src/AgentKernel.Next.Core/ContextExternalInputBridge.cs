using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal enum ContextExternalInputMode
{
    Insufficient = 0,
    Conflict = 1
}

internal sealed record ContextExternalInputContinuationDescriptor(
    ContextExternalInputMode Mode,
    string ControlToolCallId,
    string? TargetEvidenceKind = null);

internal sealed record ContextExternalInputBridgeRequest(
    ToolCall ToolCall,
    ContextExternalInputContinuationDescriptor Descriptor);

internal sealed record ContextExternalInputApplyResult(
    bool IsValid,
    ContextResolution? Resolution,
    IReadOnlyList<ContextEvidence> SupplementalEvidence,
    string? Error = null);

/// <summary>
/// Maps unresolved context decisions to the existing external-input protocol and back.
/// It performs no IO and owns no workflow state.
/// </summary>
internal sealed class ContextExternalInputBridge
{
    private const string ExternalEvidenceSource = "external-input";
    private const string ExternalEvidenceProvider = "kernel.external-input";

    private readonly IContextResolver _resolver;

    public ContextExternalInputBridge(IContextResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    public ContextExternalInputBridgeRequest? CreateRequest(
        ContextRequest request,
        ContextResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolution);

        return resolution.Status switch
        {
            ContextResolutionStatus.Insufficient => CreateInsufficientRequest(request, resolution),
            ContextResolutionStatus.Conflict => CreateConflictRequest(request, resolution),
            _ => null
        };
    }

    public ContextExternalInputApplyResult Apply(
        ContextRequest request,
        ContextResolution currentResolution,
        ContextExternalInputContinuationDescriptor descriptor,
        IReadOnlyList<ContextEvidence> supplementalEvidence,
        MultimodalMessage input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(currentResolution);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(supplementalEvidence);
        ArgumentNullException.ThrowIfNull(input);

        return descriptor.Mode switch
        {
            ContextExternalInputMode.Insufficient => ApplySupplement(
                request,
                currentResolution,
                descriptor,
                supplementalEvidence,
                input,
                cancellationToken),
            ContextExternalInputMode.Conflict => ApplySelection(
                currentResolution,
                supplementalEvidence,
                input),
            _ => Invalid(supplementalEvidence, "The context external-input mode is not supported.")
        };
    }

    private static ContextExternalInputBridgeRequest CreateInsufficientRequest(
        ContextRequest request,
        ContextResolution resolution)
    {
        string? targetKind = FindNextMissingEvidenceKind(request, resolution.CandidateEvidence);
        string callId = $"context-input-{Guid.NewGuid():N}";
        string description = targetKind is null
            ? request.Query
            : $"Provide context evidence of kind '{targetKind}' for: {request.Query}";
        ExternalInputKind inputKind = MapEvidenceKind(targetKind);
        string arguments = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["prompt"] = description,
            ["inputKind"] = ToProtocolKind(inputKind),
            ["description"] = description
        });

        return new ContextExternalInputBridgeRequest(
            new ToolCall(
                callId,
                ExternalInputControlTool.ToolId,
                arguments,
                "Request missing context evidence from the host."),
            new ContextExternalInputContinuationDescriptor(
                ContextExternalInputMode.Insufficient,
                callId,
                targetKind));
    }

    private static ContextExternalInputBridgeRequest? CreateConflictRequest(
        ContextRequest request,
        ContextResolution resolution)
    {
        string[] candidateIds = resolution.CandidateEvidence
            .Select(evidence => evidence.EvidenceId)
            .Where(evidenceId => !string.IsNullOrWhiteSpace(evidenceId))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(evidenceId => evidenceId, StringComparer.Ordinal)
            .ToArray();
        if (candidateIds.Length < 2)
        {
            return null;
        }

        string callId = $"context-input-{Guid.NewGuid():N}";
        string prompt = $"Select the context evidence to use for: {request.Query}";
        object schema = new
        {
            type = "object",
            properties = new
            {
                selectedEvidenceId = new
                {
                    type = "string",
                    @enum = candidateIds
                }
            },
            required = new[] { "selectedEvidenceId" },
            additionalProperties = false
        };
        string arguments = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["prompt"] = prompt,
            ["inputKind"] = "structured",
            ["description"] = prompt,
            ["jsonSchema"] = schema
        });

        return new ContextExternalInputBridgeRequest(
            new ToolCall(
                callId,
                ExternalInputControlTool.ToolId,
                arguments,
                "Request an explicit context evidence selection from the host."),
            new ContextExternalInputContinuationDescriptor(
                ContextExternalInputMode.Conflict,
                callId));
    }

    private ContextExternalInputApplyResult ApplySupplement(
        ContextRequest request,
        ContextResolution currentResolution,
        ContextExternalInputContinuationDescriptor descriptor,
        IReadOnlyList<ContextEvidence> supplementalEvidence,
        MultimodalMessage input,
        CancellationToken cancellationToken)
    {
        if (input.Role != MessageRole.User || input.Parts.Count == 0)
        {
            return Invalid(supplementalEvidence, "Context supplementation requires non-empty user input.");
        }

        string evidenceKind = descriptor.TargetEvidenceKind ??
                              request.DesiredEvidenceKinds?.FirstOrDefault() ??
                              "external.input";
        ContextEvidence supplied = new(
            $"external-{request.RequestId}-{input.MessageId}",
            evidenceKind,
            ExternalEvidenceSource,
            request.Scope,
            DateTimeOffset.UtcNow,
            input.CreatedAtUtc,
            null,
            new[]
            {
                new ContextEvidenceProvenance(
                    ProviderId: ExternalEvidenceProvider,
                    ResourceId: input.MessageId,
                    Locator: $"external-input:{request.RequestId}")
            },
            input.Parts,
            new Dictionary<string, string>
            {
                ["source"] = "user-supplied"
            });
        ContextEvidence[] updatedSupplemental = supplementalEvidence
            .Append(supplied)
            .ToArray();
        ContextEvidence[] candidates = currentResolution.CandidateEvidence
            .Concat(updatedSupplemental)
            .GroupBy(evidence => evidence.EvidenceId, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();
        ContextResolution resolution = _resolver.Resolve(
            request,
            candidates,
            cancellationToken);

        return new ContextExternalInputApplyResult(
            true,
            resolution,
            updatedSupplemental);
    }

    private static ContextExternalInputApplyResult ApplySelection(
        ContextResolution currentResolution,
        IReadOnlyList<ContextEvidence> supplementalEvidence,
        MultimodalMessage input)
    {
        if (!TryReadSelectedEvidenceId(input, out string? selectedEvidenceId, out string? error))
        {
            return Invalid(supplementalEvidence, error!);
        }

        ContextEvidence? selected = currentResolution.CandidateEvidence.FirstOrDefault(
            evidence => evidence.EvidenceId.Equals(selectedEvidenceId, StringComparison.Ordinal));
        if (selected is null)
        {
            return Invalid(
                supplementalEvidence,
                $"Selected evidence id '{selectedEvidenceId}' is not a candidate for this request.");
        }

        ContextResolution resolved = new(
            ContextResolutionStatus.Resolved,
            new[] { selected },
            currentResolution.CandidateEvidence,
            currentResolution.Evaluations,
            $"Context conflict was resolved by explicit selection of '{selected.EvidenceId}'.");
        return new ContextExternalInputApplyResult(
            true,
            resolved,
            supplementalEvidence);
    }

    private static bool TryReadSelectedEvidenceId(
        MultimodalMessage input,
        out string? selectedEvidenceId,
        out string? error)
    {
        selectedEvidenceId = null;
        error = null;
        StructuredDataMessagePart? structured = input.Parts
            .OfType<StructuredDataMessagePart>()
            .FirstOrDefault();
        if (input.Role != MessageRole.User || structured is null)
        {
            error = "Context conflict resolution requires structured user input.";
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(structured.Content);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(
                    "selectedEvidenceId",
                    out JsonElement selectedElement) ||
                selectedElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(selectedElement.GetString()))
            {
                error = "Structured input requires a non-empty 'selectedEvidenceId'.";
                return false;
            }

            selectedEvidenceId = selectedElement.GetString()!.Trim();
            return true;
        }
        catch (JsonException exception)
        {
            error = $"Structured context selection is not valid JSON: {exception.Message}";
            return false;
        }
    }

    private static string? FindNextMissingEvidenceKind(
        ContextRequest request,
        IReadOnlyList<ContextEvidence> candidates)
    {
        if (request.DesiredEvidenceKinds is not { Count: > 0 })
        {
            return null;
        }

        return request.DesiredEvidenceKinds.FirstOrDefault(desiredKind =>
            !candidates.Any(candidate =>
                candidate.EvidenceKind.Equals(desiredKind, StringComparison.OrdinalIgnoreCase)));
    }

    private static ExternalInputKind MapEvidenceKind(string? evidenceKind)
    {
        return evidenceKind?.Trim().ToLowerInvariant() switch
        {
            "text" => ExternalInputKind.Text,
            "structured" or "json" => ExternalInputKind.Structured,
            "file" or "file_reference" => ExternalInputKind.FileReference,
            "multimodal" => ExternalInputKind.Multimodal,
            _ => ExternalInputKind.Any
        };
    }

    private static string ToProtocolKind(ExternalInputKind kind)
    {
        return kind switch
        {
            ExternalInputKind.Text => "text",
            ExternalInputKind.Structured => "structured",
            ExternalInputKind.FileReference => "file_reference",
            ExternalInputKind.Multimodal => "multimodal",
            _ => "any"
        };
    }

    private static ContextExternalInputApplyResult Invalid(
        IReadOnlyList<ContextEvidence> supplementalEvidence,
        string error)
    {
        return new ContextExternalInputApplyResult(
            false,
            null,
            supplementalEvidence,
            error);
    }
}
