using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal static class StageHandoffControlTool
{
    internal const string ToolId = "kernel.submit_stage_report";
    internal const string InvalidCode = "stage_handoff.invalid";
    internal const string AwaitingConfirmationCode = "stage_handoff.awaiting_confirmation";
    internal const int MaxReportBytes = 64 * 1024;
    internal const int MaxConfirmationPromptBytes = 8 * 1024;
    private const int MaxArgumentsBytes = 512 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static ToolDefinition Definition { get; } = new(
        ToolId,
        "Submit stage report and wait",
        "Submit the actual report for the current stage and stop for explicit human confirmation. " +
        "Include the report itself, not a claim that it was already delivered. " +
        "The host will publish the report and confirmation prompt. This does not complete the goal, " +
        "grant approval, or start the next stage. This must be the only tool call in the response.",
        ToolRiskLevel.Low,
        RequiresConfirmation: false,
        ParametersJsonSchema:
            """
            {
              "type": "object",
              "properties": {
                "reportText": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 65536,
                  "description": "The actual stage report to show to the user, within 65536 UTF-8 bytes."
                },
                "confirmationPrompt": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 8192,
                  "description": "The explicit question to ask after displaying this report, within 8192 UTF-8 bytes."
                }
              },
              "required": ["reportText", "confirmationPrompt"],
              "additionalProperties": false
            }
            """,
        SupportsCancellation: true,
        SideEffectKind: ToolSideEffectKind.None);

    internal static bool IsControlCall(ToolCall call) =>
        string.Equals(call.ToolId, ToolId, StringComparison.OrdinalIgnoreCase);

    internal static bool TryParse(ToolCall call, out string reportText, out string confirmationPrompt)
    {
        reportText = string.Empty;
        confirmationPrompt = string.Empty;
        if (call.ToolId != ToolId || string.IsNullOrWhiteSpace(call.CallId) || call.CallId.Length > 512 ||
            string.IsNullOrWhiteSpace(call.ArgumentsJson)) return false;
        try
        {
            if (StrictUtf8.GetByteCount(call.ArgumentsJson) > MaxArgumentsBytes) return false;
            using JsonDocument document = JsonDocument.Parse(call.ArgumentsJson, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? report = null;
            string? prompt = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String) return false;
                switch (property.Name)
                {
                    case "reportText" when report is null:
                        report = property.Value.GetString();
                        break;
                    case "confirmationPrompt" when prompt is null:
                        prompt = property.Value.GetString();
                        break;
                    default:
                        return false;
                }
            }
            if (string.IsNullOrWhiteSpace(report) || string.IsNullOrWhiteSpace(prompt) ||
                StrictUtf8.GetByteCount(report) > MaxReportBytes ||
                StrictUtf8.GetByteCount(prompt) > MaxConfirmationPromptBytes) return false;
            // Preserve the exact submitted text. Parsing is not evidence or semantic validation.
            reportText = report;
            confirmationPrompt = prompt;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            return false;
        }
    }

    internal static MultimodalMessage CreateCompletion(ToolCall call, string? reportId = null) => new(
        reportId is null ? Guid.NewGuid().ToString("N") : CompletionMessageId(reportId),
        MessageRole.Tool,
        [new TextMessagePart(reportId is null ? InvalidCode : CompletionText(reportId))],
        DateTimeOffset.UtcNow,
        call.ToolId,
        call.CallId);

    internal static bool IsRecordedCompletion(MultimodalMessage message, ExecutionStageHandoffReport report) =>
        message.MessageId == CompletionMessageId(report.ReportId) && message.Role == MessageRole.Tool &&
        message.Name == ToolId && message.ToolCallId == report.SourceToolCallId &&
        message.ToolCalls is null && message.Parts.Count == 1 &&
        message.Parts[0] is TextMessagePart text && text.Text == CompletionText(report.ReportId);

    // This closes the model protocol only. An accepted exit is still required before Host publication.
    private static string CompletionText(string reportId) => "stage_handoff.submitted:" + reportId;
    private static string CompletionMessageId(string reportId) => "stage-handoff-completion:" + reportId;
}
