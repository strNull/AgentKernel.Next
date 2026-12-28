using System.Text.Json.Serialization;

namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Provider-owned replay data attached to one canonical assistant message.
/// It is not conversation content, a remote session, or execution authority.
/// Only the matching provider may interpret the payload; stores must use an
/// explicit persistence codec rather than serializing a user-facing message.
/// </summary>
public sealed class ModelProviderContinuation
{
    public ModelProviderContinuation(
        string format,
        string providerConfigurationFingerprint,
        string sessionId,
        string threadId,
        string messageId,
        string canonicalMessageFingerprint,
        string payloadJson,
        string? providerResponseId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerConfigurationFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalMessageFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        Format = format;
        ProviderConfigurationFingerprint = providerConfigurationFingerprint;
        SessionId = sessionId;
        ThreadId = threadId;
        MessageId = messageId;
        CanonicalMessageFingerprint = canonicalMessageFingerprint;
        PayloadJson = payloadJson;
        ProviderResponseId = providerResponseId;
    }

    public string Format { get; }
    public string ProviderConfigurationFingerprint { get; }
    public string SessionId { get; }
    public string ThreadId { get; }
    public string MessageId { get; }
    public string CanonicalMessageFingerprint { get; }

    /// <summary>Sensitive, immutable opaque data. Never include in UI, logs, or telemetry.</summary>
    [JsonIgnore]
    public string PayloadJson { get; }

    /// <summary>Provider correlation only; never an InvocationId or permission to resume.</summary>
    public string? ProviderResponseId { get; }

    public override string ToString() => "ModelProviderContinuation { Payload = [redacted] }";
}
