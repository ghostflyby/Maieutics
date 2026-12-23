using System.Text.Json;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Plugins;

/// <summary>Exposes plugin session-title providers from <see cref="PluginHostManager" />.</summary>
internal sealed class PluginSessionTitleSource(PluginHostManager pluginHosts) : ISessionTitleSource
{
    public Task<SessionTitleCallResult> GetSessionTitleAsync(
        SessionTitleContext context,
        string providerId,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken) =>
        pluginHosts.GetSessionTitleAsync(context, providerId, optionsAccessor, cancellationToken);
}
