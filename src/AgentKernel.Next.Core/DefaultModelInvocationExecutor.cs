using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Applies cross-provider model invocation policy around an <see cref="IModelClient"/>.
/// </summary>
public sealed class DefaultModelInvocationExecutor : IModelInvocationExecutor
{
    private static readonly TimeSpan DefaultRecordTimeout = TimeSpan.FromSeconds(2);

    private static readonly IReadOnlySet<int> DefaultRetryableStatusCodes = new HashSet<int>
    {
        408,
        409,
        425,
        429,
        500,
        502,
        503,
        504
    };

    private readonly ModelInvocationPolicy _policy;
    private readonly ILogger<DefaultModelInvocationExecutor> _logger;
    private readonly IModelInvocationRecorder _recorder;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public DefaultModelInvocationExecutor(
        ModelInvocationPolicy? policy = null,
        ILogger<DefaultModelInvocationExecutor>? logger = null,
        IModelInvocationRecorder? recorder = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _policy = NormalizePolicy(policy ?? new ModelInvocationPolicy());
        _logger = logger ?? NullLogger<DefaultModelInvocationExecutor>.Instance;
        _recorder = recorder ?? NullModelInvocationRecorder.Instance;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public async Task<ModelCompletionResponse> CompleteAsync(
        IModelClient modelClient,
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentNullException.ThrowIfNull(request);

        string invocationId = Guid.NewGuid().ToString("N");
        TimeSpan retryDelay = _policy.InitialRetryDelay ?? TimeSpan.FromMilliseconds(200);
        for (int attempt = 1; ; attempt++)
        {
            DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
            CancellationTokenSource? attemptTimeout = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                attemptTimeout = CreateAttemptTimeout(cancellationToken);
                CancellationToken attemptToken = attemptTimeout?.Token ?? cancellationToken;
                ModelCompletionResponse response = await modelClient.CompleteAsync(request, attemptToken);
                if (!request.RequireProviderToolCallIds &&
                    response.StopReason is "length" or "content_filter" or "incomplete" or "failed" or "cancelled")
                    throw new ModelProviderException(modelClient.GetType().Name, $"Incomplete response ({response.StopReason}).");
                await TryRecordAttemptAsync(
                    modelClient,
                    request,
                    invocationId,
                    response.ProviderReportedUsage,
                    response.InputSnapshot ?? request.InputSnapshot,
                    request.ActiveContext,
                    ModelInvocationKind.Completion,
                    attempt,
                    startedAtUtc,
                    success: true,
                    willRetry: false,
                    stopReason: response.StopReason,
                    streamEventCount: 0,
                    exception: null,
                    cancellationToken);

                return response with
                {
                    InvocationId = invocationId,
                    InvocationAttempt = attempt
                };
            }
            catch (Exception exception)
            {
                Exception normalizedException = NormalizeModelInvocationException(exception, cancellationToken);
                bool willRetry = ShouldRetry(normalizedException, attempt, emittedStreamingEvent: false);
                await TryRecordAttemptAsync(
                    modelClient,
                    request,
                    invocationId,
                    providerReportedUsage: null,
                    request.InputSnapshot,
                    request.ActiveContext,
                    ModelInvocationKind.Completion,
                    attempt,
                    startedAtUtc,
                    success: false,
                    willRetry,
                    stopReason: null,
                    streamEventCount: 0,
                    normalizedException,
                    cancellationToken);

                if (!willRetry)
                {
                    ThrowPreservingPrimaryException(exception, normalizedException);
                }

                _logger.LogWarning(
                    normalizedException,
                    "Model completion attempt failed and will be retried. Attempt={Attempt}, MaxAttempts={MaxAttempts}, DelayMs={DelayMs}",
                    attempt,
                    _policy.MaxAttempts,
                    retryDelay.TotalMilliseconds);

                await _delayAsync(retryDelay, cancellationToken);
                retryDelay = NextDelay(retryDelay);
            }
            finally
            {
                attemptTimeout?.Dispose();
            }
        }
    }

    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
        IStreamingModelClient modelClient,
        ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentNullException.ThrowIfNull(request);

