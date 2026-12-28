using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Providers.OpenAIResponses;

public sealed partial class OpenAiResponsesModelClient
{
    ModelInputSnapshot IControlledSingleSubmissionModelClient.CreateSingleSubmissionInputSnapshot(ModelCompletionRequest request) =>
        Prepare(PrepareSingleSubmission(request)).Snapshot;

    async Task<ModelCompletionResponse> IControlledSingleSubmissionModelClient.CompleteSingleSubmissionAsync(
        ModelCompletionRequest request, SingleSubmissionModelTransport transport, CancellationToken cancellationToken)
    {
        var wireRequest = PrepareSingleSubmission(request);
        PreparedInput prepared = Prepare(wireRequest);
        using HttpRequestMessage message = CreateHttpRequest(prepared, stream: false);
        using HttpResponseMessage response = await transport.SendAsync(message, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        string body = await ReadBoundedBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = ParseJson(body);
        JsonElement output = RequiredArray(document.RootElement, "output");
        JsonElement[] messages = output.EnumerateArray().Where(x => RequiredString(x, "type") == "message").ToArray();
        if (messages.Length != 1 || RequiredString(messages[0], "status") != "completed" ||
            messages[0].TryGetProperty("phase", out var phase) && phase.ValueKind != JsonValueKind.Null &&
                (phase.ValueKind != JsonValueKind.String || phase.GetString() != "final_answer"))
            throw Invalid("Single-submission response requires one complete final message.");
        JsonElement content = RequiredArray(messages[0], "content");
        if (content.GetArrayLength() != 1 || RequiredString(content[0], "type") != "output_text" ||
            output.EnumerateArray().Any(x => RequiredString(x, "type") is not ("message" or "reasoning")))
            throw Invalid("Single-submission response requires one complete output text.");
        ModelCompletionResponse completion = ParseCompletedResponse(document.RootElement, wireRequest, prepared);
        if (completion.ToolCalls.Count != 0 || completion.AssistantMessage is null)
            throw Invalid("Single-submission response contains unsupported output.");
        // The private reasoning/replay envelope is never an evaluation output or audit payload.
        return completion with { AssistantMessage = completion.AssistantMessage with { ProviderContinuation = null } };
    }

    private static ModelCompletionRequest PrepareSingleSubmission(ModelCompletionRequest request)
    {
        if (request.AvailableTools.Count != 0 ||
            request.AssistantResponseRequirement != ModelAssistantResponseRequirement.SingleCompleteTextV1 ||
            request.Messages.Any(x => x.ToolCalls is { Count: > 0 } || x.ToolCallId is not null || x.ProviderContinuation is not null))
            throw Invalid("Invalid single-submission request.");
        // This narrow path enforces the requirement above and on the completed native envelope.
        // Normal requests retain the existing capability and parser contracts.
        return request with { AssistantResponseRequirement = ModelAssistantResponseRequirement.Default };
    }
}
