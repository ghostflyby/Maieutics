using Maieutics.Commands;

namespace Maieutics;

/// <summary>Holds the live agent session registry once the composition root has
/// constructed it, so consumers below it in the construction graph can resolve it
/// without a service-provider lookup.</summary>
internal sealed class RuntimeSessionAccess
{
    private MaieuticsAgentSessionManager? _sessions;

    internal MaieuticsAgentSessionManager? Current => Volatile.Read(ref _sessions);

    internal void Bind(MaieuticsAgentSessionManager sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (Interlocked.CompareExchange(ref _sessions, sessions, null) is { } existing &&
            !ReferenceEquals(existing, sessions))
            throw new InvalidOperationException("The session registry is already bound.");
    }
}
