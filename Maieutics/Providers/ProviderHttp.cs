namespace Maieutics.Providers;

internal static class ProviderHttp
{
    internal static readonly SocketsHttpHandler Shared = new()
    {
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    };

    internal static readonly HttpClient Discovery = new(Shared, disposeHandler: false);

    internal sealed class PooledTransport : HttpMessageHandler
    {
        private static readonly HttpMessageInvoker Sender = new(Shared, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Sender.SendAsync(request, cancellationToken);
    }
}
