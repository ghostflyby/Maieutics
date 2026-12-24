using Microsoft.Extensions.Hosting;

namespace Maieutics.Configuration;

/// <summary>Starts <see cref="MaieuticsConfigurationReloader" /> during host startup.</summary>
internal sealed class MaieuticsConfigurationReloaderHostedService(
    MaieuticsConfigurationReloader reloader) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        reloader.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
