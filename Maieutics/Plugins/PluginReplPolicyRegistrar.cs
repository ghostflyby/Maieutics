using Maieutics.DenoRepl;
using Maieutics.Permissions;

namespace Maieutics.Plugins;

/// <summary>Registers session REPL policies with the active <see cref="PluginHostManager" />.</summary>
internal sealed class PluginReplPolicyRegistrar(PluginHostManager pluginHosts) : IReplPolicyRegistrar
{
    public void RegisterReplPolicy(string sessionId, EffectivePolicy policy) =>
        pluginHosts.RegisterReplPolicy(sessionId, policy);

    public void UnregisterReplPolicy(string sessionId) =>
        pluginHosts.UnregisterReplPolicy(sessionId);
}
