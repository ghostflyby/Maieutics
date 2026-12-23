using Maieutics.Configuration;

namespace Maieutics;

/// <summary>Holds the active runtime configuration once constructed, so consumers built
/// from its tool graph can read it without a service-provider lookup.</summary>
internal sealed class RuntimeConfigurationAccess
{
    private IMaieuticsRuntimeConfiguration? _configuration;

    internal IMaieuticsRuntimeConfiguration? Current => Volatile.Read(ref _configuration);

    internal void Bind(IMaieuticsRuntimeConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Interlocked.CompareExchange(ref _configuration, configuration, null) is { } existing &&
            !ReferenceEquals(existing, configuration))
            throw new InvalidOperationException("The runtime configuration is already bound.");
    }
}
