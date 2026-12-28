using System.Net;
using System.Net.Sockets;

namespace AgentKernel.Next.Abstractions;

internal interface IControlledSingleSubmissionModelClient
{
    ModelInputSnapshot CreateSingleSubmissionInputSnapshot(ModelCompletionRequest request);
    Task<ModelCompletionResponse> CompleteSingleSubmissionAsync(ModelCompletionRequest request,
        SingleSubmissionModelTransport transport, CancellationToken cancellationToken);
}

/// <summary>
/// Explicit outbound transport for one-shot evaluation requests. Each send owns a fresh connection,
/// permits one content serialization, and disables redirect, cookie and authentication replay.
/// Proxy selection is explicit. The caller owns the authorization to disclose the request.
/// </summary>
public sealed class SingleSubmissionModelTransport
{
    private readonly Uri? _proxy;
    private readonly TimeSpan _timeout;
    private readonly Func<HttpMessageHandler>? _testHandler;

    public SingleSubmissionModelTransport(TimeSpan? timeout = null, Uri? proxy = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(60);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (proxy is not null && (!proxy.IsAbsoluteUri ||
            proxy.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(proxy.UserInfo) ||
            !string.IsNullOrEmpty(proxy.Query) || !string.IsNullOrEmpty(proxy.Fragment)))
            throw new ArgumentException("The proxy must be an absolute HTTP(S) URI without credentials.", nameof(proxy));
        _proxy = proxy;
    }

    internal SingleSubmissionModelTransport(Func<HttpMessageHandler> testHandler) : this()
    {
        _testHandler = testHandler ?? throw new ArgumentNullException(nameof(testHandler));
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        cancellationToken = deadline.Token;
        if (request.Method != HttpMethod.Post || request.Content is null || request.RequestUri is not { IsAbsoluteUri: true } uri ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Single-submission transport requires a protected POST endpoint.");
        byte[] bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length > 8 * 1024 * 1024)
            throw new InvalidOperationException("Single-submission request exceeds its bound.");
        var content = new SingleWriteContent(bytes);
        foreach (var header in request.Content.Headers)
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        request.Content.Dispose();
        request.Content = content;
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        request.Headers.ConnectionClose = true;
        request.Headers.ExpectContinue = false;
        int connectionAttempts = 0;
        using HttpMessageHandler handler = _testHandler?.Invoke() ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            UseProxy = _proxy is not null,
            Proxy = _proxy is null ? null : new WebProxy(_proxy),
            ConnectCallback = async (context, token) =>
            {
                if (Interlocked.Increment(ref connectionAttempts) != 1)
                    throw new HttpRequestException("Single-submission connection already attempted.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using HttpClient client = new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        // Buffer the response before disposing this call's owned transport. Both adapters enforce
        // their parsing bound; the response-body bound here applies before buffering.
        using HttpResponseMessage response = await client.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffered = new();
        byte[] chunk = new byte[8192];
        int count;
        while ((count = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (buffered.Length + count > 8 * 1024 * 1024)
                throw new HttpRequestException("Single-submission response exceeds its bound.");
            await buffered.WriteAsync(chunk.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        var detached = new HttpResponseMessage(response.StatusCode)
        {
            Version = response.Version,
            Content = new ByteArrayContent(buffered.ToArray())
        };
        foreach (var header in response.Headers) detached.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var header in response.Content.Headers) detached.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return detached;
    }

    private sealed class SingleWriteContent(byte[] bytes) : HttpContent
    {
        private int _writes;
        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _writes) != 1)
                throw new HttpRequestException("Single-submission body already sent.");
            return stream.WriteAsync(bytes, cancellationToken).AsTask();
        }
    }
}
