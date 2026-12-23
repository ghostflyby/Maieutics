using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Secrets;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.ChatGpt;

/// <summary>Abstraction for the temporary PKCE loopback callback listener so tests can drive
/// callbacks deterministically without binding port 1455.</summary>
internal interface IChatGptLoopbackListener : IAsyncDisposable
{
    Uri RedirectUri { get; }

    Task<ChatGptLoopbackCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken);
}

internal sealed record ChatGptLoopbackCallbackResult(
    string? Code,
    string? State,
    string? Error,
    Func<bool, string, Task> RespondAsync);

internal interface IChatGptLoopbackListenerFactory
{
    IChatGptLoopbackListener Start(int port, string path);
}

internal sealed class HttpChatGptLoopbackListenerFactory : IChatGptLoopbackListenerFactory
{
    public IChatGptLoopbackListener Start(int port, string path) => new HttpChatGptLoopbackListener(port, path);

    private sealed class HttpChatGptLoopbackListener : IChatGptLoopbackListener
    {
        private readonly HttpListener _listener = new();
        private readonly string _expectedPath;
        private int _disposed;

        internal HttpChatGptLoopbackListener(int port, string path)
        {
            _expectedPath = path.StartsWith('/') ? path : "/" + path;
            RedirectUri = new Uri($"http://localhost:{port}{_expectedPath}");
            var prefix = $"http://127.0.0.1:{port}/";
            var localhostPrefix = $"http://localhost:{port}/";
            _listener.Prefixes.Add(prefix);
            _listener.Prefixes.Add(localhostPrefix);
            try
            {
                _listener.Start();
            }
            catch (HttpListenerException exception)
            {
                _listener.Close();
                throw new ChatGptAuthException(
                    "oauth_callback_port_in_use",
                    $"The local OAuth callback port {port} is unavailable. Switch to Device Code login or paste the callback URL manually.",
                    exception);
            }
            catch (Exception exception)
            {
                _listener.Close();
                throw new ChatGptAuthException(
                    "oauth_callback_unavailable",
                    $"Could not start the local OAuth callback listener on port {port}.",
                    exception);
            }
        }

        public Uri RedirectUri { get; }

        public async Task<ChatGptLoopbackCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken)
        {
            using var cancelRegistration = cancellationToken.Register(
                static state =>
                {
                    if (state is HttpChatGptLoopbackListener self) self.Stop();
                },
                this);
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                var request = context.Request;
                if (!string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(request.Url?.AbsolutePath, _expectedPath, StringComparison.Ordinal))
                {
                    await WriteHtmlAsync(context.Response, 404, "Not found.").ConfigureAwait(false);
                    continue;
                }

                var query = HttpChatGptLoopbackListenerFactory.ParseQuery(request.Url?.Query);
                return new ChatGptLoopbackCallbackResult(
                    query.GetValueOrDefault("code"),
                    query.GetValueOrDefault("state"),
                    query.GetValueOrDefault("error"),
                    async (ok, message) =>
                    {
                        await WriteHtmlAsync(context.Response, ok ? 200 : 400, message).ConfigureAwait(false);
                    });
            }

            throw new OperationCanceledException(cancellationToken);
        }

        private void Stop()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                _listener.Stop();
            }
            catch (ObjectDisposedException)
            {
                // Already closed.
            }
            catch (HttpListenerException)
            {
                // Listener was stopped concurrently.
            }
            finally
            {
                _listener.Close();
            }
        }

        public ValueTask DisposeAsync()
        {
            Stop();
            return ValueTask.CompletedTask;
        }

        private static async Task WriteHtmlAsync(HttpListenerResponse response, int statusCode, string message)
        {
            try
            {
                var encoded = WebUtility.HtmlEncode(message);
                var html =
                    "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
                    "<title>Maieutics ChatGPT Sign-in</title>" +
                    "<style>body{font-family:system-ui,-apple-system,sans-serif;max-width:520px;margin:64px auto;padding:0 20px;color:#1f2328;line-height:1.5}h1{font-size:1.25rem}</style>" +
                    $"</head><body><h1>Maieutics</h1><p>{encoded}</p></body></html>";
                var bytes = Encoding.UTF8.GetBytes(html);
                response.StatusCode = statusCode;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                // Browser closed the connection early.
            }
            catch (ObjectDisposedException)
            {
                // Listener stopped concurrently.
            }
            finally
            {
                try
                {
                    response.OutputStream.Close();
                }
                catch
                {
                    // Best effort close.
                }
            }
        }
    }

    internal static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;
        var span = query.AsSpan();
        if (span[0] == '?') span = span[1..];
        while (!span.IsEmpty)
        {
            var amp = span.IndexOf('&');
            var pair = amp >= 0 ? span[..amp] : span;
            span = amp >= 0 ? span[(amp + 1)..] : [];
            if (pair.IsEmpty) continue;
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                result[Uri.UnescapeDataString(pair.ToString().Replace('+', ' '))] = string.Empty;
            }
            else
            {
                var key = Uri.UnescapeDataString(pair[..eq].ToString().Replace('+', ' '));
                var value = Uri.UnescapeDataString(pair[(eq + 1)..].ToString().Replace('+', ' '));
                result[key] = value;
            }
        }

        return result;
    }
}

/// <summary>
///     Owns ChatGPT OAuth 2.0 authentication flows (PKCE browser loopback, Device Code, and
///     manual callback), single-flight token refresh, and native secret persistence.
/// </summary>
internal sealed class ChatGptAuthService : IAsyncDisposable
{
    private static readonly TimeSpan PkceTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DeviceTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(2);

    private readonly ISecretStore _secrets;
    private readonly ChatGptAccountMetadataStore _metadata;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IChatGptLoopbackListenerFactory _loopbackFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<ChatGptAuthService>? _logger;
    private readonly Uri _issuer;
    private readonly Uri _backendEndpoint;
    private readonly string _clientId;
    private readonly int _callbackPort;
    private readonly string _callbackPath;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, SemaphoreSlim> _refreshLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedToken> _tokenCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _logoutEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LoginFlowState> _flows = new(StringComparer.Ordinal);
    private readonly List<Action> _changeListeners = [];
    private int _disposed;

    public ChatGptAuthService(
        ISecretStore secrets,
        ChatGptAccountMetadataStore metadata,
        TimeProvider time,
        ILogger<ChatGptAuthService> logger)
        : this(secrets, metadata, time, logger, null)
    {
    }

