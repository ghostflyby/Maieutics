using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Maieutics.Web;

/// <summary>
///     Reports a policy or DNS rejection raised by <see cref="WebFetchHttpHandler" /> before a
///     socket connection is opened.
/// </summary>
internal sealed class WebFetchGuardException(
    string code,
    string message,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    internal string Code { get; } = code;
}

/// <summary>
///     Hardens single-hop HTTP requests for the model-facing <c>web_fetch</c> tool. Every hop is
///     validated, resolved, checked against <see cref="WebAddressPolicy" />, locked to HTTP/1.1
///     (preventing HTTP/2 connection coalescing across hosts), and pinned to the validated
///     addresses via the default <see cref="SocketsHttpHandler" /> connect callback. Automatic
///     redirects, proxies, and cookies are disabled so callers must handle each redirect hop
///     explicitly.
/// </summary>
internal sealed class WebFetchHttpHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<IReadOnlyList<IPAddress>> PinnedAddressesKey =
        new("maieutics.webFetch.pinnedAddresses");

    private readonly IWebAddressResolver _resolver;

    internal WebFetchHttpHandler(
        WebFetchOptions? options = null,
        IWebAddressResolver? resolver = null,
        HttpMessageHandler? innerHandler = null)
        : base(innerHandler ?? CreateDefaultInnerHandler(ValidateOptions(options)))
    {
        _resolver = resolver ?? new SystemWebAddressResolver();
    }

    internal static void ValidateTarget(Uri? uri)
    {
        if (uri is null ||
            !uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new WebFetchGuardException(
                "web_fetch_scheme_forbidden",
                "web_fetch accepts absolute http and https URLs without embedded credentials.");
        if (WebAddressPolicy.IsLocalHost(uri.DnsSafeHost))
            throw new WebFetchGuardException(
                "web_fetch_forbidden_address",
                $"web_fetch does not allow the local host '{uri.DnsSafeHost}'.");
    }

    internal static bool TryGetPinnedAddresses(
        HttpRequestMessage request,
        [NotNullWhen(true)] out IReadOnlyList<IPAddress>? addresses)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Options.TryGetValue(PinnedAddressesKey, out addresses);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = request.RequestUri;
        ValidateTarget(uri);
        if (uri is null)
            throw new WebFetchGuardException(
                "web_fetch_scheme_forbidden",
                "web_fetch accepts absolute http and https URLs without embedded credentials.");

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

    private static SocketsHttpHandler CreateDefaultInnerHandler(WebFetchOptions options)
    {
        return new SocketsHttpHandler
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
