using System.Text.Json;

namespace Maieutics.Plugins.Contributions;

internal sealed partial class ContributionCoordinator
{
    internal IEnumerable<Export> ExportsFor(string point, string? alternate = null) =>
        _active.Values.Where(item => item.Registration.ExtensionPoint == point ||
            item.Registration.ExtensionPoint == alternate)
            .OrderBy(item => item.Registration.PluginId, StringComparer.Ordinal)
            .ThenBy(item => item.Registration.ExportName, StringComparer.Ordinal)
            .ThenBy(item => item.Registration.ExtensionPoint, StringComparer.Ordinal);

    internal sealed class Invocations(
        ContributionCoordinator coordinator,
        Lock gate,
        Func<string, bool> active,
        Func<Task> connected,
        Func<string, string, string, JsonElement?, CancellationToken, TimeSpan?, string?, Task<ExtensionCallOutcome>> invoke)
    {
        internal bool IsCurrent(Export export)
        {
            lock (gate) return active(export.Descriptor.Id) && coordinator.IsCurrent(export);
        }

        internal bool IsCurrent(PluginDescriptor descriptor)
        {
            lock (gate)
                return active(descriptor.Id) &&
                    coordinator.ActiveDescriptors.Any(item => ReferenceEquals(item, descriptor));
        }

        internal async Task<ExtensionCallOutcome?> InvokeDeclaredAsync(
            PluginDescriptor descriptor, PluginRegistration registration, JsonElement request,
            CancellationToken budget, TimeSpan timeout)
        {
            // A manifest declaration can run before a cold worker publishes its first registry.
            await connected().WaitAsync(budget).ConfigureAwait(false);
            if (!IsCurrent(descriptor)) return null;
            var outcome = await invoke(descriptor.Id, registration.ExportName, registration.ExtensionPoint,
                request, budget, timeout, null).ConfigureAwait(false);
            return IsCurrent(descriptor) ? outcome : null;
        }

        internal async Task<ExtensionCallOutcome?> InvokeExportAsync(
            Export export, JsonElement request, CancellationToken budget, string? callId = null)
        {
            if (!IsCurrent(export)) return null;
            var registration = export.Registration;
            var outcome = await invoke(registration.PluginId, registration.ExportName, registration.ExtensionPoint,
                request, budget, null, callId).ConfigureAwait(false);
            return IsCurrent(export) ? outcome : null;
        }
    }
}
