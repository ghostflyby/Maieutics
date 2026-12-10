using System.Net;
using System.Net.Sockets;

namespace Maieutics.Web;

/// <summary>
///     The production HTTP GET transport. It disables automatic redirects, proxies, cookies, and
///     HTTP/2 connection coalescing, and pins every connection to an address the caller already
///     validated. A redirect is therefore a fresh request that the fetch pipeline authorizes and
///     resolves again instead of an opaque handler follow.
/// </summary>
internal sealed class HttpWebFetchTransport : IWebFetchTransport, IDisposable
{
    private static readonly HttpRequestOptionsKey<IReadOnlyList<IPAddress>> PinnedAddressesKey =
        new("maieutics.webFetch.pinnedAddresses");

    private readonly HttpClient _client;

    internal HttpWebFetchTransport(WebFetchOptions options, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (handler is null)
        {
            handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = options.ConnectTimeout,
                ConnectCallback = ConnectAsync,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 8
            };
        }

        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<WebFetchTransportResponse> SendAsync(
        WebFetchTransportRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, request.Uri);
        message.Version = HttpVersion.Version11;
        message.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        message.Headers.TryAddWithoutValidation("User-Agent", request.UserAgent);
        message.Headers.TryAddWithoutValidation(
            "Accept",
            "text/html,application/xhtml+xml,text/plain;q=0.9,application/json;q=0.8,*/*;q=0.5");
        message.Options.Set(PinnedAddressesKey, request.Addresses);
        using var response = await _client.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        var body = await ReadBoundedAsync(response.Content, request.MaximumResponseBytes, cancellationToken)
            .ConfigureAwait(false);
        return new WebFetchTransportResponse(
            (int)response.StatusCode,
            response.Headers.Location?.ToString(),
            response.Content.Headers.ContentType?.ToString(),
            response.Content.Headers.ContentDisposition?.ToString(),
            body.Body,
            body.Truncated);
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private static async Task<(byte[] Body, bool Truncated)> ReadBoundedAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var body = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) return (body.ToArray(), false);

            var remaining = maximumBytes - (int)body.Length;
            if (read > remaining)
            {
                body.Write(buffer, 0, remaining);
                return (body.ToArray(), true);
            }

            body.Write(buffer, 0, read);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (!context.InitialRequestMessage.Options.TryGetValue(PinnedAddressesKey, out var addresses) ||
            addresses is not { Count: > 0 })
            throw new HttpRequestException("The web fetch request carried no validated addresses.");

        Exception? failure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(
                    new IPEndPoint(address, context.DnsEndPoint.Port),
                    cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                socket.Dispose();
                failure = exception;
            }
        }

        throw new HttpRequestException("No validated address accepted the connection.", failure);
    }
}