        string invocationId = Guid.NewGuid().ToString("N");
        TimeSpan retryDelay = _policy.InitialRetryDelay ?? TimeSpan.FromMilliseconds(200);
        for (int attempt = 1; ; attempt++)
        {
            bool emittedStreamingEvent = false;
            int streamEventCount = 0;
            string? stopReason = null;
            ModelCompletionResponse? terminalResponse = null;
            DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
            Exception? capturedException = null;
            bool willRetry = false;
            IAsyncEnumerator<AgentStreamEvent>? enumerator = null;
            CancellationTokenSource? attemptTimeout = null;
            Exception? disposeException = null;
            bool completedSuccessfully = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                attemptTimeout = CreateAttemptTimeout(cancellationToken);
                CancellationToken attemptToken = attemptTimeout?.Token ?? cancellationToken;
                enumerator = modelClient
                    .CompleteStreamingAsync(request, attemptToken)
                    .GetAsyncEnumerator(attemptToken);

                while (true)
                {
                    bool hasNext;
                    AgentStreamEvent? currentEvent = null;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                        if (hasNext)
                        {
                            currentEvent = enumerator.Current;
                            // Preserve raw provider diagnostics for direct readers. An interrupted
                            // answer must not be committed as a successful runtime invocation.
                            var reason = currentEvent.CompletionResponse?.StopReason ??
                                currentEvent.Metadata?.GetValueOrDefault(AgentStreamMetadataKeys.FinishReason);
                            if (reason is "length" or "content_filter" or "incomplete" or "failed" or "cancelled")
                            {
                                stopReason = reason;
                                throw new ModelProviderException(modelClient.GetType().Name, $"Incomplete stream ({reason}).");
                            }
                            if (terminalResponse is not null)
                                throw new InvalidOperationException("Model stream emitted an event after its terminal response.");

                            if (currentEvent.Kind == AgentStreamEventKind.ModelResponseCompleted)
                            {
                                terminalResponse = (currentEvent.CompletionResponse
                                    ?? throw new InvalidOperationException("Model stream terminal response is missing.")) with
                                {
                                    InvocationId = invocationId,
                                    InvocationAttempt = attempt
                                };
                                currentEvent = currentEvent with { CompletionResponse = terminalResponse };
                                stopReason = terminalResponse.StopReason;
                            }
                            else if (currentEvent.CompletionResponse is not null)
                            {
                                throw new InvalidOperationException("Model completion payload is only valid on a terminal event.");
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        capturedException = NormalizeModelInvocationException(exception, cancellationToken);
                        willRetry = ShouldRetry(capturedException, attempt, emittedStreamingEvent);
                        break;
                    }

                    if (!hasNext)
                    {
                        completedSuccessfully = true;
                        break;
                    }

                    emittedStreamingEvent = true;
                    streamEventCount++;
                    if (currentEvent!.Metadata?.TryGetValue(AgentStreamMetadataKeys.FinishReason, out string? finishReason) == true &&
                        !string.IsNullOrWhiteSpace(finishReason))
                    {
                        stopReason = finishReason;
                    }

                    yield return currentEvent;
                }
            }
            finally
            {
                if (enumerator is not null)
                {
                    try
                    {
                        await enumerator.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        disposeException = exception;
                    }
                }

                attemptTimeout?.Dispose();
            }

            if (disposeException is not null)
            {
                if (capturedException is null)
                {
                    capturedException = NormalizeModelInvocationException(disposeException, cancellationToken);
                    willRetry = ShouldRetry(capturedException, attempt, emittedStreamingEvent);
                }
                else
                {
                    _logger.LogWarning(
                        disposeException,
                        "Streaming model enumerator disposal failed after a primary invocation exception. Attempt={Attempt}, PrimaryException={PrimaryException}",
                        attempt,
                        capturedException.GetType().Name);
                }
            }

            if (completedSuccessfully && capturedException is null)
            {
                await TryRecordAttemptAsync(
                    modelClient,
                    request,
                    invocationId,
                    terminalResponse?.ProviderReportedUsage,
                    terminalResponse?.InputSnapshot ?? request.InputSnapshot,
                    request.ActiveContext,
                    ModelInvocationKind.Streaming,
                    attempt,
                    startedAtUtc,
                    success: true,
                    willRetry: false,
                    stopReason,
                    streamEventCount,
                    exception: null,
                    cancellationToken);

                yield break;
            }

            if (capturedException is null)
            {
                continue;
            }

            await TryRecordAttemptAsync(
                modelClient,
                request,
                invocationId,
                terminalResponse?.ProviderReportedUsage,
                terminalResponse?.InputSnapshot ?? request.InputSnapshot,
                request.ActiveContext,
                ModelInvocationKind.Streaming,
                attempt,
                startedAtUtc,
                success: false,
                willRetry,
                stopReason,
                streamEventCount,
                capturedException,
                cancellationToken);

            if (!willRetry)
            {
                ExceptionDispatchInfo.Capture(capturedException).Throw();
            }

            _logger.LogWarning(
                capturedException,
                "Model streaming attempt failed before output and will be retried. Attempt={Attempt}, MaxAttempts={MaxAttempts}, DelayMs={DelayMs}",
                attempt,
                _policy.MaxAttempts,
                retryDelay.TotalMilliseconds);

            await _delayAsync(retryDelay, cancellationToken);
            retryDelay = NextDelay(retryDelay);
        }
    }

    private static Exception NormalizeModelInvocationException(
        Exception exception,
        CancellationToken externalCancellationToken)
    {
        if (exception is OperationCanceledException && !externalCancellationToken.IsCancellationRequested)
        {
            return new TimeoutException("The model invocation attempt timed out.", exception);
        }

        return exception;
    }

    private static void ThrowPreservingPrimaryException(
        Exception originalException,
        Exception normalizedException)
    {
        if (ReferenceEquals(originalException, normalizedException))
        {
            ExceptionDispatchInfo.Capture(originalException).Throw();
        }

        throw normalizedException;
    }

    private async Task TryRecordAttemptAsync(
        IModelClient modelClient,
        ModelCompletionRequest request,
        string invocationId,
        ModelProviderReportedTokenUsage? providerReportedUsage,
        ModelInputSnapshot? inputSnapshot,
        ModelActiveContextSnapshot? activeContext,
        ModelInvocationKind kind,
        int attempt,
        DateTimeOffset startedAtUtc,
        bool success,
        bool willRetry,
        string? stopReason,
        int streamEventCount,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        Task? recordTask = null;
        try
        {
            ModelClientCapabilities capabilities = GetCapabilities(modelClient);
            using CancellationTokenSource recordTimeout = CreateRecordTimeout();
            recordTask = _recorder.RecordAsync(
                new ModelInvocationRecord(
                    Guid.NewGuid().ToString("N"),
                    request.Session.SessionId,
                    request.Thread.ThreadId,
                    request.Agent.AgentId,
                    capabilities.ProviderName,
                    capabilities.ModelName,
                    kind,
                    attempt,
                    _policy.MaxAttempts,
                    startedAtUtc,
                    DateTimeOffset.UtcNow,
                    success,
                    willRetry,
                    GetStatusCode(exception),
                    exception?.GetType().FullName ?? exception?.GetType().Name,
                    exception?.Message,
                    stopReason,
                    request.Messages.Count,
                    request.AvailableTools.Count,
                    streamEventCount,
                    CreateInvocationMetadata(capabilities, exception, willRetry))
                {
                    InvocationId = invocationId,
                    ProviderReportedUsage = providerReportedUsage,
                    InputSnapshot = inputSnapshot,
                    ActiveContext = activeContext
                },
                recordTimeout.Token);
            await recordTask.WaitAsync(recordTimeout.Token);
        }
        catch (Exception recordException)
        {
            ObserveLateFault(recordTask);
            _logger.LogWarning(
                recordException,
                "Model invocation audit record was not persisted. Kind={Kind}, Attempt={Attempt}, Success={Success}, Reason={Reason}",
                kind,
                attempt,
                success,
                recordException.GetType().Name);
        }
    }

    private static void ObserveLateFault(Task? task)
    {
        if (task is null || task.IsCompleted)
        {
            return;
        }

        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static IReadOnlyDictionary<string, string> CreateInvocationMetadata(
        ModelClientCapabilities capabilities,
        Exception? exception,
        bool willRetry)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [ModelClientCapabilityMetadataKeys.SupportsStreaming] = capabilities.SupportsStreaming.ToString(),
            [ModelClientCapabilityMetadataKeys.SupportsToolCalling] = capabilities.SupportsToolCalling.ToString(),
            [ModelClientCapabilityMetadataKeys.SupportsVision] = capabilities.SupportsVision.ToString(),
            [ModelClientCapabilityMetadataKeys.SupportsStructuredOutput] = capabilities.SupportsStructuredOutput.ToString(),
            [ModelClientCapabilityMetadataKeys.ToolCallFormat] = capabilities.ToolCallFormat.ToString(),
            [ModelClientCapabilityMetadataKeys.VisionInputFormat] = capabilities.VisionInputFormat.ToString(),
            [ModelClientCapabilityMetadataKeys.StructuredOutputFormat] = capabilities.StructuredOutputFormat.ToString()
        };

        if (capabilities.MaxInputTokens is not null)
        {
            metadata[ModelClientCapabilityMetadataKeys.MaxInputTokens] = capabilities.MaxInputTokens.Value.ToString();
        }

        if (capabilities.MaxOutputTokens is not null)
        {
            metadata[ModelClientCapabilityMetadataKeys.MaxOutputTokens] = capabilities.MaxOutputTokens.Value.ToString();
        }

        if (capabilities.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> item in capabilities.Metadata)
            {
                metadata[item.Key] = item.Value;
            }
        }

        if (exception is not null)
        {
            foreach (KeyValuePair<string, string> item in AgentKernelErrorFactory
                         .FromException(exception, capabilities.ProviderName, willRetry)
                         .ToMetadata())
            {
                metadata[item.Key] = item.Value;
            }
        }

        return metadata;
    }

    private static ModelClientCapabilities GetCapabilities(IModelClient modelClient)
    {
        return modelClient is IModelClientCapabilityProvider capabilityProvider
            ? capabilityProvider.Capabilities
            : new ModelClientCapabilities(modelClient.GetType().Name, modelClient.GetType().Name);
    }

    private static int? GetStatusCode(Exception? exception)
    {
        return exception is ModelProviderException providerException
            ? providerException.StatusCode
            : null;
    }

    private CancellationTokenSource? CreateAttemptTimeout(CancellationToken cancellationToken)
    {
        if (_policy.AttemptTimeout is not { } timeout)
        {
            return null;
        }

        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private CancellationTokenSource CreateRecordTimeout()
    {
        TimeSpan timeout = _policy.RecordTimeout ?? DefaultRecordTimeout;
        CancellationTokenSource source = new();
        source.CancelAfter(timeout);
        return source;
    }

    private bool ShouldRetry(Exception exception, int attempt, bool emittedStreamingEvent)
    {
        if (attempt >= _policy.MaxAttempts || emittedStreamingEvent)
        {
            return false;
        }

        if (exception is OperationCanceledException)
        {
            return false;
        }

        if (exception is ModelProviderException providerException)
        {
            return providerException.StatusCode is int statusCode &&
                   (_policy.RetryableStatusCodes ?? DefaultRetryableStatusCodes).Contains(statusCode);
        }

        return exception is HttpRequestException or TimeoutException;
    }

    private TimeSpan NextDelay(TimeSpan currentDelay)
    {
        TimeSpan maxDelay = _policy.MaxRetryDelay ?? TimeSpan.FromSeconds(2);
        double nextMilliseconds = currentDelay.TotalMilliseconds * _policy.BackoffMultiplier;
        if (nextMilliseconds >= maxDelay.TotalMilliseconds)
        {
            return maxDelay;
        }

        return TimeSpan.FromMilliseconds(nextMilliseconds);
    }

    private static ModelInvocationPolicy NormalizePolicy(ModelInvocationPolicy policy)
    {
        if (policy.MaxAttempts < 1)
        {
            throw new InvalidOperationException("Model invocation MaxAttempts must be at least 1.");
        }

        if (policy.AttemptTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Model invocation AttemptTimeout must be greater than zero.");
        }

        if (policy.InitialRetryDelay is { } initialDelay && initialDelay < TimeSpan.Zero)
        {
            throw new InvalidOperationException("Model invocation InitialRetryDelay cannot be negative.");
        }

        if (policy.MaxRetryDelay is { } maxDelay && maxDelay < TimeSpan.Zero)
        {
            throw new InvalidOperationException("Model invocation MaxRetryDelay cannot be negative.");
        }

        if (policy.RecordTimeout is { } recordTimeout && recordTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Model invocation RecordTimeout must be greater than zero.");
        }

        if (policy.BackoffMultiplier < 1)
        {
            throw new InvalidOperationException("Model invocation BackoffMultiplier must be at least 1.");
        }

        return policy;
    }
}
