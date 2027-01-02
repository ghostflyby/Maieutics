using Maieutics.Agent;
using Maieutics.Execution;

namespace Maieutics.Permissions;

[Flags]
internal enum PermissionScope
{
    None = 0,
    Workspace = 1,
    Process = 2,
    Repl = 4,
    Web = 8,
    All = Workspace | Process | Repl | Web
}

/// <summary>One optional layer of the permission overlay. Layers are merged in strict order
/// (built-in baseline, app-wide defaults, workspace profile, session override) and each may
/// contribute per-kind grants and denials (ADR 0018 §2). A layer is the declarative shape; the
/// effective policy is computed once per owning scope by <see cref="PermissionLayerStore"/>.</summary>
internal sealed record PermissionLayer
{
    internal static PermissionLayer Empty { get; } = new();

    internal PermissionScope Scopes { get; init; } = PermissionScope.All;
    internal IReadOnlyDictionary<string, string> EnvironmentDefaults { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<PermissionLayer> Fragments { get; init; } = [];
    internal IReadOnlyList<string> Dependencies { get; init; } = [];
    internal bool Applies { get; init; } = true;
    internal bool PlatformSpecific { get; init; }
    internal string? PluginProfile { get; init; }
    internal string? Source { get; init; }

    internal IReadOnlyDictionary<PermissionKind, PermissionKindRules> Kinds { get; init; } =
        new Dictionary<PermissionKind, PermissionKindRules>();
}

/// <summary>Supplies the configuration-owned layers of the overlay for the current configuration
/// generation. Implemented by the configuration layer, which owns the reload pipeline: the app
/// defaults bind from <c>Maieutics:Permissions</c>, the workspace profile is the last-known-good
/// <c>permissions.json</c> beside the active maieutics.json, and session overrides live in the
/// in-memory registry (ADR 0018 Phase 5). Every member may return null when the layer
/// contributes nothing — a null layer is skipped, never composed as an empty overlay step.</summary>
internal interface IPermissionLayerSource
{
    PermissionLayer? AppDefaults { get; }

    PermissionLayer? WorkspaceProfile { get; }

    /// <summary>Gets the per-workspace <c>permissions.json</c> profile for the workspace bound
    /// to <paramref name="sessionId" />, or null when none applies.</summary>
    PermissionLayer? GetWorkspaceProfile(AgentSessionId? sessionId) => null;

    IReadOnlyList<PermissionLayer> GetPluginProfiles(AgentSessionId? sessionId, string? workspaceRoot) => [];
    PermissionLayer? GetWorkspaceProfileForRoot(string root) => null;

    /// <summary>The workspace access tier accepted for the current configuration generation.
    /// Sources without a preset notion keep <see cref="PermissionPreset.WorkspaceWrite"/>, so the
    /// tier stays opt-in for consumers that build a workspace baseline.</summary>
    PermissionPreset Preset => PermissionPreset.WorkspaceWrite;

    PermissionLayer? GetSessionOverride(AgentSessionId sessionId);
}

/// <summary>Computes the effective permission of one owning scope from the full acquisition path
/// (ADR 0018 Phase 5): the consumer's built-in baseline overlaid with the configuration-owned
/// layers in invariant-20 order (app-wide defaults, workspace profile, session override; denials
/// win). The variable table expands every pattern at build time so a malformed token fails the
/// acquisition loudly before any launch instead of silently widening a grant.</summary>
internal sealed class PermissionPolicyAcquirer(
    Func<IPermissionLayerSource> layers,
    IPermissionVariableSource variables,
    Func<PermissionPreset>? preset = null)
{
    public PermissionPolicyAcquirer(
        IPermissionLayerSource layers,
        IPermissionVariableSource variables,
        PermissionPresetSource preset)
        : this(() => layers, variables, () => preset.Current)
    {
    }

    /// <summary>The workspace access tier the next acquisition should apply. The optional
    /// resolver is read per access so a configuration reload takes effect at the next owning
    /// scope; consumers without one keep the historical <see cref="PermissionPreset.WorkspaceWrite"/>
    /// posture. The preset is not applied to any baseline implicitly: only consumers that build
    /// their baseline from it (the workspace plane and the Deno REPL) gain workspace access.</summary>
    internal PermissionPreset Preset => preset?.Invoke() ?? PermissionPreset.WorkspaceWrite;

    internal EffectivePolicy AcquireProcess(WorkspaceSnapshot workspace, AgentSessionId? sessionId)
    {
        var tier = Preset;
        return Capture(sessionId, workspace, tier).Build(WorkspacePermissionSurface.ProcessBaseline(workspace, tier), PermissionScope.Process);
    }

    public EffectivePolicy Acquire(PermissionLayer baseline, AgentSessionId? sessionId = null,
        PermissionScope scope = PermissionScope.Workspace)
        => Capture(sessionId, null, Preset).Build(baseline, scope);

    internal sealed class Snapshot(IReadOnlyList<PermissionLayer> layers, VariableTable table, PermissionPreset tier)
    {
        internal EffectivePolicy Build(PermissionLayer baseline, PermissionScope scope)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            return PermissionLayerStore.Build([baseline with { Source = "preset" }, .. layers], table, scope, tier);
        }
    }

    internal Snapshot Capture(AgentSessionId? sessionId, WorkspaceSnapshot? workspace, PermissionPreset tier)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(variables);

