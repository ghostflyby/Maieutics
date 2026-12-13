using Maieutics.Control;

namespace Maieutics.Plugins.Contributions;

internal sealed class ToolContributionDelivery(Func<PluginToolCoordinator?> coordinator) : IContributionDelivery
{
    public string KindName => ReplExtensionPointName.Tool;
    public string ExtensionPointName => KindName;
    public ContributionDeliveryShape Shape => ContributionDeliveryShape.RegistryWide;

    public bool HoldsFace(string pluginId) => false;

    public void PublishFrame(ContributionFrameInput frame, bool guardDisposed) =>
        coordinator()?.OnRegistryFrame(frame.Registrations, frame.ForcedPlugins);

    public Task ReconcileAsync(string pluginId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Tool reconciliation requires the full registry.");
}
