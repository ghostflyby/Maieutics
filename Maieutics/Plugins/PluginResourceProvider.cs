using System.Collections.Immutable;
using System.Text;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Execution;
using static Maieutics.Plugins.PluginHostManager;

namespace Maieutics.Plugins;

internal sealed class PluginResourceProvider(PluginHostManager manager) : IResourceCatalogProvider
{
    private const int MaximumBytes = 512 * 1024;

    public string Id => "plugins";
    public ResourceProviderClass Class => ResourceProviderClass.Custom;
    public bool FilterCatalogByOwnership => true;
    public IReadOnlyList<ResourceClaim> Claims =>
        manager.AllActiveResourceSchemes()
            .Select(static scheme => new ResourceClaim(scheme)).ToArray();

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(CancellationToken cancellationToken) =>
        ListAsync(cancellationToken, sessionId: null);

    public async ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(
        CancellationToken cancellationToken,
        AgentSessionId? sessionId)
    {
        var workspaceRoot = manager.ResolveSessionWorkspaceRoot(sessionId);
        var entries = ImmutableArray.CreateBuilder<ResourceCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var provider in await manager.ForWorkspace(workspaceRoot)
                     .ProvidersAsync(ReplExtensionPointName.ResourceProvider, budget.Token)
                     .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested || entries.Count >= 256) break;
            try
            {
                var reply = await manager.InvokeProviderAsync(provider,
                    new("list", provider.Name, SessionId: sessionId?.Value.ToString("N")),
                    budget.Token, workspaceRoot).ConfigureAwait(false);
                if (reply is not { } result || !result.TryGetProperty("resources", out var items) ||
                    items.ValueKind != System.Text.Json.JsonValueKind.Array || items.GetArrayLength() > 64) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (entries.Count >= 256) break;
                    if (ProviderField(item, "uri", 4096) is not { } uri ||
                        !ResourceRegistry.TryParseUri(uri, out var address) || address.Scheme != provider.Name ||
                        !seen.Add(uri)) continue;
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
        var workspaceRoot = manager.ResolveSessionWorkspaceRoot(request.SessionId);
        if (uri.Length > 4096 || !ResourceRegistry.TryParseUri(uri, out var parsed) ||
            (await manager.ForWorkspace(workspaceRoot)
                .ProvidersAsync(ReplExtensionPointName.ResourceProvider, cancellationToken)
                .ConfigureAwait(false))
                .FirstOrDefault(item => item.Name == parsed.Scheme) is not { } provider)
            throw new ResourceException("resource_not_found", "The plugin resource is unavailable.");
        var limit = Math.Min(request.MaxBytes, MaximumBytes);
        var reply = await manager.InvokeProviderAsync(provider,
            new("read", provider.Name, uri, request.SessionId?.Value.ToString("N"), MaxBytes: limit),
            cancellationToken, workspaceRoot).ConfigureAwait(false);
        if (reply is not { } result)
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