        var source = layers();
        var composed = new List<PermissionLayer>();
        if (sessionId is not null || workspace is not null)
            composed.AddRange(source.GetPluginProfiles(sessionId, workspace?.RootPath));
        if (source.AppDefaults is { } appDefaults) composed.Add(appDefaults with { Source = "maieutics.json" });
        var workspaceProfile = source.WorkspaceProfile;
        if (workspaceProfile is not null) composed.Add(workspaceProfile with { Source = "permissions.json" });
        var scopedProfile = workspace is not null
            ? source.GetWorkspaceProfileForRoot(workspace.RootPath)
            : source.GetWorkspaceProfile(sessionId);
        if (scopedProfile is not null && !ReferenceEquals(scopedProfile, workspaceProfile))
            composed.Add(scopedProfile with { Source = "workspace/permissions.json" });
        if (sessionId is { } id && source.GetSessionOverride(id) is { } sessionOverride)
            composed.Add(sessionOverride with { Source = "session" });

        var table = new VariableTable(variables, sessionId: sessionId);
        if (workspace is not null) table = table.WithWorkspace(workspace.RootPath, workspace);
        return new Snapshot(composed, table, tier);
    }
}

/// <summary>In-memory per-Agent-session override layers, the session override of the four-layer
/// overlay (ADR 0018 Phase 5). The registry is the seam a user-facing command surface sets
/// through; overrides never persist and die with the process. Subagent child runs inherit by
/// snapshot (ADR 0030 decision 3): a spawn copies the parent's override at that moment into the
/// child's own slot, so a user-imposed session deny cannot be bypassed by delegating work to a
/// child run — and, symmetrically, a parent's later tightening or loosening does not reach
/// already-spawned children, matching the capture-once rule (AGENTS.md invariant 19). The
/// registration map stays bounded because child runs leave no join callback at this layer; its
/// eviction only affects the diagnostic map, never a child's captured override.</summary>
internal sealed class PermissionOverrideRegistry
{
    private const int ChildScopeCapacity = 256;

    /// <summary>Bound for captured child-snapshot override slots. Nothing releases a reaped
    /// child's slot (the Agent runtime exposes no completion callback), so the FIFO evicts the
    /// oldest snapshots. The bound assumes reaped runs have ended and never acquire again —
    /// beyond 1024 concurrent un-reaped children the oldest captured snapshot may drop, which
    /// can widen that child's policy; no surface sets a child's override directly, so an evicted
    /// entry can only be a spent or captured snapshot, never a user-authored one.</summary>
    private const int ChildSnapshotCapacity = 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<AgentSessionId, PermissionLayer> _overrides = [];
    private readonly Dictionary<AgentSessionId, AgentSessionId> _childScopes = [];
    private readonly Queue<AgentSessionId> _childScopeOrder = new();
    private readonly Queue<AgentSessionId> _childSnapshotOrder = new();

    public void Set(AgentSessionId sessionId, PermissionLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        lock (_gate)
        {
            _overrides[sessionId] = layer;
        }
    }

    public void Clear(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            _overrides.Remove(sessionId);
        }
    }

    public PermissionLayer? TryGet(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            return _overrides.GetValueOrDefault(sessionId);
        }
    }

    /// <summary>Registers a spawned child run's session under its owning session and captures the
    /// parent's override at that moment into the child's own slot. The child's own slot stays
    /// authoritative once set — a later Set for the child (no surface currently does) or a parent
    /// change after the spawn does not re-capture.</summary>
    public void RegisterChildScope(AgentSessionId childSessionId, AgentSessionId parentSessionId)
    {
        lock (_gate)
        {
            if (_overrides.TryGetValue(parentSessionId, out var parentLayer) &&
                _overrides.TryAdd(childSessionId, parentLayer))
            {
                _childSnapshotOrder.Enqueue(childSessionId);
                while (_childSnapshotOrder.Count > ChildSnapshotCapacity)
                    _overrides.Remove(_childSnapshotOrder.Dequeue());
            }

            if (!_childScopes.TryAdd(childSessionId, parentSessionId))
                return;
            _childScopeOrder.Enqueue(childSessionId);
            while (_childScopeOrder.Count > ChildScopeCapacity)
                _childScopes.Remove(_childScopeOrder.Dequeue());
        }
    }

    /// <summary>Diagnostic snapshot of the live child-scope registrations, oldest first.</summary>
    internal IReadOnlyList<(AgentSessionId Child, AgentSessionId Parent)> ChildScopes
    {
        get
        {
            lock (_gate)
            {
                return [.. _childScopeOrder.Select(id => (id, _childScopes[id]))];
            }
        }
    }

    /// <summary>Releases one child-scope registration and the override snapshot it captured; the
    /// spawning surface calls this when it reaps the child. Unknown registrations are ignored.</summary>
    public void ReleaseChildScope(AgentSessionId childSessionId)
    {
        lock (_gate)
        {
            if (!_childScopes.Remove(childSessionId)) return;
            _overrides.Remove(childSessionId);
            for (var count = _childSnapshotOrder.Count; count > 0; count--)
            {
                var snapshot = _childSnapshotOrder.Dequeue();
                if (snapshot != childSessionId) _childSnapshotOrder.Enqueue(snapshot);
            }
            var remaining = _childScopeOrder.Where(id => !id.Equals(childSessionId)).ToArray();
            _childScopeOrder.Clear();
            foreach (var id in remaining)
                _childScopeOrder.Enqueue(id);
        }
    }
}
