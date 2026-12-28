using System.Text.Json.Serialization;

namespace AgentKernel.Next.Providers.OpenAIResponses;

/// <summary>Explicit stateless Responses configuration. No environment lookup or fallback routing.</summary>
public sealed record OpenAiResponsesModelOptions(
    Uri Endpoint,
    string Model,
    [property: JsonIgnore] string ApiKey,
    string ReasoningEffort = "medium",
    bool SupportsStreaming = true,
    bool SupportsToolCalling = true,
    bool SupportsVision = true,
    bool SupportsStructuredOutput = true,
    int? MaxInputTokens = null,
    int? MaxOutputTokens = null)
{
    public override string ToString() =>
        $"OpenAiResponsesModelOptions {{ Model = {Model}, ReasoningEffort = {ReasoningEffort}, ApiKey = [redacted] }}";
}
