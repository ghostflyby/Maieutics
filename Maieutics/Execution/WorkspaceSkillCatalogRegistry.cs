using Maieutics.Configuration;
using Maieutics.Skills;
using Microsoft.Extensions.Logging;

namespace Maieutics.Execution;

/// <summary>
///     Owns per-workspace and shared <see cref="SkillCatalog" /> instances and routes plugin
///     skill contributions to matching catalogs while querying a single enablement source.
/// </summary>
internal sealed class WorkspaceSkillCatalogRegistry(
    SkillsOptions skillsOptions,
    IUserSkillsRootPath userSkillsRoot,
    IBundledAssets bundledAssets,
    TimeProvider timeProvider,
    ILogger<SkillCatalog> logger,
    IMaieuticsRuntimeConfiguration? runtimeConfiguration = null) : IAsyncDisposable, IPluginSkillSink
{
    private static StringComparer PathComparer => WorkspacePaths.PathComparer;

    private readonly Lock _gate = new();
    private readonly SkillsOptions _skillsOptions = skillsOptions;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<SkillCatalog> _logger = logger;
    private readonly Dictionary<string, SkillCatalog> _catalogs = new(PathComparer);
    private readonly Dictionary<string, IReadOnlyList<SkillDescriptor>> _globalPluginSkills =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, IReadOnlyList<SkillDescriptor>>> _workspacePluginSkills =
        new(PathComparer);
    private readonly TaskCompletionSource _disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Func<string?, bool> _enablementSource = static _ => true;
    private SkillCatalog? _sharedCatalog;
    private int _disposeState;

    /// <summary>Gets or lazily creates the <see cref="SkillCatalog" /> watching one workspace's
    /// <c>.agents/skills</c> plus user and built-in skills.</summary>
    internal SkillCatalog GetCatalog(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var normalized = WorkspacePaths.Normalize(workspaceRoot);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            if (_catalogs.TryGetValue(normalized, out var existing)) return existing;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(normalized),
                _timeProvider,
                _logger,
                includeBuiltIns: true,
                assets: bundledAssets);
            ApplyPluginSkillsLocked(catalog, normalized);
            _catalogs[normalized] = catalog;
            return catalog;
        }
    }

    /// <summary>Gets a workspace-free skill catalog (user, configured workspace override, plugin,
    /// and built-in skills) for unaddressed queries that have no workspace context.</summary>
    internal SkillCatalog GetSharedCatalog()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            if (_sharedCatalog is not null) return _sharedCatalog;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(workspaceRoot: null),
                _timeProvider,
                _logger,
                includeBuiltIns: true,
                assets: bundledAssets);
            ApplyPluginSkillsLocked(catalog, workspaceRoot: null);
            _sharedCatalog = catalog;
            return catalog;
        }
    }

    public void UpdatePluginSkillContribution(
        string pluginId,
        IReadOnlyList<SkillDescriptor> descriptors,
        string? ownerWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        var normalizedOwner = string.IsNullOrWhiteSpace(ownerWorkspaceRoot)
            ? null
            : WorkspacePaths.Normalize(ownerWorkspaceRoot);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (normalizedOwner is null)
            {
                _globalPluginSkills[pluginId] = descriptors;
                foreach (var (root, catalog) in _catalogs)
                {
                    if (!_workspacePluginSkills.TryGetValue(root, out var overlay) || !overlay.ContainsKey(pluginId))
                        catalog.UpdatePluginContribution(pluginId, descriptors);
                }

                _sharedCatalog?.UpdatePluginContribution(pluginId, descriptors);
                return;
            }

            if (!_workspacePluginSkills.TryGetValue(normalizedOwner, out var workspaceSkills))
            {
                workspaceSkills = new Dictionary<string, IReadOnlyList<SkillDescriptor>>(StringComparer.Ordinal);
                _workspacePluginSkills[normalizedOwner] = workspaceSkills;
            }

            workspaceSkills[pluginId] = descriptors;
            if (_catalogs.TryGetValue(normalizedOwner, out var ownerCatalog))
                ownerCatalog.UpdatePluginContribution(pluginId, descriptors);
        }
    }

    public void RemovePluginSkillContribution(string pluginId, string? ownerWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        var normalizedOwner = string.IsNullOrWhiteSpace(ownerWorkspaceRoot)
            ? null
            : WorkspacePaths.Normalize(ownerWorkspaceRoot);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (normalizedOwner is null)
            {
                if (!_globalPluginSkills.Remove(pluginId)) return;
                foreach (var (root, catalog) in _catalogs)
                {
                    if (!_workspacePluginSkills.TryGetValue(root, out var overlay) || !overlay.ContainsKey(pluginId))
                        catalog.RemovePluginContribution(pluginId);
                }

                _sharedCatalog?.RemovePluginContribution(pluginId);
                return;
            }

            if (!_workspacePluginSkills.TryGetValue(normalizedOwner, out var workspaceSkills) ||
                !workspaceSkills.Remove(pluginId))
                return;

            if (workspaceSkills.Count == 0)
                _workspacePluginSkills.Remove(normalizedOwner);

            if (_catalogs.TryGetValue(normalizedOwner, out var ownerCatalog))
            {
                if (_globalPluginSkills.TryGetValue(pluginId, out var fallback))
                    ownerCatalog.UpdatePluginContribution(pluginId, fallback);
                else
                    ownerCatalog.RemovePluginContribution(pluginId);
            }
        }
    }

    public void AttachEnablementSource(Func<string?, bool> isEnabled)
    {
        ArgumentNullException.ThrowIfNull(isEnabled);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            _enablementSource = isEnabled;
            RefreshPluginEnablementLocked(workspaceRoot: null);
        }
    }

    public void RefreshPluginEnablement(string? workspaceRoot = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            RefreshPluginEnablementLocked(workspaceRoot);
        }
    }

    private void RefreshPluginEnablementLocked(string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var normalized = WorkspacePaths.Normalize(workspaceRoot);
            if (_catalogs.TryGetValue(normalized, out var scopedCatalog))
                scopedCatalog.SetPluginContributionsEnabled(_enablementSource(normalized));
            return;
        }

        foreach (var (root, catalog) in _catalogs)
            catalog.SetPluginContributionsEnabled(_enablementSource(root));
        _sharedCatalog?.SetPluginContributionsEnabled(_enablementSource(null));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            await _disposalCompletion.Task.ConfigureAwait(false);
            return;
        }

        SkillCatalog[] catalogs;
        lock (_gate)
        {
            catalogs = _catalogs.Values
                .Concat(_sharedCatalog is null ? [] : [_sharedCatalog])
                .ToArray();
            _catalogs.Clear();
            _sharedCatalog = null;
        }

        Exception? failure = null;
        try
        {
            await Task.WhenAll(catalogs.Select(static catalog => catalog.DisposeAsync().AsTask()))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is null)
            _disposalCompletion.TrySetResult();
        else
            _disposalCompletion.TrySetException(failure);

        await _disposalCompletion.Task.ConfigureAwait(false);
    }

    private IEnumerable<(SkillSource Source, string RootDirectory)> ComposeSkillRoots(string? workspaceRoot)
    {
        if (!_skillsOptions.Enabled) yield break;

        if (_skillsOptions.WorkspaceRoot is { Length: > 0 } configuredWorkspace)
            yield return (SkillSource.Workspace, configuredWorkspace);
        else if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            yield return (SkillSource.Workspace, Path.Combine(workspaceRoot, ".agents", "skills"));
            if (runtimeConfiguration?.CompatibilityOptions.ClaudeWorkspace.ReadOnlyAssets == true)
                yield return (SkillSource.Workspace, Path.Combine(workspaceRoot, ".claude", "skills"));
        }

        if (_skillsOptions.UserRoot is { Length: > 0 } userConfigured)
            yield return (SkillSource.User, userConfigured);
        else if (userSkillsRoot.UserSkillsRoot is { Length: > 0 } resolvedUserSkills)
            yield return (SkillSource.User, resolvedUserSkills);
    }

    private void ApplyPluginSkillsLocked(SkillCatalog catalog, string? workspaceRoot)
    {
        catalog.SetPluginContributionsEnabled(_enablementSource(workspaceRoot));
        foreach (var (pluginId, descriptors) in _globalPluginSkills)
            catalog.UpdatePluginContribution(pluginId, descriptors);

        if (workspaceRoot is not null &&
            _workspacePluginSkills.TryGetValue(workspaceRoot, out var overlaySkills))
        {
            foreach (var (pluginId, descriptors) in overlaySkills)
                catalog.UpdatePluginContribution(pluginId, descriptors);
        }
    }
}
