using Microsoft.Extensions.Hosting;

namespace Maieutics.Plugins;

/// <summary>Bridges <see cref="PluginHostManager" /> lifecycle into the ASP.NET Core host.</summary>
internal sealed class PluginHostHostedService(PluginHostManager pluginHosts) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        pluginHosts.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        pluginHosts.StopAsync(cancellationToken);
}
