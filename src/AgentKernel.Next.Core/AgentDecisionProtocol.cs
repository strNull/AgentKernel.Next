using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record DecisionResponseInterpretation(
    AgentDecisionCandidate? Candidate, IReadOnlyList<MultimodalMessage> CompletionMessages,
    bool ProtocolClosed, string? ErrorCode)
{
    internal DecisionFormatIssue FormatIssue { get; init; }
}

internal enum DecisionFormatIssue { None, MalformedJson, UnexpectedArgumentsWrapper, InvalidEnvelope }

internal static class AgentDecisionProtocol
{
    internal const string ToolId = "kernel.propose_turn";
    private const int MaxEnvelopeChars = 262144;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = false };

    internal static ToolDefinition CreateTool(IReadOnlyList<AgentDecisionActionDefinition> definitions)
    {
        string schema = CreateEnvelopeSchema(definitions);
        string description = "Register one complete candidate decision only. No action is executed. " +
            JsonSerializer.Serialize(definitions.Select(x => new { x.ActionType, x.SchemaVersion, x.Description, x.ParametersJsonSchema }));
        return new(ToolId, "Propose a turn", description, ToolRiskLevel.Low,
            ParametersJsonSchema: schema, SideEffectKind: ToolSideEffectKind.None);
    }

    internal static string CreateEnvelopeSchema(IReadOnlyList<AgentDecisionActionDefinition> definitions)
    {
        ValidateDefinitions(definitions);
        object strings = new { type = "array", items = new { type = "string" }, maxItems = 64 };
        Dictionary<string, object> actionType = new() { ["type"] = "string" };
        if (definitions.Count > 0) actionType["enum"] = definitions.Select(x => x.ActionType).ToArray();
        string schema = JsonSerializer.Serialize(new
        {
            type = "object", additionalProperties = false,
            required = new[] { "replyDrafts", "clarificationRequests", "actions" },
            properties = new
            {
                replyDrafts = strings, clarificationRequests = strings,
                actions = new
                {
                    type = "array", maxItems = definitions.Count == 0 ? 0 : 64,
                    items = new
                    {
                        type = "object", additionalProperties = false,
                        required = new[] { "proposalKey", "actionType", "payload", "sourcePartIds", "dependsOn", "constraints" },
                        properties = new
                        {
                            proposalKey = new { type = "string", minLength = 1, maxLength = 128 },
                            actionType,
                            payload = new { type = "object" }, sourcePartIds = strings, dependsOn = strings, constraints = strings
                        }
                    }
                }
            }
        });
        return schema;
    }

    internal static void ValidateDefinitions(IReadOnlyList<AgentDecisionActionDefinition> definitions)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (AgentDecisionActionDefinition definition in definitions)
        {
            if (definition is null || string.IsNullOrWhiteSpace(definition.ActionType) || definition.ActionType.Length > 128 ||
                !names.Add(definition.ActionType) || string.IsNullOrWhiteSpace(definition.SchemaVersion) ||
                definition.Description is null || definition.Description.Length > 8192 ||
                definition.ParametersJsonSchema is null || definition.ParametersJsonSchema.Length > 65536)
                throw new ArgumentException("decision.schema.invalid");
            using JsonDocument schema = JsonDocument.Parse(definition.ParametersJsonSchema);
            RejectDuplicateProperties(schema.RootElement);
            ValidateSchema(schema.RootElement, 0);
            if (schema.RootElement.GetProperty("type").GetString() != "object")
                throw new ArgumentException("decision.schema.payload_must_be_object");
        }
    }

    // DefaultToolArgumentValidator is deliberately not a full JSON Schema engine. Unsupported
    // vocabulary is rejected at registration rather than silently treated as enforced.
    private static void ValidateSchema(JsonElement schema, int depth)
    {
        if (depth > 16 || schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not ("object" or "array" or "string" or "number" or "integer" or "boolean" or "null"))
            throw new ArgumentException("decision.schema.unsupported");
        foreach (JsonProperty property in schema.EnumerateObject())
        {
            switch (property.Name)
            {
                case "type": break;
                case "description": case "title":
                    if (property.Value.ValueKind != JsonValueKind.String) throw new ArgumentException("decision.schema.invalid");
                    break;
                case "enum":
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() == 0)
                        throw new ArgumentException("decision.schema.invalid");
                    break;
                case "required":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString())))
                        throw new ArgumentException("decision.schema.invalid");
                    break;
                case "minimum": case "maximum":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out double number) || !double.IsFinite(number))
                        throw new ArgumentException("decision.schema.invalid");
                    break;
                case "minLength": case "maxLength": case "minItems": case "maxItems":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int bound) || bound < 0)
                        throw new ArgumentException("decision.schema.invalid");
                    break;
                case "additionalProperties":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException("decision.schema.unsupported");
                    if (property.Value.ValueKind == JsonValueKind.False && !schema.TryGetProperty("properties", out _))
                        throw new ArgumentException("decision.schema.explicit_properties_required");
                    break;
                case "properties":
                    if (property.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException("decision.schema.invalid");
                    foreach (JsonProperty child in property.Value.EnumerateObject()) ValidateSchema(child.Value, depth + 1);
                    break;
                case "items": ValidateSchema(property.Value, depth + 1); break;
                default: throw new ArgumentException("decision.schema.unsupported");
            }
        }
    }

    internal static DecisionResponseInterpretation Interpret(
        AgentDecisionRequest request, AgentDecisionRecord record, ModelCompletionResponse response, IToolArgumentValidator validator)
    {
        if (record.CarrierVersion != 1 || !Enum.IsDefined(record.CarrierKind))
            return new(null, [], false, "decision.carrier.unsupported");
        if (record.CarrierKind != AgentDecisionCarrierKind.FunctionCall)
            return InterpretText(request, record, response, validator);
        MultimodalMessage? assistant = response.AssistantMessage;
        IReadOnlyList<ToolCall> calls = response.ToolCalls;
        if (assistant is null || assistant.Role != MessageRole.Assistant || assistant.ToolCallId is not null ||
            calls is null || calls.Count > 64 || !(assistant.ToolCalls ?? []).SequenceEqual(calls) ||
            calls.Any(x => x is null || string.IsNullOrWhiteSpace(x.CallId) || x.CallId.Length > 512 ||
                string.IsNullOrWhiteSpace(x.ToolId) || x.ToolId.Length > 256 || x.ArgumentsJson is null ||
                x.ArgumentsJson.Length > MaxEnvelopeChars) ||
            calls.Select(x => x.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Count)
            return new(null, [], false, "decision.protocol.invalid_identity");
        if (assistant.ProviderContinuation is { } continuation &&
            (continuation.SessionId != record.DecisionSessionId || continuation.ThreadId != record.DecisionThreadId ||
             continuation.MessageId != assistant.MessageId))
            return new(null, [], false, "decision.protocol.private_scope_mismatch");

        AgentDecisionCandidate? candidate = null;
        string? code = null;
        DecisionFormatIssue formatIssue = DecisionFormatIssue.None;
        if (response.StopReason is not (null or "stop" or "tool_calls" or "completed")) code = "decision.completion.not_complete";
        else if (calls.Count != 1 || calls[0].ToolId != ToolId) code = "decision.batch.denied";
        else
        {
            try { candidate = ParseCandidate(request, record.DecisionId, calls[0].ArgumentsJson, validator, calls[0]); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                code = "decision.envelope.invalid";
                formatIssue = ClassifyInvalidEnvelope(calls[0].ArgumentsJson);
            }
        }
        List<MultimodalMessage> completion = [assistant];
        string receiptKind = candidate is null ? "dispatch_denied" :
            record.Validation is null ? "proposal_registered" : "proposal_received_for_validation";
        for (int index = 0; index < calls.Count; index++)
        {
            ToolCall call = calls[index];
            string receipt = JsonSerializer.Serialize(new
            {
                kind = receiptKind,
                decisionId = record.DecisionId, targetEffectExecuted = false, code,
                proposalIds = candidate?.Proposals.Select(x => x.ProposalId).ToArray() ?? []
            });
            // This is a protocol receipt, NOT ToolExecution or a fabricated ToolResult.
            completion.Add(new(record.DecisionId + "_receipt_" + record.InvocationCount + "_" + index,
                MessageRole.Tool, [new TextMessagePart(receipt)], DateTimeOffset.UtcNow, call.ToolId, call.CallId));
        }
        try { ProviderMessageProtocol.Validate(completion); }
        catch (ModelMessageStructureException) { return new(null, [], false, "decision.protocol.invalid_identity"); }
        return new(candidate, CloneMessages(completion), true, code) { FormatIssue = formatIssue };
    }

    private static DecisionResponseInterpretation InterpretText(AgentDecisionRequest request,
        AgentDecisionRecord record, ModelCompletionResponse response, IToolArgumentValidator validator)
    {
        if (validator is not DefaultToolArgumentValidator)
            return new(null, [], false, "decision.carrier.validator_unsupported");
        MultimodalMessage? assistant = response.AssistantMessage;
        if (assistant is null || assistant.Role != MessageRole.Assistant || assistant.ToolCallId is not null ||
            assistant.ProviderContinuation is not null || assistant.ToolCalls is { Count: > 0 } ||
            response.ToolCalls is null || response.ToolCalls.Count != 0 || response.StopReason != "stop" ||
            assistant.Parts.Count != 1 || assistant.Parts[0] is not TextMessagePart body || body.Text is null)
            return new(null, [], false, "decision.protocol.invalid_text_response");

        AgentDecisionCandidate? candidate = null;
        string? code = null;
        DecisionFormatIssue formatIssue = DecisionFormatIssue.None;
        try { candidate = ParseCandidate(request, record.DecisionId, body.Text, validator); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            code = "decision.envelope.invalid";
            formatIssue = ClassifyInvalidEnvelope(body.Text);
        }
        // No call was declared: there is no tool-output obligation and no synthetic receipt.
        // Preserve the actual assistant body, including whitespace, not a reserialized candidate.
        IReadOnlyList<MultimodalMessage> completion = CloneMessages([assistant]);
        ProviderMessageProtocol.Validate(completion);
        return new(candidate, completion, true, code) { FormatIssue = formatIssue };
    }

    private static DecisionFormatIssue ClassifyInvalidEnvelope(string json)
    {
        // Classify only an already rejected bounded body. Never extract a candidate, unwrap
        // arguments, or echo arbitrary property names, values or parser exception details.
        if (json.Length > MaxEnvelopeChars) return DecisionFormatIssue.InvalidEnvelope;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("arguments", out JsonElement arguments) && arguments.ValueKind == JsonValueKind.String
                ? DecisionFormatIssue.UnexpectedArgumentsWrapper : DecisionFormatIssue.InvalidEnvelope;
        }
        catch (JsonException) { return DecisionFormatIssue.MalformedJson; }
    }

    private static AgentDecisionCandidate ParseCandidate(AgentDecisionRequest request, string decisionId,
        string json, IToolArgumentValidator validator, ToolCall? providerCall = null)
    {
        if (json is null || json.Length > MaxEnvelopeChars) throw new ArgumentException();
        // Parse the complete body first. Do not inherit legacy blank-arguments -> {} normalization.
        using JsonDocument doc = JsonDocument.Parse(json);
        RejectDuplicateProperties(doc.RootElement);
        bool envelopeValid = providerCall is null
            ? DefaultToolArgumentValidator.ValidateJson(CreateEnvelopeSchema(request.Actions), json).IsValid
            : validator.Validate(CreateTool(request.Actions), providerCall).IsValid;
        if (!envelopeValid) throw new ArgumentException();
        JsonElement root = doc.RootElement;
        List<(string Key, AgentDecisionProposal Proposal, string[] Dependencies)> parsed = [];
        HashSet<string> keys = new(StringComparer.Ordinal);
        HashSet<string> allowedSources = request.SourceParts.Select(x => x.PartId).ToHashSet(StringComparer.Ordinal);
        foreach (JsonElement action in root.GetProperty("actions").EnumerateArray())
        {
            string key = action.GetProperty("proposalKey").GetString()!;
            if (!keys.Add(key)) throw new ArgumentException();
            string type = action.GetProperty("actionType").GetString()!;
            AgentDecisionActionDefinition definition = request.Actions.Single(x => x.ActionType == type);
            string payload = action.GetProperty("payload").GetRawText();
            // A wrapper ensures the existing validator also checks constraints on the payload root.
            using JsonDocument payloadSchema = JsonDocument.Parse(definition.ParametersJsonSchema);
            string wrapper = JsonSerializer.Serialize(new
            {
                type = "object", required = new[] { "payload" }, additionalProperties = false,
                properties = new { payload = payloadSchema.RootElement }
            });
            string wrappedPayload = "{\"payload\":" + payload + "}";
            bool payloadValid = providerCall is null
                ? DefaultToolArgumentValidator.ValidateJson(wrapper, wrappedPayload).IsValid
                : validator.Validate(new(type, type, "Host payload", ToolRiskLevel.Low,
                    ParametersJsonSchema: wrapper), new(key, type, wrappedPayload)).IsValid;
            if (!payloadValid ||
                !AgentDecisionSchemaNumbers.Validate(payloadSchema.RootElement, action.GetProperty("payload")))
                throw new ArgumentException();
            string[] sources = Strings(action.GetProperty("sourcePartIds"));
            if (sources.Length == 0 || sources.Any(x => !allowedSources.Contains(x)) || sources.Distinct().Count() != sources.Length)
                throw new ArgumentException();
            string id = decisionId + "_proposal_" + parsed.Count;
            parsed.Add((key, new(id, key, type, definition.SchemaVersion, payload, sources, [],
                Strings(action.GetProperty("constraints"))), Strings(action.GetProperty("dependsOn"))));
        }
        Dictionary<string, string[]> dependencies = parsed.ToDictionary(x => x.Key, x => x.Dependencies, StringComparer.Ordinal);
        HashSet<string> visiting = new(StringComparer.Ordinal), visited = new(StringComparer.Ordinal);
        void Visit(string key)
        {
            if (visited.Contains(key)) return;
            if (!visiting.Add(key) || !dependencies.TryGetValue(key, out string[]? children)) throw new ArgumentException();
            if (children.Distinct(StringComparer.Ordinal).Count() != children.Length) throw new ArgumentException();
            foreach (string child in children) Visit(child);
            visiting.Remove(key); visited.Add(key);
        }
        foreach (string key in keys) Visit(key);
        Dictionary<string, string> ids = parsed.ToDictionary(x => x.Key, x => x.Proposal.ProposalId, StringComparer.Ordinal);
        string[] replies = Strings(root.GetProperty("replyDrafts"));
        string[] clarifications = Strings(root.GetProperty("clarificationRequests"));
        if (replies.Length == 0 && clarifications.Length == 0 && parsed.Count == 0) throw new ArgumentException();
        return new(replies, clarifications,
            parsed.Select(x => x.Proposal with { DependsOnProposalIds = x.Dependencies.Select(d => ids[d]).ToArray() }).ToArray());
    }

    private static string[] Strings(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64) throw new ArgumentException();
        return value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(x.GetString()) && x.GetString()!.Length <= 32768
            ? x.GetString()! : throw new ArgumentException()).ToArray();
    }

    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty child in value.EnumerateObject())
            { if (!names.Add(child.Name)) throw new ArgumentException(); RejectDuplicateProperties(child.Value); }
        }
        if (value.ValueKind == JsonValueKind.Array) foreach (JsonElement child in value.EnumerateArray()) RejectDuplicateProperties(child);
    }

    internal static AgentDecisionCandidate? CloneCandidate(AgentDecisionCandidate? candidate) => candidate is null ? null :
        JsonSerializer.Deserialize<AgentDecisionCandidate>(JsonSerializer.Serialize(candidate));

    internal static IReadOnlyList<MultimodalMessage> CloneMessages(IReadOnlyList<MultimodalMessage> messages) =>
        DeserializeMessages(SerializeMessages(messages));

    internal static string SerializeMessages(IReadOnlyList<MultimodalMessage> messages) =>
        JsonSerializer.Serialize(messages.Select(ToDto).ToArray(), JsonOptions);

    internal static IReadOnlyList<MultimodalMessage> DeserializeMessages(string json) =>
        (JsonSerializer.Deserialize<MessageDto[]>(json, JsonOptions) ?? throw new JsonException("decision.protocol.missing"))
        .Select(FromDto).ToArray();

    private static MessageDto ToDto(MultimodalMessage message) => new(message.MessageId, message.Role,
        message.Parts.Select(ToPart).ToArray(), message.CreatedAtUtc, message.Name, message.ToolCallId,
        message.ToolCalls?.ToArray(), message.ProviderContinuation is not { } p ? null : new(p.Format,
            p.ProviderConfigurationFingerprint, p.SessionId, p.ThreadId, p.MessageId,
            p.CanonicalMessageFingerprint, p.PayloadJson, p.ProviderResponseId));

    private static PartDto ToPart(MessagePart part)
    {
        if (part is not (TextMessagePart or ImageMessagePart or BinaryMessagePart or FileReferenceMessagePart or
            ArtifactMessagePart or StructuredDataMessagePart)) throw new ArgumentException("decision.part.unsupported");
        return new(part.Kind, JsonSerializer.SerializeToElement(part, part.GetType()));
    }

    private static MultimodalMessage FromDto(MessageDto message) => new(message.MessageId, message.Role,
        message.Parts.Select(FromPart).ToArray(), message.CreatedAtUtc, message.Name, message.ToolCallId, message.ToolCalls)
    {
        ProviderContinuation = message.Continuation is not { } p ? null : new(p.Format, p.Configuration,
            p.SessionId, p.ThreadId, p.MessageId, p.Fingerprint, p.PayloadJson, p.ResponseId)
    };

    private static MessagePart FromPart(PartDto part) => part.Kind switch
    {
        "text" => part.Content.Deserialize<TextMessagePart>()!,
        "image" => part.Content.Deserialize<ImageMessagePart>()!,
        "binary" => part.Content.Deserialize<BinaryMessagePart>()!,
        "file" => part.Content.Deserialize<FileReferenceMessagePart>()!,
        "artifact" => part.Content.Deserialize<ArtifactMessagePart>()!,
        "structured" => part.Content.Deserialize<StructuredDataMessagePart>()!,
        _ => throw new JsonException("decision.part.unsupported")
    };

    private sealed record PartDto(string Kind, JsonElement Content);
    private sealed record ReplayDto(string Format, string Configuration, string SessionId, string ThreadId,
        string MessageId, string Fingerprint, string PayloadJson, string? ResponseId);
    private sealed record MessageDto(string MessageId, MessageRole Role, PartDto[] Parts, DateTimeOffset CreatedAtUtc,
        string? Name, string? ToolCallId, ToolCall[]? ToolCalls, ReplayDto? Continuation);
}
