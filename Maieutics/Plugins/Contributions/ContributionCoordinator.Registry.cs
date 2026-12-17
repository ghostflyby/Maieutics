using Maieutics.Control;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins.Contributions;

internal sealed partial class ContributionCoordinator
{
    private readonly List<PluginRegistration> _hostRegistrations = [];
    internal IReadOnlyList<PluginRegistration> Registrations { get; private set; } = [];

    private readonly Dictionary<string, IReadOnlyList<PluginExtensionEntry>> _descriptorExtensions =
        new(StringComparer.Ordinal);

    /// <summary>Per-(kind, plugin) recorded declaration interpretations (the kind
    /// contract's <c>ParseDeclared</c> products, re-derived from the loaded descriptor):
    /// a non-empty result is the kind's declarative registration face, refreshed with
    /// the descriptor at start and reload. Pure kernel-side data — the host process
    /// never sees it.</summary>
    private readonly Dictionary<(string KindName, string PluginId), ContributionDeclarationResult> _recordedDeclarations =
        new(FlightKeyComparer.Ordinal);

    internal void ReconcileDescriptorsLock(IEnumerable<PluginDescriptor> approved, Func<string, bool> isActive)
    {
        _descriptorExtensions.Clear();
        _recordedDeclarations.Clear();
        var owners = approved.ToArray();
        foreach (var descriptor in owners) RecordDescriptorDeclarationsLock(descriptor);
        var approvedIds = owners.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        _hostRegistrations.RemoveAll(item => !approvedIds.Contains(item.PluginId));
        RebuildRegistryLock(owners.Where(item => isActive(item.Id)));
    }

    private void RebuildRegistryLock(IEnumerable<PluginDescriptor> active,
        IReadOnlyDictionary<string, int>? epochs = null)
    {
        Registrations = [.. _hostRegistrations, .. DeclarativeRegistrationsLock()];
        PublishExports(_hostRegistrations, active, epochs);
    }

    internal ContributionFrameInput? RefreshEnablementLock(IEnumerable<PluginDescriptor> active)
    {
        var before = ActiveDescriptors.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        PublishExports(_hostRegistrations, active);
        var after = ActiveDescriptors.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var changed = before.Except(after).Concat(after.Except(before)).ToArray();
        return changed.Length == 0 ? null : new ContributionFrameInput(
            Registrations, changed.Where(after.Contains).ToHashSet(StringComparer.Ordinal), changed);
    }