    internal ChatGptAuthService(
        ISecretStore secrets,
        ChatGptAccountMetadataStore metadata,
        TimeProvider? time = null,
        ILogger<ChatGptAuthService>? logger = null,
        HttpClient? oauthHttpClient = null,
        IChatGptLoopbackListenerFactory? loopbackFactory = null,
        Uri? issuer = null,
        string? clientId = null,
        int callbackPort = ChatGptProtocol.DefaultCallbackPort,
        string callbackPath = ChatGptProtocol.DefaultCallbackPath,
        Uri? backendEndpoint = null)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _ownsHttpClient = oauthHttpClient is null;
        _httpClient = oauthHttpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _loopbackFactory = loopbackFactory ?? new HttpChatGptLoopbackListenerFactory();
        _issuer = EnsureTrailingSlash(issuer ?? ChatGptProtocol.DefaultIssuer);
        _backendEndpoint = EnsureTrailingSlash(backendEndpoint ?? ChatGptProtocol.DefaultEndpoint);
        _clientId = string.IsNullOrWhiteSpace(clientId) ? ChatGptProtocol.DefaultClientId : clientId;
        _callbackPort = callbackPort;
        _callbackPath = callbackPath;
    }

    internal string StorageBackendWireName => _secrets.BackendWireName;

    internal bool IsNativeProtected => _secrets.IsNativeProtected;

    internal IDisposable RegisterAccountsChanged(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _changeListeners.Add(callback);
        }

        return new ChangeSubscription(this, callback);
    }

    internal IReadOnlyList<ChatGptAccountSummary> ListAccounts()
    {
        var records = _metadata.List();
        return records.Select(ToSummary).ToArray();
    }

    internal IReadOnlyList<string> ListSignedInAccountNames()
    {
        return _metadata.List()
            .Where(static record => record.SignedIn)
            .Select(static record => record.Account)
            .ToArray();
    }

    internal ChatGptAccountSummary? GetAccount(string account)
    {
        var normalized = NormalizeAccount(account);
        return _metadata.TryGet(normalized) is { } record ? ToSummary(record) : null;
    }

    internal IReadOnlyList<ChatGptDiscoveredModel> GetCachedModels(string? account)
    {
        var normalized = NormalizeAccount(account);
        var record = _metadata.TryGet(normalized);
        if (record is null || !record.SignedIn) return [];
        if (record.StorageBackend is { Length: > 0 } storedBackend &&
            !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return record.Models is { Length: > 0 } models ? models : [];
    }

    internal string? GetCredentialRevision(string? account)
    {
        var normalized = NormalizeAccount(account);
        var record = _metadata.TryGet(normalized);
        if (record is null || !record.SignedIn) return null;
        if (record.StorageBackend is { Length: > 0 } storedBackend &&
            !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(record.CredentialRevision) ? "legacy" : record.CredentialRevision;
    }

    internal ChatGptDiscoveredModel? GetDefaultModel(string? account)
    {
        var models = GetCachedModels(account);
        return models.Count > 0 ? models[0] : null;
    }

    internal async Task<bool> RecordDiscoveredModelsAsync(
        string? account,
        IReadOnlyList<ChatGptDiscoveredModel> models,
        string? expectedCredentialRevision,
        long? expectedUpdatedAtUnixSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (models.Count == 0) return false;

        var normalized = NormalizeAccount(account);
        var next = models.ToArray();
        var (accepted, defaultChanged) = await _metadata.ExecuteWithCrossProcessLockAsync(tx =>
        {
            var existing = tx.TryGet(normalized);
            if (existing is null || !existing.SignedIn)
                return Task.FromResult((Accepted: false, DefaultChanged: false));

            if (existing.StorageBackend is { Length: > 0 } storedBackend &&
                !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult((Accepted: false, DefaultChanged: false));

            if (!MatchesCredentialRevision(existing, expectedCredentialRevision, expectedUpdatedAtUnixSeconds))
                return Task.FromResult((Accepted: false, DefaultChanged: false));

            var previousDefault = existing.Models is { Length: > 0 } current ? current[0] : null;
            var updated = existing with
            {
                Models = next,
                UpdatedAtUnixSeconds = _time.GetUtcNow().ToUnixTimeSeconds()
            };
            tx.Upsert(updated);
            return Task.FromResult((Accepted: true, DefaultChanged: previousDefault != next[0]));
        }, cancellationToken).ConfigureAwait(false);

        if (defaultChanged)
            NotifyAccountsChanged();

        return accepted;
    }

    internal async Task<ChatGptLoginStartResult> StartLoginAsync(
        string? account,
        ChatGptLoginMode mode,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var normalizedAccount = NormalizeAccount(account);
        EnsureBackendOwnership(normalizedAccount, "sign in to");
        await CancelActiveFlowsForAccountAsync(normalizedAccount).ConfigureAwait(false);

        return mode switch
        {
            ChatGptLoginMode.Pkce => StartPkceFlow(normalizedAccount),
            ChatGptLoginMode.Device => await StartDeviceFlowAsync(normalizedAccount, cancellationToken)
                .ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported login mode.")
        };
    }

    internal ChatGptLoginFlowStatus? GetLoginFlowStatus(string flowId)
    {
        if (string.IsNullOrWhiteSpace(flowId)) return null;
        lock (_gate)
        {
            return _flows.TryGetValue(flowId, out var flow) ? flow.ToStatus(this) : null;
        }
    }

    /// <summary>Awaits completion of the login flow identified by <paramref name="flowId" />
    /// and returns its settled status, or null when no flow matches.</summary>
    internal async Task<ChatGptLoginFlowStatus?> WaitForLoginFlowAsync(
        string flowId,
        CancellationToken cancellationToken = default)
    {
        LoginFlowState? flow;
        lock (_gate)
        {
            _flows.TryGetValue(flowId, out flow);
        }

        if (flow is null) return null;
        await flow.WaitForSettledAsync(cancellationToken).ConfigureAwait(false);
        return flow.ToStatus(this);
    }

    internal async Task<ChatGptLoginFlowStatus> CompleteManualCallbackAsync(
        string flowId,
        string callbackUrl,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(flowId) || string.IsNullOrWhiteSpace(callbackUrl))
            throw new ChatGptAuthException("invalid_request", "A flow id and callback URL are required.");

        if (!Uri.TryCreate(callbackUrl.Trim(), UriKind.Absolute, out var parsedUri))
            throw new ChatGptAuthException("invalid_callback_url", "The pasted callback URL is not a valid absolute URI.");

        var query = HttpChatGptLoopbackListenerFactory.ParseQuery(parsedUri.Query);
        if (query.TryGetValue("error", out var error) && !string.IsNullOrWhiteSpace(error))
            throw new ChatGptAuthException("oauth_denied", "The authorization server rejected the sign-in request.");

        var code = query.GetValueOrDefault("code");
        var state = query.GetValueOrDefault("state");
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            throw new ChatGptAuthException("invalid_callback_url", "The callback URL must contain both 'code' and 'state' query parameters.");

        LoginFlowState? flow;
        lock (_gate)
        {
            _flows.TryGetValue(flowId, out flow);
        }

        if (flow is null)
            throw new ChatGptAuthException("flow_not_found", "No active login flow matches this id.");
        if (flow.Mode != ChatGptLoginMode.Pkce || flow.ExpectedState is null || flow.CodeVerifier is null || flow.RedirectUri is null)
            throw new ChatGptAuthException("invalid_request", "Manual callback completion is only valid for browser PKCE sign-in flows.");
        if (!flow.TryConsumeState(state))
            throw new ChatGptAuthException("invalid_state", "The callback state did not match or the login flow already completed.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(flow.Token, cancellationToken);
        var exchangeTask = CompleteManualExchangeAsync(flow, code, flow.CodeVerifier, flow.RedirectUri, linked.Token);
        flow.TrackManualCompletion(exchangeTask);
        return await exchangeTask.ConfigureAwait(false);
    }

    private async Task<ChatGptLoginFlowStatus> CompleteManualExchangeAsync(
        LoginFlowState flow,
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        try
        {
            var summary = await ExchangeAuthorizationCodeAsync(
                    flow,
                    code,
                    codeVerifier,
                    redirectUri,
                    cancellationToken)
                .ConfigureAwait(false);
            if (summary is not null)
            {
                flow.Complete(summary);
                NotifyAccountsChanged();
            }

            await flow.StopLoopbackOnlyAsync().ConfigureAwait(false);
            return flow.ToStatus(this);
        }
        catch (OperationCanceledException)
        {
            if (flow.IsPending) flow.Cancel();
            await flow.StopLoopbackOnlyAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            var errorCode = exception is ChatGptAuthException authEx ? authEx.Code : "token_exchange_failed";
            flow.Fail(errorCode, exception.Message);
            await flow.StopLoopbackOnlyAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<bool> CancelLoginFlowAsync(string flowId)
    {
        LoginFlowState? flow;
        lock (_gate)
        {
            _flows.TryGetValue(flowId, out flow);
        }

        if (flow is null) return false;
        flow.Cancel();
        await flow.StopBackgroundAsync().ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> LogoutAsync(string? account, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var normalizedAccount = NormalizeAccount(account);
        IncrementLogoutEpoch(normalizedAccount);
        await CancelActiveFlowsForAccountAsync(normalizedAccount).ConfigureAwait(false);

        var gate = GetRefreshGate(normalizedAccount);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool removed;
        try
        {
            IncrementLogoutEpoch(normalizedAccount);
            try
            {
                removed = await _metadata.ExecuteWithCrossProcessLockAsync(async tx =>
                {
                    EnsureBackendOwnership(normalizedAccount, "sign out", tx.TryGet(normalizedAccount));
                    var deletedSecret = await _secrets
                        .DeleteAsync(new SecretKey(ChatGptProtocol.SecretNamespace, normalizedAccount), cancellationToken)
                        .ConfigureAwait(false);
                    lock (_gate)
                    {
                        _tokenCache.Remove(normalizedAccount);
                    }

                    var deletedMeta = tx.Remove(normalizedAccount);
                    return deletedSecret || deletedMeta;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Always evict this process's cached token on logout failure without modifying the
                // shared secret store outside the cross-process lock.
                lock (_gate)
                {
                    _tokenCache.Remove(normalizedAccount);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }

        if (removed) NotifyAccountsChanged();
        return removed;
    }

    /// <summary>Returns a valid bearer token for <paramref name="account" />, refreshing
    /// single-flight when near expiry or when <paramref name="failedGeneration" /> signals a
    /// rejected token.</summary>
    internal async Task<ChatGptResolvedToken> AcquireAccessTokenAsync(
        string? account,
        long? failedGeneration = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var normalizedAccount = NormalizeAccount(account);
        var meta = ValidateAccountOwnershipForRead(normalizedAccount);
        var now = _time.GetUtcNow();
        var staleRevisionDetected = false;

        lock (_gate)
        {
            if (_tokenCache.TryGetValue(normalizedAccount, out var cached))
            {
                if (!HasMatchingMetadata(cached, meta))
                {
                    _tokenCache.Remove(normalizedAccount);
                    staleRevisionDetected = true;
                }
                else if (cached.Generation != failedGeneration &&
                         cached.ExpiresAt > now.Add(RefreshWindow))
                {
                    return new ChatGptResolvedToken(
                        cached.AccessToken,
                        cached.AccountId,
                        cached.Generation,
                        cached.CredentialRevision,
                        cached.MetadataUpdatedAtUnixSeconds);
                }
            }
        }

        var gate = GetRefreshGate(normalizedAccount);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            meta = ValidateAccountOwnershipForRead(normalizedAccount);
            now = _time.GetUtcNow();
            lock (_gate)
            {
                if (_tokenCache.TryGetValue(normalizedAccount, out var cached))
                {
                    if (!HasMatchingMetadata(cached, meta))
                    {
                        _tokenCache.Remove(normalizedAccount);
                        staleRevisionDetected = true;
                    }
                    else if (cached.Generation != failedGeneration &&
                             cached.ExpiresAt > now.Add(RefreshWindow))
                    {
                        return new ChatGptResolvedToken(
                            cached.AccessToken,
                            cached.AccountId,
                            cached.Generation,
                            cached.CredentialRevision,
                            cached.MetadataUpdatedAtUnixSeconds);
                    }
                }
            }

            var stored = await LoadSecretAsync(normalizedAccount, cancellationToken).ConfigureAwait(false);
            if (stored is null || string.IsNullOrWhiteSpace(stored.AccessToken))
            {
                throw new AgentProviderException(
                    AgentProviderFailureKind.Authentication,
                    new InvalidOperationException(
                        $"ChatGPT account '{normalizedAccount}' is not signed in. Sign in via Settings, VS Code, or '%auth login chatgpt'."),
                    statusCode: 401,
                    providerCode: "not_signed_in");
            }

            var claims = ChatGptJwtClaims.Parse(stored.AccessToken, stored.IdToken);
            var expiresAt = ResolveExpiry(stored.ExpiresAtUnixSeconds, claims.ExpiresAtUnixSeconds, now);
            var forceRefresh = failedGeneration is not null && !staleRevisionDetected;
            if (!forceRefresh && expiresAt > now.Add(RefreshWindow))
            {
                var fresh = CommitCache(
                    normalizedAccount,
                    stored.AccessToken,
                    claims.AccountId,
                    expiresAt,
                    meta.CredentialRevision,
                    meta.UpdatedAtUnixSeconds);
                return new ChatGptResolvedToken(
                    fresh.AccessToken,
                    fresh.AccountId,
                    fresh.Generation,
                    fresh.CredentialRevision,
                    fresh.MetadataUpdatedAtUnixSeconds);
            }

            if (string.IsNullOrWhiteSpace(stored.RefreshToken))
            {
                await MarkNeedsReauthIfRevisionMatchesAsync(normalizedAccount, meta, cancellationToken)
                    .ConfigureAwait(false);
                throw new AgentProviderException(
                    AgentProviderFailureKind.Authentication,
                    new InvalidOperationException(
                        $"ChatGPT account '{normalizedAccount}' session expired and cannot be refreshed automatically. Please sign in again."),
                    statusCode: 401,
                    providerCode: "token_expired");
            }

            var refreshed = await RefreshTokensAsync(normalizedAccount, stored, meta, cancellationToken)
                .ConfigureAwait(false);
            return refreshed;
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _lifetime.CancelAsync().ConfigureAwait(false);
        LoginFlowState[] flows;
        SemaphoreSlim[] gates;
        lock (_gate)
        {
            flows = _flows.Values.ToArray();
            _flows.Clear();
            gates = _refreshLocks.Values.ToArray();
            _refreshLocks.Clear();
            _tokenCache.Clear();
            _changeListeners.Clear();
        }

        foreach (var flow in flows)
            await flow.StopBackgroundAsync().ConfigureAwait(false);

        foreach (var gate in gates)
            gate.Dispose();

        _lifetime.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private ChatGptLoginStartResult StartPkceFlow(string account)
    {
        var verifier = ChatGptJwtClaims.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = ChatGptJwtClaims.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = ChatGptJwtClaims.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
        var listener = _loopbackFactory.Start(_callbackPort, _callbackPath);
        var now = _time.GetUtcNow();
        var expiresAt = now.Add(PkceTimeout);
        var flowId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var authorizeUrl = BuildAuthorizeUrl(listener.RedirectUri, challenge, state);

        var flow = new LoginFlowState(
            flowId,
            account,
            ChatGptLoginMode.Pkce,
            expiresAt,
            GetLogoutEpoch(account),
            _lifetime.Token,
            expectedState: state,
            codeVerifier: verifier,
            redirectUri: listener.RedirectUri,
            listener: listener);

        lock (_gate)
        {
            PruneCompletedFlowsLocked(now);
            _flows[flowId] = flow;
        }

        flow.StartBackground(ct => RunPkceLoopbackAsync(flow, listener, ct));
        return new ChatGptLoginStartResult(
            flowId,
            account,
            "pkce",
            authorizeUrl,
            VerificationUrl: null,
            UserCode: null,
            expiresAt);
    }

    private async Task<ChatGptLoginStartResult> StartDeviceFlowAsync(string account, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(_issuer, "api/accounts/deviceauth/usercode");
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new ChatGptDeviceCodeRequest(_clientId),
            ChatGptJsonContext.Default.ChatGptDeviceCodeRequest);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ChatGptAuthException(
                "device_auth_unavailable",
                $"OpenAI device authorization could not be started (HTTP {(int)response.StatusCode}).");
        }

        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize(body, ChatGptJsonContext.Default.ChatGptDeviceCodeResponse);
        var userCode = parsed?.UserCode ?? parsed?.LegacyUserCode;
        if (string.IsNullOrWhiteSpace(parsed?.DeviceAuthId) || string.IsNullOrWhiteSpace(userCode))
        {
            throw new ChatGptAuthException(
                "device_auth_invalid_response",
                "OpenAI device authorization returned an incomplete response.");
        }

        var pollSeconds = ParseIntervalSeconds(parsed.Interval);
        var now = _time.GetUtcNow();
        var expiresAt = now.Add(DeviceTimeout);
        var flowId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var verificationUrl = new Uri(_issuer, "codex/device").AbsoluteUri;

        var flow = new LoginFlowState(
            flowId,
            account,
            ChatGptLoginMode.Device,
            expiresAt,
            GetLogoutEpoch(account),
            _lifetime.Token);

        lock (_gate)
        {
            PruneCompletedFlowsLocked(now);
            _flows[flowId] = flow;
        }

        flow.StartBackground(ct => RunDevicePollAsync(flow, parsed.DeviceAuthId, userCode, pollSeconds, ct));
        return new ChatGptLoginStartResult(
            flowId,
            account,
            "device",
            AuthorizeUrl: null,
            VerificationUrl: verificationUrl,
            UserCode: userCode,
            expiresAt);
    }

    private async Task RunPkceLoopbackAsync(
        LoginFlowState flow,
        IChatGptLoopbackListener listener,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(PkceTimeout, _time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var callback = await listener.WaitForCallbackAsync(timeout.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(callback.Error))
            {
                flow.Fail("oauth_denied", "ChatGPT sign-in was denied or cancelled in the browser.");
                await callback.RespondAsync(false, "Sign-in was cancelled. You may close this tab and return to Maieutics.")
                    .ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(callback.Code) ||
                string.IsNullOrWhiteSpace(callback.State) ||
                !flow.TryConsumeState(callback.State))
            {
                flow.Fail("invalid_state", "The OAuth callback state was invalid or already consumed.");
                await callback.RespondAsync(false, "Invalid or expired sign-in state. Please restart sign-in in Maieutics.")
                    .ConfigureAwait(false);
                return;
            }

            var summary = await ExchangeAuthorizationCodeAsync(
                    flow,
                    callback.Code,
                    flow.CodeVerifier ?? throw new InvalidOperationException("Missing PKCE verifier."),
                    flow.RedirectUri ?? listener.RedirectUri,
                    timeout.Token)
                .ConfigureAwait(false);
            if (summary is null)
            {
                flow.Cancel();
                await callback.RespondAsync(false, "Sign-in was cancelled. You may close this tab and return to Maieutics.")
                    .ConfigureAwait(false);
                return;
            }

            flow.Complete(summary);
            NotifyAccountsChanged();
            await callback.RespondAsync(true, "ChatGPT sign-in succeeded. You may close this tab and return to Maieutics.")
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (flow.IsPending)
            {
                if (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    flow.Expire();
                else
                    flow.Cancel();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "ChatGPT PKCE loopback sign-in failed.");
            var code = exception is ChatGptAuthException authEx ? authEx.Code : "oauth_failed";
            flow.Fail(code, exception.Message);
        }
        finally
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunDevicePollAsync(
        LoginFlowState flow,
        string deviceAuthId,
        string userCode,
        int intervalSeconds,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(DeviceTimeout, _time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var pollEndpoint = new Uri(_issuer, "api/accounts/deviceauth/token");
        var redirectUri = new Uri(_issuer, "deviceauth/callback");
        var pollDelay = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 1, 30));

        try
        {
            while (!timeout.Token.IsCancellationRequested)
            {
                await Task.Delay(pollDelay, _time, timeout.Token).ConfigureAwait(false);
                var payload = JsonSerializer.SerializeToUtf8Bytes(
                    new ChatGptDeviceTokenRequest(deviceAuthId, userCode),
                    ChatGptJsonContext.Default.ChatGptDeviceTokenRequest);
                using var request = new HttpRequestMessage(HttpMethod.Post, pollEndpoint);
                request.Content = new ByteArrayContent(payload);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    continue; // Authorization still pending.

                if (!response.IsSuccessStatusCode)
                {
                    flow.Fail("device_auth_failed", $"Device authorization failed (HTTP {(int)response.StatusCode}).");
                    return;
                }

                var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize(body, ChatGptJsonContext.Default.ChatGptDeviceTokenResponse);
                if (string.IsNullOrWhiteSpace(parsed?.AuthorizationCode) ||
                    string.IsNullOrWhiteSpace(parsed.CodeVerifier))
                {
                    flow.Fail("device_auth_invalid_response", "Device authorization returned an incomplete token exchange payload.");
                    return;
                }

                var summary = await ExchangeAuthorizationCodeAsync(
                        flow,
                        parsed.AuthorizationCode,
                        parsed.CodeVerifier,
                        redirectUri,
                        timeout.Token)
                    .ConfigureAwait(false);
                if (summary is null)
                {
                    flow.Cancel();
                    return;
                }

                flow.Complete(summary);
                NotifyAccountsChanged();
                return;
            }

            flow.Expire();
        }
        catch (OperationCanceledException)
        {
            if (flow.IsPending)
            {
                if (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                    flow.Expire();
                else
                    flow.Cancel();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "ChatGPT device-code sign-in failed.");
            var code = exception is ChatGptAuthException authEx ? authEx.Code : "device_auth_failed";
            flow.Fail(code, exception.Message);
        }
    }

    private async Task<ChatGptAccountSummary?> ExchangeAuthorizationCodeAsync(
        LoginFlowState flow,
        string code,
        string codeVerifier,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        var account = flow.Account;
        var tokenEndpoint = new Uri(_issuer, "oauth/token");
        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", _clientId),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("code_verifier", codeVerifier),
            new KeyValuePair<string, string>("redirect_uri", redirectUri.AbsoluteUri)
        ]);
        using var response = await _httpClient.PostAsync(tokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ChatGptAuthException(
                "token_exchange_failed",
                $"OpenAI rejected the authorization code exchange (HTTP {(int)response.StatusCode}).");
        }

        var tokenResponse = JsonSerializer.Deserialize(body, ChatGptJsonContext.Default.ChatGptOAuthTokenResponse);
        if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
        {
            throw new ChatGptAuthException(
                "token_exchange_failed",
                "OpenAI returned no access token for the sign-in flow.");
        }

        // Best-effort ordered model catalog fetch before persisting so zero-config profiles
        // can pick the server's top model without hardcoding a model list.
        var claims = ChatGptJwtClaims.Parse(tokenResponse.AccessToken, tokenResponse.IdToken);
        var discovered = await TryFetchOrderedModelsAsync(
                tokenResponse.AccessToken,
                claims.AccountId,
                cancellationToken)
            .ConfigureAwait(false);

        var gate = GetRefreshGate(account);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        ChatGptAccountRecord record;
        try
        {
            if (cancellationToken.IsCancellationRequested ||
                !flow.IsPending ||
                GetLogoutEpoch(account) != flow.LogoutEpoch)
            {
                return null;
            }

            record = await PersistTokensLockedAsync(
                    account,
                    tokenResponse,
                    previousRefreshToken: null,
                    discoveredModels: discovered,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return ToSummary(record);
    }

    private async Task<ChatGptDiscoveredModel[]?> TryFetchOrderedModelsAsync(
        string accessToken,
        string? accountId,
        CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(10), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var uri = new Uri(
            _backendEndpoint,
            $"models?client_version={Uri.EscapeDataString(ChatGptProtocol.DefaultClientVersion)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        if (!string.IsNullOrWhiteSpace(accountId))
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", accountId);
        request.Headers.TryAddWithoutValidation("originator", ChatGptProtocol.DefaultOriginator);
        request.Headers.TryAddWithoutValidation("User-Agent", ChatGptProtocol.BuildUserAgent());
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _httpClient.SendAsync(request, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning(
                    "Initial ChatGPT model discovery returned HTTP {StatusCode}.",
                    (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            var descriptors = ChatGptModelsParser.ParseDescriptors(body);
            if (descriptors.Count == 0)
            {
                _logger?.LogWarning("Initial ChatGPT model discovery returned no recognized models.");
                return null;
            }

            return ChatGptModelsParser.ToCachedModels(descriptors);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                           !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning(exception, "Initial ChatGPT model discovery after sign-in did not complete.");
            return null;
        }
    }

    private async Task<ChatGptResolvedToken> RefreshTokensAsync(
        string account,
        ChatGptTokenSecret existing,
        ChatGptAccountRecord expectedMetadata,
        CancellationToken cancellationToken)
    {
        var tokenEndpoint = new Uri(_issuer, "oauth/token");
        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("client_id", _clientId),
            new KeyValuePair<string, string>("refresh_token", existing.RefreshToken ?? string.Empty)
        ]);
        using var response = await _httpClient.PostAsync(tokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ChatGptOAuthTokenResponse? errorBody = null;
            try
            {
                errorBody = JsonSerializer.Deserialize(body, ChatGptJsonContext.Default.ChatGptOAuthTokenResponse);
            }
            catch (JsonException)
            {
                // Classify from HTTP status when response body is non-JSON.
            }

            if ((int)response.StatusCode is 400 or 401 or 403)
            {
                var adopted = await HandleRefreshAuthFailureAsync(
                        account,
                        expectedMetadata,
                        (int)response.StatusCode,
                        errorBody?.Error,
                        cancellationToken)
                    .ConfigureAwait(false);
                return adopted;
            }

            throw new AgentProviderException(
                AgentProviderFailureKind.Unavailable,
                new InvalidOperationException(
                    $"ChatGPT token refresh failed temporarily (HTTP {(int)response.StatusCode})."),
                statusCode: (int)response.StatusCode);
        }

        var tokenResponse = JsonSerializer.Deserialize(body, ChatGptJsonContext.Default.ChatGptOAuthTokenResponse);
        if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
        {
            throw new AgentProviderException(
                AgentProviderFailureKind.InvalidResponse,
                new InvalidOperationException("ChatGPT token refresh returned no access token."));
        }

        return await _metadata.ExecuteWithCrossProcessLockAsync(async tx =>
        {
            var currentMeta = ValidateAccountOwnershipForRead(account, tx.TryGet(account));
            if (!MatchesCredentialRevision(currentMeta, expectedMetadata))
            {
                // Another process refreshed or re-signed-in while our refresh was in flight;
                // discard our stale refresh result and adopt the newer credentials instead.
                return await AdoptUpdatedSessionLockedAsync(account, currentMeta, cancellationToken)
                    .ConfigureAwait(false);
            }

            var record = await PersistTokensWithHeldLockAsync(
                    tx,
                    account,
                    tokenResponse,
                    existing.RefreshToken,
                    discoveredModels: null,
                    currentMeta,
                    isRefresh: true,
                    cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                var cached = _tokenCache[account];
                return new ChatGptResolvedToken(
                    cached.AccessToken,
                    cached.AccountId ?? record.AccountId,
                    cached.Generation,
                    cached.CredentialRevision,
                    cached.MetadataUpdatedAtUnixSeconds);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChatGptResolvedToken> HandleRefreshAuthFailureAsync(
        string account,
        ChatGptAccountRecord expectedMetadata,
        int statusCode,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        return await _metadata.ExecuteWithCrossProcessLockAsync(async tx =>
        {
            var currentMeta = ValidateAccountOwnershipForRead(account, tx.TryGet(account));
            if (!MatchesCredentialRevision(currentMeta, expectedMetadata))
            {
                return await AdoptUpdatedSessionLockedAsync(account, currentMeta, cancellationToken)
                    .ConfigureAwait(false);
            }

            tx.Upsert(currentMeta with
            {
                NeedsReauth = true,
                UpdatedAtUnixSeconds = _time.GetUtcNow().ToUnixTimeSeconds()
            });
            lock (_gate)
            {
                _tokenCache.Remove(account);
            }

            var code = errorCode is "refresh_token_reused" or "invalid_grant"
                ? errorCode
                : "token_refresh_failed";
            throw new AgentProviderException(
                AgentProviderFailureKind.Authentication,
                new InvalidOperationException(
                    $"ChatGPT account '{account}' token refresh was rejected; please sign in again."),
                statusCode: statusCode,
                providerCode: code);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChatGptResolvedToken> AdoptUpdatedSessionLockedAsync(
        string account,
        ChatGptAccountRecord currentMeta,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _tokenCache.Remove(account);
        }

        var stored = await LoadSecretAsync(account, cancellationToken).ConfigureAwait(false);
        if (stored is null || string.IsNullOrWhiteSpace(stored.AccessToken))
        {
            throw new AgentProviderException(
                AgentProviderFailureKind.Authentication,
                new InvalidOperationException(
                    $"ChatGPT account '{account}' is not signed in. Sign in via Settings, VS Code, or '%auth login chatgpt'."),
                statusCode: 401,
                providerCode: "not_signed_in");
        }

        var now = _time.GetUtcNow();
        var claims = ChatGptJwtClaims.Parse(stored.AccessToken, stored.IdToken);
        var expiresAt = ResolveExpiry(stored.ExpiresAtUnixSeconds, claims.ExpiresAtUnixSeconds, now);
        if (expiresAt <= now.Add(RefreshWindow))
        {
            throw new AgentProviderException(
                AgentProviderFailureKind.Authentication,
                new InvalidOperationException(
                    $"ChatGPT account '{account}' credentials changed while refreshing and require a new sign-in."),
                statusCode: 401,
                providerCode: "token_expired");
        }

        var fresh = CommitCache(
            account,
            stored.AccessToken,
            claims.AccountId ?? currentMeta.AccountId,
            expiresAt,
            currentMeta.CredentialRevision,
            currentMeta.UpdatedAtUnixSeconds);
        return new ChatGptResolvedToken(
            fresh.AccessToken,
            fresh.AccountId,
            fresh.Generation,
            fresh.CredentialRevision,
            fresh.MetadataUpdatedAtUnixSeconds);
    }

    private Task<ChatGptAccountRecord> PersistTokensLockedAsync(
        string account,
        ChatGptOAuthTokenResponse tokenResponse,
        string? previousRefreshToken,
        ChatGptDiscoveredModel[]? discoveredModels,
        CancellationToken cancellationToken)
    {
        return _metadata.ExecuteWithCrossProcessLockAsync(
            tx => PersistTokensWithHeldLockAsync(
                tx,
                account,
                tokenResponse,
                previousRefreshToken,
                discoveredModels,
                tx.TryGet(account),
                isRefresh: false,
                cancellationToken),
            cancellationToken);
    }

    private async Task<ChatGptAccountRecord> PersistTokensWithHeldLockAsync(
        ChatGptAccountMetadataStore.LockedTransaction tx,
        string account,
        ChatGptOAuthTokenResponse tokenResponse,
        string? previousRefreshToken,
        ChatGptDiscoveredModel[]? discoveredModels,
        ChatGptAccountRecord? existingMeta,
        bool isRefresh,
        CancellationToken cancellationToken)
    {
        if (existingMeta is { StorageBackend: { Length: > 0 } storedBackend } &&
            !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ChatGptAuthException(
                "secret_backend_mismatch",
                $"Cannot update credentials for ChatGPT account '{account}' because its credentials are stored in '{storedBackend}', which is unavailable in this process (active backend: '{_secrets.BackendWireName}'). Sign out from '{storedBackend}' first.");
        }

        var now = _time.GetUtcNow();
        var accessToken = tokenResponse.AccessToken
                          ?? throw new InvalidOperationException("Access token is required.");
        var refreshToken = string.IsNullOrWhiteSpace(tokenResponse.RefreshToken)
            ? previousRefreshToken
            : tokenResponse.RefreshToken;
        var claims = ChatGptJwtClaims.Parse(accessToken, tokenResponse.IdToken);
        var expiresAt = tokenResponse.ExpiresIn is > 0
            ? now.AddSeconds(tokenResponse.ExpiresIn.Value)
            : claims.ExpiresAtUnixSeconds is { } claimExp
                ? DateTimeOffset.FromUnixTimeSeconds(claimExp)
                : now.AddHours(1);

        var secretPayload = new ChatGptTokenSecret(
            accessToken,
            refreshToken,
            tokenResponse.IdToken,
            expiresAt.ToUnixTimeSeconds());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(secretPayload, ChatGptJsonContext.Default.ChatGptTokenSecret);
        try
        {
            // Persist rotated tokens to the OS secret store before updating in-memory state.
            await _secrets.SetAsync(
                    new SecretKey(ChatGptProtocol.SecretNamespace, account),
                    bytes,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        var resolvedAccountId = isRefresh
            ? claims.AccountId ?? existingMeta?.AccountId
            : claims.AccountId;
        var resolvedEmail = isRefresh
            ? claims.Email ?? existingMeta?.Email
            : claims.Email;
        var resolvedPlanType = isRefresh
            ? claims.PlanType ?? existingMeta?.PlanType
            : claims.PlanType;
        var canCarryModels = isRefresh ||
                             IsSameAccountIdentity(existingMeta, resolvedAccountId, resolvedEmail, resolvedPlanType);
        var resolvedModels = discoveredModels is { Length: > 0 }
            ? discoveredModels
            : canCarryModels
                ? existingMeta?.Models
                : null;

        var credentialRevision = Guid.NewGuid().ToString("N");
        var record = new ChatGptAccountRecord(
            Account: account,
            SignedIn: true,
            NeedsReauth: false,
            AccountId: resolvedAccountId,
            Email: resolvedEmail,
            PlanType: resolvedPlanType,
            ExpiresAtUnixSeconds: expiresAt.ToUnixTimeSeconds(),
            UpdatedAtUnixSeconds: now.ToUnixTimeSeconds(),
            Models: resolvedModels,
            StorageBackend: _secrets.BackendWireName,
            CredentialRevision: credentialRevision);
        tx.Upsert(record);
        CommitCache(account, accessToken, record.AccountId, expiresAt, record.CredentialRevision, record.UpdatedAtUnixSeconds);
        return record;
    }

    private static bool IsSameAccountIdentity(
        ChatGptAccountRecord? existing,
        string? newAccountId,
        string? newEmail,
        string? newPlanType)
    {
        if (existing is null) return false;
        if (string.IsNullOrWhiteSpace(existing.AccountId) || string.IsNullOrWhiteSpace(newAccountId))
            return false;
        if (!string.Equals(existing.AccountId, newAccountId, StringComparison.Ordinal))
            return false;
        if (!string.Equals(existing.Email, newEmail, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(existing.PlanType, newPlanType, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private async Task<ChatGptTokenSecret?> LoadSecretAsync(string account, CancellationToken cancellationToken)
    {
        var bytes = await _secrets
            .TryGetAsync(new SecretKey(ChatGptProtocol.SecretNamespace, account), cancellationToken)
            .ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            return JsonSerializer.Deserialize(bytes, ChatGptJsonContext.Default.ChatGptTokenSecret);
        }
        catch (JsonException exception)
        {
            _logger?.LogWarning(exception, "Stored ChatGPT token payload for '{Account}' could not be parsed.", account);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private CachedToken CommitCache(
        string account,
        string accessToken,
        string? accountId,
        DateTimeOffset expiresAt,
        string? credentialRevision,
        long metadataUpdatedAtUnixSeconds)
    {
        lock (_gate)
        {
            var nextGen = _tokenCache.TryGetValue(account, out var previous) ? previous.Generation + 1 : 1;
            var entry = new CachedToken(
                accessToken,
                accountId,
                expiresAt,
                nextGen,
                credentialRevision,
                metadataUpdatedAtUnixSeconds);
            _tokenCache[account] = entry;
            return entry;
        }
    }

    private async Task MarkNeedsReauthIfRevisionMatchesAsync(
        string account,
        ChatGptAccountRecord expectedMetadata,
        CancellationToken cancellationToken)
    {
        await _metadata.ExecuteWithCrossProcessLockAsync(tx =>
        {
            var existing = tx.TryGet(account);
            if (existing is not null && existing.SignedIn && MatchesCredentialRevision(existing, expectedMetadata))
            {
                tx.Upsert(existing with
                {
                    NeedsReauth = true,
                    UpdatedAtUnixSeconds = _time.GetUtcNow().ToUnixTimeSeconds()
                });
            }

            lock (_gate)
            {
                _tokenCache.Remove(account);
            }

            return Task.FromResult(0);
        }, cancellationToken).ConfigureAwait(false);
    }

    private SemaphoreSlim GetRefreshGate(string account)
    {
        lock (_gate)
        {
            if (!_refreshLocks.TryGetValue(account, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _refreshLocks[account] = gate;
            }

            return gate;
        }
    }

    private async Task CancelActiveFlowsForAccountAsync(string account)
    {
        LoginFlowState[] matching;
        lock (_gate)
        {
            matching = _flows.Values
                .Where(flow => string.Equals(flow.Account, account, StringComparison.OrdinalIgnoreCase) && flow.IsActive)
                .ToArray();
        }

        foreach (var flow in matching)
        {
            flow.Cancel();
            await flow.StopBackgroundAsync().ConfigureAwait(false);
        }
    }

    private void PruneCompletedFlowsLocked(DateTimeOffset now)
    {
        var expired = _flows
            .Where(pair => !pair.Value.IsPending && pair.Value.ExpiresAt.AddMinutes(5) < now)
            .Select(static pair => pair.Key)
            .ToArray();
        foreach (var key in expired) _flows.Remove(key);
    }

    private string BuildAuthorizeUrl(Uri redirectUri, string codeChallenge, string state)
    {
        var authorizeBase = new Uri(_issuer, "oauth/authorize");
        var query = string.Join('&',
            $"response_type=code",
            $"client_id={Uri.EscapeDataString(_clientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri.AbsoluteUri)}",
            $"scope={Uri.EscapeDataString(ChatGptProtocol.DefaultScope)}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256",
            "id_token_add_organizations=true",
            "codex_cli_simplified_flow=true",
            $"originator={Uri.EscapeDataString(ChatGptProtocol.DefaultOriginator)}",
            $"state={Uri.EscapeDataString(state)}");
        return $"{authorizeBase.AbsoluteUri}?{query}";
    }

    private void NotifyAccountsChanged()
    {
        Action[] listeners;
        lock (_gate)
        {
            listeners = [.. _changeListeners];
        }

        foreach (var listener in listeners)
        {
            try
            {
                listener();
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "A ChatGPT auth change subscriber threw an exception.");
            }
        }
    }

    private static ChatGptAccountSummary ToSummary(ChatGptAccountRecord record) =>
        new(
            record.Account,
            record.SignedIn,
            record.NeedsReauth,
            record.AccountId,
            record.Email,
            record.PlanType,
            record.ExpiresAtUnixSeconds is { } exp ? DateTimeOffset.FromUnixTimeSeconds(exp) : null,
            DateTimeOffset.FromUnixTimeSeconds(record.UpdatedAtUnixSeconds));

    private void EnsureBackendOwnership(string account, string action) =>
        EnsureBackendOwnership(account, action, _metadata.TryGet(account));

    private void EnsureBackendOwnership(string account, string action, ChatGptAccountRecord? existingMeta)
    {
        if (existingMeta is { StorageBackend: { Length: > 0 } storedBackend } &&
            !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                _tokenCache.Remove(account);
            }

            throw new ChatGptAuthException(
                "secret_backend_mismatch",
                $"Cannot {action} ChatGPT account '{account}' because its credentials are stored in '{storedBackend}', which is unavailable in this process (active backend: '{_secrets.BackendWireName}'). Sign out from '{storedBackend}' first.");
        }
    }

    private ChatGptAccountRecord ValidateAccountOwnershipForRead(string account) =>
        ValidateAccountOwnershipForRead(account, _metadata.TryGet(account));

    private ChatGptAccountRecord ValidateAccountOwnershipForRead(string account, ChatGptAccountRecord? meta)
    {
        if (meta is null || !meta.SignedIn)
        {
            lock (_gate)
            {
                _tokenCache.Remove(account);
            }

            throw new AgentProviderException(
                AgentProviderFailureKind.Authentication,
                new InvalidOperationException(
                    $"ChatGPT account '{account}' is not signed in. Sign in via Settings, VS Code, or '%auth login chatgpt'."),
                statusCode: 401,
                providerCode: "not_signed_in");
        }

        if (meta.StorageBackend is { Length: > 0 } storedBackend &&
            !string.Equals(storedBackend, _secrets.BackendWireName, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                _tokenCache.Remove(account);
            }

            throw new AgentProviderException(
                AgentProviderFailureKind.Authentication,
                new InvalidOperationException(
                    $"ChatGPT account '{account}' credentials are stored in '{storedBackend}', which is unavailable in this process (active backend: '{_secrets.BackendWireName}')."),
                statusCode: 401,
                providerCode: "secret_backend_mismatch");
        }

        return meta;
    }

    private static bool MatchesCredentialRevision(ChatGptAccountRecord current, ChatGptAccountRecord expected) =>
        MatchesCredentialRevision(current, expected.CredentialRevision, expected.UpdatedAtUnixSeconds);

    private static bool MatchesCredentialRevision(
        ChatGptAccountRecord current,
        string? expectedCredentialRevision,
        long? expectedUpdatedAtUnixSeconds)
    {
        if (current.CredentialRevision is not null || expectedCredentialRevision is not null)
            return string.Equals(current.CredentialRevision, expectedCredentialRevision, StringComparison.Ordinal);

        return expectedUpdatedAtUnixSeconds is null ||
               current.UpdatedAtUnixSeconds == expectedUpdatedAtUnixSeconds.Value;
    }

    private static bool HasMatchingMetadata(CachedToken cached, ChatGptAccountRecord metadata)
    {
        if (metadata.CredentialRevision is not null || cached.CredentialRevision is not null)
            return string.Equals(cached.CredentialRevision, metadata.CredentialRevision, StringComparison.Ordinal);

        return cached.MetadataUpdatedAtUnixSeconds == metadata.UpdatedAtUnixSeconds;
    }

    private long GetLogoutEpoch(string account)
    {
        lock (_gate)
        {
            return _logoutEpochs.GetValueOrDefault(account);
        }
    }

    private void IncrementLogoutEpoch(string account)
    {
        lock (_gate)
        {
            _logoutEpochs[account] = _logoutEpochs.GetValueOrDefault(account) + 1;
        }
    }

    internal static string NormalizeAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return ChatGptProtocol.DefaultAccount;
        var trimmed = account.Trim();
        SecretKey.ValidateSegment(trimmed, nameof(account));
        return trimmed.ToLowerInvariant();
    }

    private static DateTimeOffset ResolveExpiry(long? storedUnix, long? claimUnix, DateTimeOffset now)
    {
        if (storedUnix is { } stored) return DateTimeOffset.FromUnixTimeSeconds(stored);
        if (claimUnix is { } claim) return DateTimeOffset.FromUnixTimeSeconds(claim);
        return now;
    }

    private static int ParseIntervalSeconds(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number) && number > 0)
            return number;
        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out var parsed) && parsed > 0)
            return parsed;
        return 5;
    }

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + '/');

    private sealed record CachedToken(
        string AccessToken,
        string? AccountId,
        DateTimeOffset ExpiresAt,
        long Generation,
        string? CredentialRevision,
        long MetadataUpdatedAtUnixSeconds);

    private sealed class ChangeSubscription(ChatGptAuthService owner, Action callback) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._gate)
            {
                owner._changeListeners.Remove(callback);
            }
        }
    }

    private sealed class LoginFlowState
    {
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _cts;
        private readonly IChatGptLoopbackListener? _listener;
        private readonly byte[]? _expectedStateBytes;
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _stateConsumed;
        private string _status = "pending";
        private string? _errorCode;
        private string? _errorDetail;
        private ChatGptAccountSummary? _summary;
        private Task _background = Task.CompletedTask;
        private Task _manualCompletion = Task.CompletedTask;
        private int _ctsDisposed;

        internal LoginFlowState(
            string flowId,
            string account,
            ChatGptLoginMode mode,
            DateTimeOffset expiresAt,
            long logoutEpoch,
            CancellationToken ownerToken,
            string? expectedState = null,
            string? codeVerifier = null,
            Uri? redirectUri = null,
            IChatGptLoopbackListener? listener = null)
        {
            FlowId = flowId;
            Account = account;
            Mode = mode;
            ExpiresAt = expiresAt;
            LogoutEpoch = logoutEpoch;
            ExpectedState = expectedState;
            _expectedStateBytes = expectedState is null ? null : Encoding.UTF8.GetBytes(expectedState);
            CodeVerifier = codeVerifier;
            RedirectUri = redirectUri;
            _listener = listener;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
        }

        internal string FlowId { get; }
        internal string Account { get; }
        internal ChatGptLoginMode Mode { get; }
        internal DateTimeOffset ExpiresAt { get; }
        internal long LogoutEpoch { get; }
        internal string? ExpectedState { get; }
        internal string? CodeVerifier { get; }
        internal Uri? RedirectUri { get; }
        internal CancellationToken Token => _cts.Token;

        internal bool IsPending
        {
            get
            {
                lock (_lock) return _status == "pending";
            }
        }

        internal bool IsActive
        {
            get
            {
                lock (_lock)
                    return _status == "pending" || !_background.IsCompleted || !_manualCompletion.IsCompleted;
            }
        }

        internal void StartBackground(Func<CancellationToken, Task> work)
        {
            _background = Task.Run(() => work(_cts.Token));
        }

        internal void TrackManualCompletion(Task task)
        {
            lock (_lock)
            {
                _manualCompletion = task;
            }
        }

        internal Task WaitForSettledAsync(CancellationToken cancellationToken) =>
            _settled.Task.WaitAsync(cancellationToken);

        internal bool TryConsumeState(string candidate)
        {
            if (_expectedStateBytes is null) return false;
            var candidateBytes = Encoding.UTF8.GetBytes(candidate);
            lock (_lock)
            {
                if (_status != "pending" || _stateConsumed) return false;
                if (!CryptographicOperations.FixedTimeEquals(_expectedStateBytes, candidateBytes))
                    return false;
                _stateConsumed = true;
                return true;
            }
        }

        internal void Complete(ChatGptAccountSummary summary)
        {
            lock (_lock)
            {
                if (_status != "pending") return;
                _status = "completed";
                _summary = summary;
            }

            _settled.TrySetResult();
        }

        internal void Fail(string code, string detail)
        {
            lock (_lock)
            {
                if (_status != "pending") return;
                _status = "failed";
                _errorCode = code;
                _errorDetail = detail;
            }

            _settled.TrySetResult();
        }

        internal void Expire()
        {
            lock (_lock)
            {
                if (_status != "pending") return;
                _status = "expired";
                _errorCode = "oauth_expired";
                _errorDetail = "The sign-in flow expired before completing.";
            }

            _settled.TrySetResult();
        }

        internal void Cancel()
        {
            lock (_lock)
            {
                if (_status == "pending")
                {
                    _status = "cancelled";
                    _errorCode = "oauth_cancelled";
                    _errorDetail = "The sign-in flow was cancelled.";
                }
            }

            _settled.TrySetResult();
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }
        }

        internal async Task StopLoopbackOnlyAsync()
        {
            if (_listener is not null)
                await _listener.DisposeAsync().ConfigureAwait(false);
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            try
            {
                await _background.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected cancellation.
            }
        }

        internal async Task StopBackgroundAsync()
        {
            await StopLoopbackOnlyAsync().ConfigureAwait(false);
            Task manual;
            lock (_lock)
            {
                manual = _manualCompletion;
            }

            try
            {
                await manual.ConfigureAwait(false);
            }
            catch
            {
                // Observed by caller of CompleteManualCallbackAsync.
            }

            if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
                _cts.Dispose();
        }

        internal ChatGptLoginFlowStatus ToStatus(ChatGptAuthService owner)
        {
            lock (_lock)
            {
                return new ChatGptLoginFlowStatus(
                    FlowId,
                    Account,
                    Mode == ChatGptLoginMode.Pkce ? "pkce" : "device",
                    _status,
                    _errorCode,
                    _errorDetail,
                    _summary ?? (_status == "completed" ? owner.GetAccount(Account) : null),
                    ExpiresAt);
            }
        }
    }
}
