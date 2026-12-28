using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Identity only; never proof of report accuracy, publication or permission.</summary>
internal static class ExecutionStageHandoffIdentity
{
    internal const string Schema = "execution-stage-handoff-report-v1";

    internal static string CreateReportId(AgentExecutionScope scope, AgentExecutionActivationFence fence,
        string sourceMessageId, string sourceCallId) => CreateReportId(scope, fence.AgentExecutionId,
            fence.RunId, fence.AdmissionId, fence.ActivationId, sourceMessageId, sourceCallId);

    internal static string CreateReportId(ExecutionStageHandoffReport report) => CreateReportId(report.Scope,
        report.AgentExecutionId, report.RunId, report.AdmissionId, report.ActivationId,
        report.SourceAssistantMessageId, report.SourceToolCallId);

    private static string CreateReportId(AgentExecutionScope scope, string executionId, string runId,
        string admissionId, string activationId, string messageId, string callId) =>
        "stage-report:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            Schema, scope.SessionId, scope.AgentId, executionId, runId, admissionId, activationId, messageId, callId
        }))).ToLowerInvariant();

    internal static void Write(Utf8JsonWriter writer, ExecutionStageHandoffReport report)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(Schema);
        writer.WriteStringValue(report.ReportId);
        writer.WriteStringValue(report.Scope.SessionId);
        writer.WriteStringValue(report.Scope.AgentId);
        writer.WriteStringValue(report.AgentExecutionId);
        writer.WriteStringValue(report.RunId);
        writer.WriteStringValue(report.AdmissionId);
        writer.WriteStringValue(report.ActivationId);
        writer.WriteStringValue(report.CheckpointId);
        writer.WriteStringValue(report.SourceAssistantMessageId);
        writer.WriteStringValue(report.SourceToolCallId);
        writer.WriteStringValue(report.ReportText);
        writer.WriteStringValue(report.ConfirmationPrompt);
        writer.WriteEndArray();
    }
}
