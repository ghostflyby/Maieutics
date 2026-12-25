using Maieutics.Skills;
using Microsoft.Extensions.Logging;

namespace Maieutics.Execution;

/// <summary>
///     Owns per-workspace and shared <see cref="SkillCatalog" /> instances and routes plugin
///     skill contributions to matching catalogs while querying a single enablement source.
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
    private readonly Dictionary<string, SkillCatalog> _catalogs = new(PathComparer);
    private readonly Dictionary<string, (IReadOnlyList<SkillDescriptor> Descriptors, string? OwnerWorkspaceRoot)> _pluginSkills =
        new(StringComparer.Ordinal);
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
            : WorkspacePaths.Normalize(ownerWorkspaceRoot);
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
            yield return (SkillSource.Workspace, Path.Combine(workspaceRoot, ".agents", "skills"));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_skillsOptions.UserRoot is { Length: > 0 } userConfigured)
            yield return (SkillSource.User, userConfigured);
        else if (!string.IsNullOrWhiteSpace(userProfile))
            yield return (SkillSource.User, Path.Combine(userProfile, ".agents", "skills"));
    }

    private void ApplyPluginSkillsLocked(SkillCatalog catalog, string? workspaceRoot)
    {
        catalog.SetPluginContributionsEnabled(_enablementSource(workspaceRoot));
        foreach (var (pluginId, (descriptors, ownerWorkspaceRoot)) in _pluginSkills)
        {
            if (ownerWorkspaceRoot is null ||
                (workspaceRoot is not null && PathComparer.Equals(workspaceRoot, ownerWorkspaceRoot)))
                catalog.UpdatePluginContribution(pluginId, descriptors);
        }
    }

    private SkillCatalog[] SnapshotCatalogsLocked()
    {
        var list = new List<SkillCatalog>(_catalogs.Count + 1);
        list.AddRange(_catalogs.Values);
        if (_sharedCatalog is not null) list.Add(_sharedCatalog);
        return list.ToArray();
    }
}
