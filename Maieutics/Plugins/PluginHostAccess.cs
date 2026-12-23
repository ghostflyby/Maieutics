namespace Maieutics.Plugins;

/// <summary>Holds the plugin host manager once constructed, so consumers built earlier
/// can read it without a service-provider lookup.</summary>
internal sealed class PluginHostAccess
{
    private PluginHostManager? _host;

    internal PluginHostManager? Current => Volatile.Read(ref _host);

    internal void Bind(PluginHostManager host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (Interlocked.CompareExchange(ref _host, host, null) is { } existing &&
            !ReferenceEquals(existing, host))
            throw new InvalidOperationException("The plugin host is already bound.");
    }
}
