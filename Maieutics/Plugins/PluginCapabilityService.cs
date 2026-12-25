using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

/// <summary>
///     Consumes incoming plugin <c>capability.invoke</c> envelopes queued by
///     <see cref="PluginHostManager" /> and dispatches them against the kernel's higher-level
///     capability services without introducing upward dependencies into the plugin host.
/// </summary>
internal sealed class PluginCapabilityService : IHostedService, IAsyncDisposable
{
    private readonly PluginHostManager _pluginHosts;
    private readonly PluginCapabilityDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private Task? _pump;
    private Task? _stop;

    public PluginCapabilityService(
        PluginHostManager pluginHosts,
        PluginWorkspaceCapabilities workspace,
        PluginModelCapabilities modelCapabilities,
        PluginSessionCapabilities sessionCapabilities,
        PluginMemoryCapabilities memoryCapabilities,
        IPluginToolExecutor toolExecutor,
        IPluginUiFramePublisher uiPublisher,
        TimeProvider timeProvider,
        ILogger<PluginCapabilityService> logger)
        : this(
            pluginHosts,
            new PluginCapabilityDispatcher(
                pluginHosts,
                logger,
                workspace,
                modelCapabilities,
                sessionCapabilities,
                memoryCapabilities,
                toolExecutor.InvokeCapabilityToolAsync,
                uiPublisher.PublishAsync),
            timeProvider)
    {
    }

    internal PluginCapabilityService(
        PluginHostManager pluginHosts,
        PluginCapabilityDispatcher dispatcher,
        TimeProvider timeProvider)
    {
        _pluginHosts = pluginHosts;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _pump ??= Task.Run(PumpAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var stop = EnsureStop();
        try
        {
            await stop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await stop.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await EnsureStop().ConfigureAwait(false);
    }

    private Task EnsureStop()
    {
        lock (_gate)
        {
            return _stop ??= StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        Task? pump;
        lock (_gate) pump = _pump;
        if (pump is not null) await pump.ConfigureAwait(false);
        using var shutdownBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30), _timeProvider);
        await _dispatcher.DrainAsync(shutdownBudget.Token).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var invocation in _pluginHosts.CapabilityInvocations.ReadAllAsync(_lifetime.Token)
                               .ConfigureAwait(false))
            {
                _dispatcher.Dispatch(invocation.Socket, invocation.Envelope, invocation.Generation, invocation.Owner);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }
}