    internal ContributionFrameInput ApplyRegistryLock(ExtensionRegistryPayload payload,
        IEnumerable<PluginDescriptor> active, Func<string, bool> isBlocked)
    {
        var previous = _hostRegistrations.ToArray();
        _hostRegistrations.Clear();
        foreach (var plugin in payload.Plugins)
        {
            // The approval gate must hold here too (ADR 0037): a host payload can
            // still carry a worker the kernel just revoked or stopped — routing its
            // hooks would fail every dispatch with plugin_pending_approval until the
            // host's post-stop registry frame lands.
            if (isBlocked(plugin.PluginId)) continue;
            foreach (var extensionPoint in plugin.ExtensionPoints)
            {
                // The kernel dispatches only catalogued names; unknown names are
                // registered inertly, and the warning makes the mismatch visible
                // instead of leaving a plugin wondering why nothing invokes it.
                // Known names canonicalize so any accepted spelling records the
                // constant every consumer compares against.
                var canonical = ReplExtensionPointName.Canonicalize(extensionPoint);
                if (canonical is null)
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' export '{ExportName}' registered unknown extension point '{Name}'; " +
                        "this kernel version never dispatches it.",
                        plugin.PluginId,
                        plugin.ExportName,
                        extensionPoint);
                    continue;
                }

                _hostRegistrations.Add(new PluginRegistration(plugin.PluginId, plugin.ExportName, canonical));
            }
        }

        RebuildRegistryLock(active, payload.ReloadEpochs);
        var forced = DrainReloadForces(payload.ReloadEpochs).ToHashSet(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var delivery in _deliveries)
        {
            if (delivery.Shape != ContributionDeliveryShape.PerPlugin) continue;
            targets.UnionWith(DiffExportSets(ExportSets(previous, delivery.ExtensionPointName),
                ExportSets(_hostRegistrations, delivery.ExtensionPointName)));
            targets.UnionWith(RetrySnapshot(delivery.KindName));
        }
        targets.UnionWith(forced);
        return new ContributionFrameInput(Registrations, forced, [.. targets]);
    }

    internal void ForceRediscovery(string pluginId, IReadOnlyList<PluginRegistration> snapshot)
    {
        if (_deliveries.Any(delivery => delivery.Shape == ContributionDeliveryShape.RegistryWide &&
                snapshot.Any(item => item.PluginId == pluginId && item.ExtensionPoint == delivery.ExtensionPointName)))
        {
            PublishRegistryWide(new ContributionFrameInput(snapshot,
                new HashSet<string>([pluginId], StringComparer.Ordinal), []));
        }
        ScheduleTargets([pluginId]);
    }

    internal bool TryGetDeclarationLock(string kind, string pluginId,
        out IReadOnlyList<PluginExtensionEntry>? entries, out ContributionDeclarationResult? declaration)
    {
        var hasEntries = _descriptorExtensions.TryGetValue(pluginId, out entries);
        return _recordedDeclarations.TryGetValue((kind, pluginId), out declaration) || hasEntries;
    }

    /// <summary>The synthetic registrations for manifest-declared entries (the
    /// <c>McpDiscover</c> extensions section or an <c>mcp.json</c> data file, ADR 0033):
    /// produced contract-driven — every catalogued kind that declares a declarative
    /// registration form contributes its face check against the recorded snapshots.
    /// Called under the host gate.</summary>
    private IEnumerable<PluginRegistration> DeclarativeRegistrationsLock()
    {
        var candidates = _descriptorExtensions.Keys
            .Concat(_recordedDeclarations.Keys.Select(static key => key.PluginId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var contract in ContributionKindCatalog.Contracts)
        {
            if (!contract.HasDeclarativeRegistrations) continue;
            if (contract.ExtensionPointName is not { } extensionPoint)
                throw new InvalidOperationException(
                    $"The contribution kind '{contract.KindName}' declares synthetic registrations without a wire extension point.");
            foreach (var pluginId in candidates)
            {
                _descriptorExtensions.TryGetValue(pluginId, out var entries);
                _recordedDeclarations.TryGetValue((contract.KindName, pluginId), out var recorded);
                if (contract.HasDeclarativeRegistrationFace(entries, recorded))
                    yield return new PluginRegistration(pluginId, PluginHostManager.ManifestExportName, extensionPoint);
            }
        }
    }

    /// <summary>Updates one plugin's declarative snapshots (the grammar's extensions
    /// record and each kind's recorded interpretation) on load and reload: an empty
    /// face removes the entry, so section or file removals take effect.</summary>
    private void RecordDescriptorDeclarationsLock(PluginDescriptor descriptor)
    {
        if (descriptor.Extensions.Count > 0) _descriptorExtensions[descriptor.Id] = descriptor.Extensions;
        else _descriptorExtensions.Remove(descriptor.Id);

        foreach (var contract in ContributionKindCatalog.Contracts)
        {
            if (!contract.HasDeclarativeRegistrations) continue;
            var recorded = contract.DeclarationsFromDescriptor(descriptor);
            if (recorded.Descriptors.Count > 0 || recorded.PluginLevelError is not null)
                _recordedDeclarations[(contract.KindName, descriptor.Id)] = recorded;
            else
                _recordedDeclarations.Remove((contract.KindName, descriptor.Id));
        }

        foreach (var diagnostic in descriptor.ExtensionDiagnostics)
            _logger.LogWarning("Plugin '{PluginId}': {Diagnostic}.", LogText.Escape(descriptor.Id), LogText.Escape(diagnostic));
    }

}
