using Maieutics.Frontend;
using Microsoft.Extensions.AI;

namespace Maieutics.Configuration;

/// <summary>
///     The consumer-owned seam behind the IDE capability gate (ADR 0042 decision 9):
///     whether any frontend has announced IDE capability on a live events socket. A null
///     gate in the run profile provider means the IDE tool family never joins a run profile.
/// </summary>
internal interface IIdeFrontendGate
{
    /// <summary>Gets whether at least one connected events socket announced IDE
    /// capability (process-wide). Profile-level: the family joins a run only when true.</summary>
    bool HasIdeFrontend { get; }

    /// <summary>Gets whether the addressed session has a live socket that announced
    /// IDE capability. Invocation-level: a tool call whose session lost its announcing
    /// socket fails typed instead of waiting out the request timeout.</summary>
    bool IsIdeFrontendConnected(string sessionId);
}

/// <summary>
///     The composition-root carrier for the IDE tool family (ADR 0042 decision 9): the
///     tools as plain <see cref="AIFunction" />s plus the gate that decides whether a run's
///     profile includes them.
/// </summary>
internal sealed class IdeToolFamily
{
    public IdeToolFamily(IdeFunctions ideFunctions, IdeDebugTools ideDebugTools, IIdeFrontendGate gate)
        : this([.. ideFunctions.Functions, .. ideDebugTools.Functions], gate)
    {
    }

    internal IdeToolFamily(IReadOnlyList<AIFunction> tools, IIdeFrontendGate gate)
    {
        Tools = tools;
        Gate = gate;
    }

    public IReadOnlyList<AIFunction> Tools { get; }

    public IIdeFrontendGate Gate { get; }
}
