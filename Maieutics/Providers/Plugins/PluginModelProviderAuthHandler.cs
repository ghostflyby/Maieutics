using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Control;
using Maieutics.Plugins;

namespace Maieutics.Providers.Plugins;

/// <summary>The request a declarative provider's <c>ModelProviderAuth</c> export receives.</summary>
internal sealed record PluginModelProviderAuthRequest(string ProviderId, string PluginId);

/// <summary>The bounded token descriptor the auth export returns.</summary>
internal sealed record PluginModelProviderAuthResult(
    string? Token,
    string? Header = null,
    string? Scheme = null,
    long? ExpiresAt = null);

/// <summary>
///     Applies a declarative provider's authentication to each request. Static strategies read
///     one environment variable once; the dynamic strategy asks the plugin's approved
///     <c>ModelProviderAuth</c> export and caches the token until shortly before its expiry.
/// </summary>
internal sealed class PluginModelProviderAuthHandler : DelegatingHandler
{
    private readonly PluginCredentialCache _credentials = new(TimeProvider.System);

    private readonly PluginModelProviderAuth _auth;
    private readonly string _headerName;
    private readonly string _pluginId;
    private readonly string _providerId;
    private readonly string? _scheme;
    private readonly PluginHostManager _hosts;
    private readonly string? _staticValue;

    internal PluginModelProviderAuthHandler(
        PluginModelProviderDefinition definition,
        PluginHostManager hosts,
        string? configuredValue)
        : base(new ProviderHttp.PooledTransport())
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(hosts);
        _auth = definition.Auth;
        _pluginId = definition.PluginId;
        _providerId = definition.Id;
        _hosts = hosts;
        _headerName = _auth.Header ?? _auth.Kind switch
        {
            PluginModelProviderAuthKind.ApiKey => "api-key",
            _ => "Authorization"
        };
        _scheme = _auth.Scheme ?? (_auth.Kind is PluginModelProviderAuthKind.Bearer or
            PluginModelProviderAuthKind.ResolveAuth
            ? "Bearer"
            : null);
        if (_auth.Kind is PluginModelProviderAuthKind.Bearer or PluginModelProviderAuthKind.Header or
            PluginModelProviderAuthKind.ApiKey)
        {
            var value = configuredValue;
            if (string.IsNullOrWhiteSpace(value) && _auth.Env is { Length: > 0 } env)
                value = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException(
                    $"The plugin model provider '{definition.Id}' has no credential for its {_auth.Kind} authentication.");
            _staticValue = value;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_auth.Kind == PluginModelProviderAuthKind.None)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        PluginModelProviderAuthResult resolved;
        if (_auth.Kind == PluginModelProviderAuthKind.ResolveAuth)
        {
            resolved = await _credentials.GetAsync(ResolveAsync, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            resolved = new PluginModelProviderAuthResult(_staticValue, _auth.Header, _auth.Scheme);
        }

        if (resolved.Token is not { Length: > 0 } value)
            throw new InvalidOperationException(
                $"The plugin model provider '{_providerId}' has no credential for its {_auth.Kind} authentication.");
        var headerName = resolved.Header ?? _headerName;
        var scheme = resolved.Scheme ?? _scheme;
        request.Headers.Authorization = null;
        request.Headers.Remove(headerName);
        request.Headers.TryAddWithoutValidation(
            headerName,
            scheme is { Length: > 0 } ? $"{scheme} {value}" : value);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginModelProviderAuthResult> ResolveAsync(CancellationToken cancellationToken)
    {
        var request = JsonSerializer.SerializeToElement(
            new PluginModelProviderAuthRequest(_providerId, _pluginId),
            PluginProviderJsonContext.Default.PluginModelProviderAuthRequest);
        var outcome = await _hosts.InvokeExtensionPointAsync(
                _pluginId,
                _auth.Export ?? throw new InvalidOperationException(
                    "The resolve-auth declaration has no export name."),
                ReplExtensionPointName.ModelProviderAuth,
                request,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome.IsError || outcome.Value is not { } payload)
            throw new InvalidOperationException(
                $"The plugin model provider '{_providerId}' could not resolve its credentials.");

        var result = payload.Deserialize(PluginProviderJsonContext.Default.PluginModelProviderAuthResult);
        if (result?.Token is not { Length: > 0 })
            throw new InvalidOperationException(
                $"The plugin model provider '{_providerId}' returned no token.");
        return result;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _credentials.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class PluginCredentialCache(TimeProvider time) : IDisposable
{
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private PluginModelProviderAuthResult? _cached;
    private DateTimeOffset _expiresAt;

    internal async Task<PluginModelProviderAuthResult> GetAsync(
        Func<CancellationToken, Task<PluginModelProviderAuthResult>> resolve, CancellationToken cancellationToken)
    {
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is { } cached && _expiresAt > time.GetUtcNow().AddMinutes(1)) return cached;
            var result = await resolve(cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var expiry = result.ExpiresAt is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : now.AddMinutes(5);
            if (expiry <= now) throw new InvalidOperationException("The provider returned an expired credential.");
            _expiresAt = expiry;
            _cached = result;
            return result;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void Dispose() => _refresh.Dispose();
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(PluginModelProviderAuthRequest))]
[JsonSerializable(typeof(PluginModelProviderAuthResult))]
[JsonSerializable(typeof(PluginChatStreamRequest))]
[JsonSerializable(typeof(PluginChatStreamResponse))]
internal sealed partial class PluginProviderJsonContext : JsonSerializerContext;
