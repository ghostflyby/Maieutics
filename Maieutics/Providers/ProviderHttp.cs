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

    // A snapshot may retire while a profile, discovery request or probe still uses its client.
    internal sealed class SourceClient : IDisposable
    {
        private readonly Lock _gate = new();
        private HttpClient? _client;
        private int _leases;
        private bool _retired;

        internal Lease Acquire(Func<HttpClient> create)
        {
            lock (_gate)
            {
                // A request that captured the old snapshot before publication can still finish.
                _client ??= create();
                _leases++;
                return new Lease(this, _client);
            }
        }

        public void Dispose() => Release(retire: true);

        private void Release(bool retire)
        {
            HttpClient? client;
            lock (_gate)
            {
                if (retire) _retired = true;
                else _leases--;
                if (!_retired || _leases != 0) return;
                client = _client;
                _client = null;
            }

            client?.Dispose();
        }

        internal sealed class Lease(SourceClient owner, HttpClient client) : IDisposable
        {
            private SourceClient? _owner = owner;
            internal HttpClient Client { get; } = client;
            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(retire: false);
        }
    }

    internal sealed class PooledTransport : HttpMessageHandler
    {
        private static readonly HttpMessageInvoker Sender = new(Shared, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Sender.SendAsync(request, cancellationToken);
    }
}
