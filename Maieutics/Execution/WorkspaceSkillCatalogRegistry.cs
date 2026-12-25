using Maieutics.Skills;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Execution;

/// <summary>
///     Owns per-workspace and shared <see cref="SkillCatalog" /> instances and propagates
///     plugin skill contributions and per-workspace enablement state consistently across them.
/// </summary>
internal sealed class WorkspaceSkillCatalogRegistry(
    SkillsOptions skillsOptions,
    TimeProvider timeProvider,
    ILogger<SkillCatalog> logger) : IAsyncDisposable, IPluginSkillSink
{
    private static StringComparer PathComparer => WorkspacePaths.PathComparer;

    private readonly Lock _gate = new();
    private readonly SkillsOptions _skillsOptions = skillsOptions;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<SkillCatalog> _logger = logger;
    private readonly string? _fixedRoot;
    private readonly SkillCatalog? _fixedCatalog;
    private readonly Dictionary<string, SkillCatalog> _catalogs = new(PathComparer);
    private readonly Dictionary<string, (IReadOnlyList<SkillDescriptor> Descriptors, string? OwnerWorkspaceRoot)> _pluginSkills =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _fallbackWorkspaceEnablement = new(PathComparer);
    private readonly TaskCompletionSource _disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Func<string?, bool>? _enablementSource;
    private SkillCatalog? _sharedCatalog;
    private bool _fallbackContributionsEnabled = true;
    private int _disposeState;

    private WorkspaceSkillCatalogRegistry(string fixedRoot, SkillCatalog? fixedCatalog)
        : this(new SkillsOptions { Enabled = false }, TimeProvider.System, NullLogger<SkillCatalog>.Instance)
    {
        _fixedRoot = WorkspaceRegistry.NormalizePath(fixedRoot);
        _fixedCatalog = fixedCatalog;
    }

    internal static WorkspaceSkillCatalogRegistry Fixed(string fixedRoot, SkillCatalog? fixedCatalog = null) =>
        new(fixedRoot, fixedCatalog);

    /// <summary>Gets or lazily creates the <see cref="SkillCatalog" /> watching one workspace's
    /// <c>.agents/skills</c> plus user and built-in skills.</summary>
    internal SkillCatalog GetCatalog(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var normalized = WorkspaceRegistry.NormalizePath(workspaceRoot);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            if (_fixedCatalog is not null) return _fixedCatalog;
            if (_catalogs.TryGetValue(normalized, out var existing)) return existing;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(normalized),
                _timeProvider,
                _logger,
                includeBuiltIns: true);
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
            if (_fixedCatalog is not null) return _fixedCatalog;
            if (_sharedCatalog is not null) return _sharedCatalog;

            var catalog = SkillCatalog.Create(
                ComposeSkillRoots(workspaceRoot: null),
                _timeProvider,
                _logger,
                includeBuiltIns: true);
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
            : WorkspaceRegistry.NormalizePath(ownerWorkspaceRoot);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            _pluginSkills[pluginId] = (descriptors, normalizedOwner);
            foreach (var (root, catalog) in _catalogs)
            {
                if (normalizedOwner is null || PathComparer.Equals(root, normalizedOwner))
                    catalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    catalog.RemovePluginContribution(pluginId);
            }

            if (_sharedCatalog is not null)
            {
                if (normalizedOwner is null)
                    _sharedCatalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    _sharedCatalog.RemovePluginContribution(pluginId);
            }

            if (_fixedCatalog is not null && _fixedRoot is not null)
            {
                if (normalizedOwner is null || PathComparer.Equals(_fixedRoot, normalizedOwner))
                    _fixedCatalog.UpdatePluginContribution(pluginId, descriptors);
                else
                    _fixedCatalog.RemovePluginContribution(pluginId);
            }
        }
    }

    public void RemovePluginSkillContribution(string pluginId)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginId);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (!_pluginSkills.Remove(pluginId)) return;
            foreach (var catalog in SnapshotCatalogsLocked())
                catalog.RemovePluginContribution(pluginId);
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

    /// <summary>Controls plugin skill contribution visibility host-wide or for one workspace
    /// when no external <see cref="PluginHostManager" /> enablement source is attached.</summary>
    public void SetPluginContributionsEnabled(bool enabled, string? workspaceRoot = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (_enablementSource is not null)
            {
                RefreshPluginEnablementLocked(workspaceRoot);
                return;
            }
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalized = WorkspaceRegistry.NormalizePath(workspaceRoot);
                _fallbackWorkspaceEnablement[normalized] = enabled;
                RefreshPluginEnablementLocked(normalized);
                return;
            }

            _fallbackContributionsEnabled = enabled;
            RefreshPluginEnablementLocked(workspaceRoot: null);
        }
    }

    private void RefreshPluginEnablementLocked(string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var normalized = WorkspaceRegistry.NormalizePath(workspaceRoot);
            var enabled = IsPluginEnabledForWorkspaceLocked(normalized);
            if (_catalogs.TryGetValue(normalized, out var scopedCatalog))
                scopedCatalog.SetPluginContributionsEnabled(enabled);
            if (_fixedCatalog is not null && _fixedRoot is not null && PathComparer.Equals(_fixedRoot, normalized))
                _fixedCatalog.SetPluginContributionsEnabled(enabled);
            return;
        }

        foreach (var (root, catalog) in _catalogs)
            catalog.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(root));
        _sharedCatalog?.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(workspaceRoot: null));
        if (_fixedCatalog is not null)
            _fixedCatalog.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(_fixedRoot));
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
            yield return (SkillSource.Workspace, Path.Combine(workspaceRoot, ".agents", "skills"));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_skillsOptions.UserRoot is { Length: > 0 } userConfigured)
            yield return (SkillSource.User, userConfigured);
        else if (!string.IsNullOrWhiteSpace(userProfile))
            yield return (SkillSource.User, Path.Combine(userProfile, ".agents", "skills"));
    }

    private void ApplyPluginSkillsLocked(SkillCatalog catalog, string? workspaceRoot)
    {
        catalog.SetPluginContributionsEnabled(IsPluginEnabledForWorkspaceLocked(workspaceRoot));
        foreach (var (pluginId, (descriptors, ownerWorkspaceRoot)) in _pluginSkills)
        {
            if (ownerWorkspaceRoot is null ||
                (workspaceRoot is not null && PathComparer.Equals(workspaceRoot, ownerWorkspaceRoot)))
                catalog.UpdatePluginContribution(pluginId, descriptors);
        }
    }

    private bool IsPluginEnabledForWorkspaceLocked(string? workspaceRoot)
    {
        if (_enablementSource is { } source) return source(workspaceRoot);
        if (!_fallbackContributionsEnabled) return false;
        if (workspaceRoot is null) return true;
        return !_fallbackWorkspaceEnablement.TryGetValue(workspaceRoot, out var enabled) || enabled;
    }

    private SkillCatalog[] SnapshotCatalogsLocked()
    {
        var list = new List<SkillCatalog>(_catalogs.Count + 2);
        list.AddRange(_catalogs.Values);
        if (_sharedCatalog is not null) list.Add(_sharedCatalog);
        if (_fixedCatalog is not null) list.Add(_fixedCatalog);
        return list.ToArray();
    }
}
