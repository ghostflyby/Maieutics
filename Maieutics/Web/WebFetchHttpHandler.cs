using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Maieutics.Web;

/// <summary>
///     Hardens single-hop HTTP requests for the model-facing <c>web_fetch</c> tool. Every hop is
///     validated, resolved, checked against <see cref="WebAddressPolicy" />, locked to HTTP/1.1
///     (preventing HTTP/2 connection coalescing across hosts), and pinned to the validated
///     addresses via the default <see cref="SocketsHttpHandler" /> connect callback. Automatic
///     redirects, proxies, cookies, and synchronous requests are disabled so callers must handle
///     each redirect hop asynchronously and explicitly.
/// </summary>
internal sealed class WebFetchHttpHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<IReadOnlyList<IPAddress>> PinnedAddressesKey =
        new("maieutics.webFetch.pinnedAddresses");

    private readonly IWebAddressResolver _resolver;

    internal WebFetchHttpHandler(WebFetchOptions? options = null)
        : this(
            new SystemWebAddressResolver(),
            CreateDefaultInnerHandler(ValidateOptions(options), ConnectSocketAsync))
    {
    }

    private WebFetchHttpHandler(
        IWebAddressResolver resolver,
        HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _resolver = resolver;
    }

    internal static WebFetchHttpHandler CreateForTesting(
        WebFetchOptions? options = null,
        IWebAddressResolver? resolver = null,
        HttpMessageHandler? innerHandler = null)
    {
        var effective = ValidateOptions(options);
        return new WebFetchHttpHandler(
            resolver ?? new SystemWebAddressResolver(),
            innerHandler ?? CreateDefaultInnerHandler(effective, ConnectSocketAsync));
    }

    internal static WebFetchHttpHandler CreateWithConnectorForTesting(
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect,
        WebFetchOptions? options = null,
        IWebAddressResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(connect);
        var effective = ValidateOptions(options);
        return new WebFetchHttpHandler(
            resolver ?? new SystemWebAddressResolver(),
            CreateDefaultInnerHandler(effective, connect));
    }

    internal static bool TryGetPinnedAddresses(
        HttpRequestMessage request,
        [NotNullWhen(true)] out IReadOnlyList<IPAddress>? addresses)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Options.TryGetValue(PinnedAddressesKey, out addresses);
    }

    protected override HttpResponseMessage Send(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Web fetch requires asynchronous requests.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = WebTargetPolicy.Validate(request.RequestUri);
        var addresses = await ResolveAsync(uri, cancellationToken).ConfigureAwait(false);
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        request.Options.Set(PinnedAddressesKey, addresses);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveAsync(Uri uri, CancellationToken cancellationToken)
    {
        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await _resolver.ResolveAsync(uri.DnsSafeHost, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            throw new WebFetchGuardException(
                "web_fetch_dns_failed",
                $"The host '{uri.DnsSafeHost}' could not be resolved.",
                exception);
        }

        if (addresses.Count == 0)
            throw new WebFetchGuardException(
                "web_fetch_dns_failed",
                $"The host '{uri.DnsSafeHost}' returned no addresses.");
        if (addresses.Any(static address => !WebAddressPolicy.IsPublic(address)))
            throw new WebFetchGuardException(
                "web_fetch_forbidden_address",
                $"The host '{uri.DnsSafeHost}' resolves to an address that is not publicly routable.");
        return addresses;
    }

    private static WebFetchOptions ValidateOptions(WebFetchOptions? options)
    {
        var effective = options ?? WebFetchOptions.Default;
        effective.Validate();
        return effective;
    }

    private static SocketsHttpHandler CreateDefaultInnerHandler(
        WebFetchOptions options,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = options.ConnectTimeout,
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context, connect, cancellationToken),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8
        };
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect,
        CancellationToken cancellationToken)
    {
        if (!context.InitialRequestMessage.Options.TryGetValue(PinnedAddressesKey, out var addresses) ||
            addresses is not { Count: > 0 })
            throw new HttpRequestException("The web fetch request carried no validated addresses.");

        Exception? failure = null;
        foreach (var address in addresses)
        {
            try
            {
                return await connect(
                    new IPEndPoint(address, context.DnsEndPoint.Port),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                failure = exception;
            }
        }

        throw new HttpRequestException("No validated address accepted the connection.", failure);
    }

    private static async ValueTask<Stream> ConnectSocketAsync(
        IPEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
