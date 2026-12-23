using System.Collections.Immutable;
using System.Text;
using Maieutics.Control;
using Maieutics.Execution;
using static Maieutics.Plugins.PluginHostManager;

namespace Maieutics.Plugins;

internal sealed class PluginResourceProvider : IResourceCatalogProvider, IResourceRegistryClient
{
    private const int MaximumBytes = 512 * 1024;
    private readonly Func<PluginHostManager> _manager;
    private Func<ResourceRegistry>? _registry;

    internal PluginResourceProvider(PluginHostAccess hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        _manager = () => hosts.Current
            ?? throw new InvalidOperationException("The plugin host is not available.");
    }

    internal PluginResourceProvider(
        Func<PluginHostManager> manager,
        Func<ResourceRegistry> registry)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    void IResourceRegistryClient.BindRegistry(ResourceRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = () => registry;
    }

    private ResourceRegistry Registry => _registry?.Invoke()
        ?? throw new InvalidOperationException("The resource registry has not bound this provider.");

    public string Id => "plugins";
    public ResourceProviderClass Class => ResourceProviderClass.Custom;
    private IReadOnlyList<Provider> Active => _manager().Providers(ReplExtensionPointName.ResourceProvider);
    public IReadOnlyList<ResourceClaim> Claims => Active.Select(item => new ResourceClaim(item.Name)).ToArray();

    public async ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(CancellationToken cancellationToken)
    {
        var entries = ImmutableArray.CreateBuilder<ResourceCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var provider in Active)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested || entries.Count >= 256) break;
            try
            {
                var reply = await _manager().InvokeProviderAsync(provider,
                    new("list", provider.Name), budget.Token).ConfigureAwait(false);
                if (reply is not { } result || !result.TryGetProperty("resources", out var items) ||
                    items.ValueKind != System.Text.Json.JsonValueKind.Array || items.GetArrayLength() > 64) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (entries.Count >= 256) break;
                    if (ProviderField(item, "uri", 4096) is not { } uri ||
                        !ResourceRegistry.TryParseUri(uri, out var address) || address.Scheme != provider.Name ||
                        Registry.Resolve(address) != this || !seen.Add(uri)) continue;
                    entries.Add(new(provider.Owner.Registration.PluginId, uri, ProviderField(item, "name", 256),
                        null, ProviderField(item, "mimeType", 128), "resource", null));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
            {
                break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return entries.ToImmutable();
    }

    public async ValueTask<ResourceReadResult> ReadAsync(string uri, ResourceReadRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (uri.Length > 4096 || !ResourceRegistry.TryParseUri(uri, out var parsed) ||
            Registry.Resolve(parsed) != this || Active.FirstOrDefault(item => item.Name == parsed.Scheme) is not { } provider)
            throw new ResourceException("resource_not_found", "The plugin resource is unavailable.");
        var limit = Math.Min(request.MaxBytes, MaximumBytes);
        var reply = await _manager().InvokeProviderAsync(provider, new("read", provider.Name, uri, MaxBytes: limit),
            cancellationToken).ConfigureAwait(false);
        if (reply is not { } result || Registry.Resolve(parsed) != this)
            throw new ResourceException("resource_provider_failed", "The plugin could not read this resource.");
        void CheckLimit(int length)
        {
            if (length > limit)
                throw new ResourceException("resource_too_large", "The plugin resource exceeds the byte limit.");
        }
        byte[] data;
        if (ProviderField(result, "text", MaximumBytes) is { } text && !result.TryGetProperty("base64", out _))
        {
            CheckLimit(Encoding.UTF8.GetByteCount(text));
            data = Encoding.UTF8.GetBytes(text);
        }
        else if (ProviderField(result, "base64", MaximumBytes * 2) is { } encoded && !result.TryGetProperty("text", out _))
        {
            if (!System.Buffers.Text.Base64.IsValid(encoded, out var length))
                throw new ResourceException("resource_provider_failed", "Invalid plugin resource encoding.");
            CheckLimit(length);
            data = Convert.FromBase64String(encoded);
        }
        else throw new ResourceException("resource_provider_failed", "Invalid plugin resource body.");
        var mime = ProviderField(result, "mimeType", 128);
        if (mime is not null && !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out _))
            throw new ResourceException("resource_provider_failed", "Invalid plugin resource media type.");
        return new ResourceReadResult(new MemoryStream(data, writable: false), mime);
    }
}
