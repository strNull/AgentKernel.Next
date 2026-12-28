using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Projects tool results into bounded model-visible messages without mutating them.
/// Existing executor and normalization limits remain producer-side contracts; this
/// projection supplies a fallback model-context limit when none was declared.
/// </summary>
internal static class ToolResultModelProjection
{
    internal const int DefaultMaxModelTextChars = 12_000;

    internal static MultimodalMessage CreateMessage(
        ToolResult result,
        ToolDefinition? toolDefinition = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        MultimodalMessage message = MultimodalMessageFactory.ToolResult(result);
        int maxModelTextChars = toolDefinition?.MaxOutputChars is > 0
            ? ResolveExplicitModelLimit(result, message, toolDefinition.MaxOutputChars.Value)
            : DefaultMaxModelTextChars;

        MessagePart[] parts = message.Parts
            .Select(part => part switch
            {
                TextMessagePart text => text with
                {
                    Text = ProjectText(text.Text, maxModelTextChars)
                },
                _ => part
            })
            .ToArray();

        return message with { Parts = parts };
    }

    private static int ResolveExplicitModelLimit(
        ToolResult result,
        MultimodalMessage message,
        int payloadLimit)
    {
        string modelText = message.GetPrimaryText();
        string selectedText = result.Success ? result.Output : result.Error ?? result.Output;
        int envelopeLength = Math.Max(0, modelText.Length - selectedText.Length);
        long requestedLimit = (long)payloadLimit + envelopeLength;
        return (int)Math.Min(requestedLimit, int.MaxValue);
    }

    private static string ProjectText(string text, int maxLength)
    {
        return text.Length > maxLength
            ? TruncateWithMarker(text, maxLength)
            : text;
    }

    private static string TruncateWithMarker(string text, int maxLength)
    {
        const string marker =
            "\n[Tool result truncated for model context.]\n";
        if (maxLength <= marker.Length)
        {
            return text[..maxLength];
        }

        int remainingLength = maxLength - marker.Length;
        int headLength = (remainingLength + 1) / 2;
        int tailLength = remainingLength - headLength;
        return text[..headLength] + marker + text[^tailLength..];
    }
}
