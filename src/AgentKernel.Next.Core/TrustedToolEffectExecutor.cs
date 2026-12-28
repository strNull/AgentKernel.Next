using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Names the actual producer boundary inside a Host's delegated executor route.
/// Wrapping alone grants no trust: register this exact instance and its ToolIds
/// with AgentKernelBuilder.AddTrustedToolEffectSource. Outer guards/routers must
/// preserve the result and must not perform additional effects for this action.
/// </summary>
public sealed class TrustedToolEffectExecutor : IToolExecutor
{
    private readonly IToolExecutor _inner;
    public string SourceId { get; }

    public TrustedToolEffectExecutor(string sourceId, IToolExecutor inner)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || sourceId.Length > 256)
            throw new ArgumentException("A bounded source identity is required.", nameof(sourceId));
        SourceId = sourceId;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public Task<ToolResult> ExecuteAsync(ToolCall toolCall, ToolExecutionContext context,
        CancellationToken cancellationToken = default) =>
        ToolEffectReportingScope.Current is { } scope
            ? scope.ExecuteProducerAsync(this, _inner, toolCall, context, cancellationToken)
            : _inner.ExecuteAsync(toolCall, context with { EffectBoundary = null }, cancellationToken);
}

internal sealed record ToolEffectSourceRegistration(TrustedToolEffectExecutor Source, IReadOnlySet<string> ToolIds);

/// <summary>Ephemeral validation only. Durable authority remains the original ToolExecution.</summary>
internal sealed class ToolEffectReportingScope : IDisposable
{
    private static readonly AsyncLocal<ToolEffectReportingScope?> Ambient = new();
    private readonly ToolEffectReportingScope? _previous;
    private readonly IReadOnlyList<ToolEffectSourceRegistration> _registrations;
    private readonly ToolExecutionPreparation _preparation;
    private readonly string _startClaim;
    private readonly CancellationToken _cancellation;
    private readonly object _sync = new();
    private bool _closed;
    private bool _reportSeen;
    private int _dispatches;
    private int _producerCalls;
    private ProducerInvocation? _producer;
    internal static ToolEffectReportingScope? Current => Ambient.Value;

    internal ToolEffectReportingScope(IReadOnlyList<ToolEffectSourceRegistration> registrations,
        ToolExecutionPreparation preparation, string startClaim, CancellationToken cancellation)
    {
        _registrations = registrations;
        _preparation = preparation;
        _startClaim = startClaim;
        _cancellation = cancellation;
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    internal void NoteDispatch()
    {
        lock (_sync)
        {
            if (_closed) throw new InvalidOperationException("The tool invocation has already returned.");
            _dispatches++;
        }
    }

    // Observation is only a sticky negative signal. A foreign/unregistered report
    // gains no authority, but stripping it cannot erase its required validation.
    internal void ObserveReport(ToolResult result)
    {
        if (result.EffectNotStartedReport is not null)
            lock (_sync) _reportSeen = true;
    }

    private sealed class ProducerInvocation(TrustedToolEffectExecutor source, CancellationToken cancellation)
    {
        internal TrustedToolEffectExecutor Source { get; } = source;
        internal CancellationToken Cancellation { get; } = cancellation;
        internal bool Active { get; set; } = true;
        internal bool ReturnedNormally { get; set; }
        internal ToolEffectNotStartedReport? Report { get; set; }
    }

    internal async Task<ToolResult> ExecuteProducerAsync(TrustedToolEffectExecutor source, IToolExecutor inner,
        ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ProducerInvocation? invocation = null;
        lock (_sync)
        {
            if (_closed) throw new InvalidOperationException("The tool invocation has already returned.");
            _producerCalls++;
            if (!_closed && _producerCalls == 1 && _dispatches == 1 &&
                _registrations.Any(r => ReferenceEquals(r.Source, source) && r.ToolIds.Contains(_preparation.ToolId)) &&
                call.ToolId == _preparation.ToolId && call.CallId == _preparation.CallId &&
                call.ArgumentsJson == _preparation.ArgumentsJson && context.Session.SessionId == _preparation.SessionId &&
                context.Thread.ThreadId == _preparation.ThreadId && context.Agent.AgentId == _preparation.AgentId)
                _producer = invocation = new(source, cancellationToken);
        }
        if (invocation is null)
        {
            ToolResult untrustedResult = await inner.ExecuteAsync(call, context with { EffectBoundary = null }, cancellationToken);
            ObserveReport(untrustedResult);
            return untrustedResult;
        }

        ToolEffectBoundary boundary = new(result => Report(invocation, result));
        try
        {
            ToolResult result = await inner.ExecuteAsync(call, context with { EffectBoundary = boundary }, cancellationToken);
            lock (_sync)
            {
                invocation.Active = false;
                _reportSeen |= result.EffectNotStartedReport is not null;
                // Only the actual producer return may carry its report forward. A
                // middleware cannot restore an earlier report discarded by the producer.
                if (invocation.Report is { } report &&
                    (!ReferenceEquals(result.EffectNotStartedReport, report) ||
                     report.ResultIdentity != Identity(JsonSerializer.Serialize(result))))
                    invocation.Report = null;
                invocation.ReturnedNormally = true;
            }
            return result;
        }
        finally { lock (_sync) invocation.Active = false; }
    }

    private ToolResult Report(ProducerInvocation invocation, ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_sync)
        {
            if (_closed || !invocation.Active || invocation.Report is not null || _producerCalls != 1 ||
                _dispatches != 1 || _cancellation.IsCancellationRequested || invocation.Cancellation.IsCancellationRequested ||
                !ToolExecutionStateRules.IsEffectNotStartedFailure(result) ||
                result.CallId != _preparation.CallId || result.ToolId != _preparation.ToolId)
                throw new InvalidOperationException("This invocation cannot report an effect-not-started outcome.");
            ToolEffectNotStartedReport report = new(invocation, invocation.Source, Identity(JsonSerializer.Serialize(result)));
            invocation.Report = report;
            _reportSeen = true;
            return result with { EffectNotStartedReport = report };
        }
    }

