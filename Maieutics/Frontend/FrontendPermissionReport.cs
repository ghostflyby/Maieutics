using System.Collections.Immutable;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Frontend;

/// <summary>Projects one session's composed permission policy into the management report,
/// tagging every pattern with the overlay layers that contributed it. The four sources are the
/// documented provenance levels: the preset-derived workspace baseline, the app defaults from
/// <c>maieutics.json</c>, the workspace <c>permissions.json</c> profile, and the session override.
/// The effective policy itself remains the single authority; this projection only explains it.</summary>
internal static class FrontendPermissionReportBuilder
{
    internal const string PresetSource = "preset";
    internal const string AppDefaultsSource = "maieutics.json";
    internal const string WorkspaceProfileSource = "permissions.json";
    internal const string WorkspaceHomeProfileSource = "workspace/permissions.json";
    internal const string SessionSource = "session";

    internal static FrontendPermissionReport Build(
        AgentSessionId sessionId,
        EffectivePolicy effective,
        WorkspaceSnapshot workspace,
        PermissionPreset preset,
        PermissionPreset configuredPreset,
        bool presetOverridden,
        IPermissionLayerSource layers)
    {
        ArgumentNullException.ThrowIfNull(effective);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(layers);

        var contributions = new List<(PermissionLayer Layer, string Source)>(5)
        {
            (WorkspacePermissionSurface.ModelToolBaseline(workspace, preset), PresetSource)
        };
        if (layers.AppDefaults is { } appDefaults) contributions.Add((appDefaults, AppDefaultsSource));
        if (layers.WorkspaceProfile is { } profile) contributions.Add((profile, WorkspaceProfileSource));
        if (layers.GetWorkspaceProfile(sessionId) is { } scopedProfile &&
            !ReferenceEquals(scopedProfile, layers.WorkspaceProfile))
            contributions.Add((scopedProfile, WorkspaceHomeProfileSource));
        if (layers.GetSessionOverride(sessionId) is { } sessionOverride)
            contributions.Add((sessionOverride, SessionSource));

        var rules = new List<FrontendPermissionRule>();
        foreach (var kind in Enum.GetValues<PermissionKind>())
        {
            var composed = effective.For(kind);
            if (composed is { AllowAll: false, DenyAll: false, Allow.Count: 0, Deny.Count: 0 }) continue;

            var allow = new PatternSources();
            var deny = new PatternSources();
            foreach (var (layer, source) in contributions)
            {
                EffectivePolicy? resolved;
                try
                {
                    resolved = PermissionLayerStore.Build([layer], effective.Variables);
                }
                catch (PermissionException)
                {
                    // The effective policy already composed successfully; a layer that cannot be
                    // expanded alone contributes no provenance rather than failing the report.
                    continue;
                }

                var layerRules = resolved.For(kind);
                foreach (var pattern in layerRules.Allow) allow.Add(pattern, source);
                foreach (var pattern in layerRules.Deny) deny.Add(pattern, source);
            }

            rules.Add(new FrontendPermissionRule(
                PermissionKinds.GetName(kind),
                composed.AllowAll,
                composed.DenyAll,
                allow.ToPatterns(),
                deny.ToPatterns()));
        }

        var hasSessionOverride = layers.GetSessionOverride(sessionId) is not null;
        return new FrontendPermissionReport(
            sessionId.Value.ToString("N"),
            PermissionPresets.GetName(preset),
            PermissionPresets.GetName(configuredPreset),
            presetOverridden,
            hasSessionOverride,
            rules.ToArray());
    }

    /// <summary>Ordered pattern → contributing sources, preserving first-seen order so the wire
    /// order matches the composed allow/deny lists.</summary>
    private sealed class PatternSources
    {
        private readonly Dictionary<string, ImmutableArray<string>.Builder> _sources =
            new(StringComparer.Ordinal);
        private readonly List<string> _order = [];

        internal void Add(string pattern, string source)
        {
            if (!_sources.TryGetValue(pattern, out var sources))
            {
                sources = ImmutableArray.CreateBuilder<string>();
                _sources.Add(pattern, sources);
                _order.Add(pattern);
            }

            if (!sources.Contains(source)) sources.Add(source);
        }

        internal FrontendPermissionPattern[] ToPatterns() =>
            [.. _order.Take(256).Select(pattern => new FrontendPermissionPattern(pattern, [.. _sources[pattern]]))];
    }
}
