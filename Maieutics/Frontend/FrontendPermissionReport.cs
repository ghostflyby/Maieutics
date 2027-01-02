using System.Collections.Immutable;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Frontend;

/// <summary>Projects one session's composed permission policy into the management report,
/// tagging every pattern with the layers that contributed it at acquisition.</summary>
internal static class FrontendPermissionReportBuilder
{
    internal static FrontendPermissionReport Build(
        AgentSessionId sessionId,
        PermissionPolicyAcquirer permissions,
        WorkspaceSnapshot workspace,
        PermissionPreset preset,
        PermissionPreset configuredPreset,
        bool presetOverridden)
    {
        var rules = new List<FrontendPermissionRule>();
        var snapshot = permissions.Capture(sessionId, workspace, preset);
        var tools = snapshot.Build(WorkspacePermissionSurface.ModelToolBaseline(workspace, preset), PermissionScope.Workspace);
        var process = WorkspacePermissionSurface.ProcessBaseline(workspace, preset);
        var processPolicy = snapshot.Build(process, PermissionScope.Process);
        var webPolicy = snapshot.Build(Web.WebPermissionSurface.Baseline(preset), PermissionScope.Web);
        AddRules(rules, "workspace", tools);
        AddRules(rules, "process", processPolicy);
        AddRules(rules, "web", webPolicy);
        // The REPL's private IPC and bootstrap paths exist only for a running worker.
        var repl = new PermissionLayer
        {
            Kinds = process.Kinds.Where(pair => pair.Key is PermissionKind.Read or PermissionKind.Write)
                .ToDictionary()
        };
        var replPolicy = snapshot.Build(repl, PermissionScope.Repl);
        AddRules(rules, "repl", replPolicy);
        var hasSessionOverride = new[] { tools, processPolicy, webPolicy, replPolicy }
            .Any(static policy => policy.Contributions.Any(static layer => layer.Source == "session"));
        return new FrontendPermissionReport(
            sessionId.Value.ToString("N"),
            PermissionPresets.GetName(preset),
            PermissionPresets.GetName(configuredPreset),
            presetOverridden,
            hasSessionOverride,
            rules.ToArray());
    }

    private static void AddRules(List<FrontendPermissionRule> rules, string scope, EffectivePolicy effective)
    {
        foreach (var kind in Enum.GetValues<PermissionKind>())
        {
            if (scope == "web" && kind != PermissionKind.Net ||
                scope == "repl" && !PermissionKinds.IsDenoKind(kind) && kind != PermissionKind.Instructions ||
                scope != "process" && kind is PermissionKind.MachLookup or PermissionKind.UnixSocket ||
                scope == "process" && kind is PermissionKind.Import or PermissionKind.Instructions or PermissionKind.Ffi or PermissionKind.Sys)
                continue;
            var composed = effective.For(kind);
            if (composed is { AllowAll: false, DenyAll: false, Allow.Count: 0, Deny.Count: 0 }) continue;

            var allow = new PatternSources();
            var deny = new PatternSources();
            foreach (var layer in effective.Contributions)
            {
                if (layer.Source is not { } source || !layer.Kinds.TryGetValue(kind, out var layerRules)) continue;
                foreach (var pattern in layerRules.Allow) allow.Add(pattern, source);
                foreach (var pattern in layerRules.Deny) deny.Add(pattern, source);
            }

            rules.Add(new FrontendPermissionRule(
                scope,
                PermissionKinds.GetName(kind),
                composed.AllowAll,
                composed.DenyAll,
                allow.ToPatterns(),
                deny.ToPatterns()));
        }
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