    // Only the Kernel's fixed normalization may transform an intact reported result.
    // A Host middleware's modified preimage must never be signed again.
    internal ToolResult NormalizeReport(ToolResult original, ToolResult normalized)
    {
        lock (_sync)
        {
            ProducerInvocation? invocation = _producer;
            ToolEffectNotStartedReport? report = original.EffectNotStartedReport;
            if (_closed || invocation is null || invocation.Active || !invocation.ReturnedNormally ||
                report is null || !ReferenceEquals(report, invocation.Report) ||
                report.ResultIdentity != Identity(JsonSerializer.Serialize(original)))
                return normalized;
            ToolEffectNotStartedReport normalizedReport = new(invocation, invocation.Source,
                Identity(JsonSerializer.Serialize(normalized)));
            invocation.Report = normalizedReport;
            return normalized with { EffectNotStartedReport = normalizedReport };
        }
    }

    internal ToolEffectNotStartedEvidence? Accept(ToolResult result, out ToolResult frozenResult, out bool reportRejected)
    {
        frozenResult = result;
        lock (_sync)
        {
            _closed = true;
            ProducerInvocation? invocation = _producer;
            ToolEffectNotStartedReport? report = result.EffectNotStartedReport;
            // Remember both issuance and observed reports independently of the
            // returned object. Removing a report cannot create ordinary success.
            reportRejected = _reportSeen || report is not null;
            if (!ToolExecutionStateRules.IsEffectNotStartedFailure(result) || report is null ||
                invocation is null || invocation.Active || !invocation.ReturnedNormally ||
                _dispatches != 1 || _producerCalls != 1 || _cancellation.IsCancellationRequested ||
                invocation.Cancellation.IsCancellationRequested || !ReferenceEquals(report, invocation.Report) ||
                !ReferenceEquals(report.Invocation, invocation) || !ReferenceEquals(report.Source, invocation.Source))
                return null;
            try
            {
                string json = JsonSerializer.Serialize(result);
                if (report.ResultIdentity != Identity(json)) return null;
                // Freeze the exact reported content before canonical metadata is added.
                frozenResult = JsonSerializer.Deserialize<ToolResult>(json)! with
                { EphemeralObservation = result.EphemeralObservation };
                reportRejected = false;
                return new(invocation.Source.SourceId, _preparation.ExecutionId, _startClaim);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
            { return null; }
        }
    }

    private static string Identity(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    public void Dispose()
    {
        lock (_sync) _closed = true;
        Ambient.Value = _previous;
    }
}
