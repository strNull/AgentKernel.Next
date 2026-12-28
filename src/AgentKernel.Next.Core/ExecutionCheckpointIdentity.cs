using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>Content identity only, never proof of effects or permission to resume.</summary>
public static class ExecutionCheckpointIdentity
{
    public const string Schema = "workflow-checkpoint-v1";

    public static string Compute(WorkflowCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        using MemoryStream bytes = new();
        using (Utf8JsonWriter writer = new(bytes))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(Schema);
            writer.WriteStringValue(checkpoint.CheckpointId);
            writer.WriteStringValue(checkpoint.ThreadId);
            writer.WriteStringValue(checkpoint.SessionId);
            writer.WriteStringValue(checkpoint.AgentId);
            writer.WriteNumberValue(checkpoint.Iteration);
            writer.WriteNumberValue((int)checkpoint.Kind);
            writer.WriteStringValue(checkpoint.CreatedAtUtc.ToUniversalTime().ToString("O"));
            writer.WriteStringValue(checkpoint.LastAssistantMessageId);
            writer.WriteStringValue(checkpoint.ApprovalId);
            if (checkpoint.Metadata is null) writer.WriteNullValue();
            else
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, string> item in checkpoint.Metadata.OrderBy(
                             item => item.Key, StringComparer.Ordinal))
                    writer.WriteString(item.Key, item.Value);
                writer.WriteEndObject();
            }
            // Preserve every legacy digest byte when the new Start-only capability is absent.
            if (checkpoint.StageHandoff is { } report) ExecutionStageHandoffIdentity.Write(writer, report);
            writer.WriteEndArray();
        }
        return "sha256:" + Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant();
    }
}
