using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Plugins;

internal sealed record PluginInstallResult(
    string PluginId,
    string Message,
    string? DeclarationDiff = null,
    string? Fingerprint = null,
    bool Changed = true);

internal sealed record PluginRemoveResult(string PluginId, string Message, bool Removed);

/// <summary>Installs, updates, and removes managed plugins under the plugins root while
/// maintaining the pinned <c>plugins.lock.json</c> under the Maieutics data root.</summary>
internal sealed class PluginInstallationManager
{
    private readonly string _pluginsRoot;
    private readonly string _lockFilePath;
    private readonly string _pluginApprovalsPath;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string, string?, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _runProcess;
    private readonly MaieuticsCompatibilityOptions _compatibilityOptions;
    private readonly VariableTable? _manifestVariables;

    internal PluginInstallationManager(
        string pluginsRoot,
        string lockFilePath,
        string pluginApprovalsPath,
        TimeProvider? timeProvider = null,
        Func<string, string, string?, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? runProcess = null,
        MaieuticsCompatibilityOptions? compatibilityOptions = null,
        VariableTable? manifestVariables = null)
    {
        _pluginsRoot = Path.GetFullPath(pluginsRoot);
        _lockFilePath = Path.GetFullPath(lockFilePath);
        _pluginApprovalsPath = Path.GetFullPath(pluginApprovalsPath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runProcess = runProcess ?? RunProcessAsync;
        _compatibilityOptions = compatibilityOptions ?? new MaieuticsCompatibilityOptions();
        _manifestVariables = manifestVariables;
    }

    internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    private sealed record SourceSpec(
        string Kind,
        string SourceUri,
        string? PinnedRef,
        string? JsrPackageName = null,
        string? JsrVersion = null);

    internal async Task<PluginInstallResult> InstallAsync(string source, string? pinnedRef, CancellationToken cancellationToken)
    {
        var spec = ParseSource(source, pinnedRef);
        if (spec.Kind == "jsr")
        {
            using var jsrLock = await AcquireWriteLockAsync(cancellationToken).ConfigureAwait(false);
            EnsurePluginsRoot();
            return InstallJsr(spec);
        }

        Directory.CreateDirectory(_pluginsRoot);
        var stagingParent = Path.Combine(_pluginsRoot, ".installing");
        Directory.CreateDirectory(stagingParent);
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        try
        {
            var resolved = await FetchAsync(spec, staging, cancellationToken).ConfigureAwait(false);
            if (!CompatibilityPluginAdapters.TryLoad(
                    staging,
                    _manifestVariables,
                    _compatibilityOptions,
                    allowStandalone: true,
                    out _,
                    out var descriptor,
                    out var error,
                    identityHint: SourceIdentity(spec)) || descriptor is null)
                throw new PluginInstallException($"The source is not a Maieutics or compatible plugin: {error}");

            var hash = ComputeContentHash(staging);
            using var writeLock = await AcquireWriteLockAsync(cancellationToken).ConfigureAwait(false);
            EnsurePluginsRoot();
            var lockFile = LoadLockFile(strict: true);
            if (lockFile.Plugins.ContainsKey(descriptor.Id))
                throw new PluginInstallException(
                    $"Plugin '{descriptor.Id}' is already installed; use 'maieutics plugin update {descriptor.Id}'.");

            var target = ManagedDirectory(descriptor.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Directory.Exists(target) || File.Exists(target))
                throw new PluginInstallException(
                    $"Managed plugin directory for '{descriptor.Id}' already exists; remove it manually or use update.");
            var importKey = InstalledImportKey(descriptor.Id);
            var importValue = InstalledImportValue(target);
            var importPlan = PrepareImport(importKey, importValue, previouslyOwned: false);
            var directoryMoved = false;
            var importAttempted = false;
            try
            {
                Directory.Move(staging, target);
                staging = string.Empty;
                directoryMoved = true;
                importAttempted = true;
                ApplyImportPlan(importPlan);
                if (!CompatibilityPluginAdapters.TryLoad(
                        target, _manifestVariables, _compatibilityOptions, allowStandalone: true,
                        out _, out var installedDescriptor, out var installedError) ||
                    installedDescriptor is null)
                    throw new PluginInstallException($"The installed plugin could not be loaded: {installedError}");
                var fingerprint = PluginDeclarationFingerprint.Compute(installedDescriptor);
                lockFile.Plugins[descriptor.Id] = new CompatibilityLockedPlugin(
                    descriptor.Id,
                    spec.SourceUri,
                    spec.PinnedRef,
                    resolved.Commit,
                    hash,
                    installedDescriptor.CompatibilityFormat ?? "native",
                    _timeProvider.GetUtcNow(),
                    importPlan.Key)
                {
                    ImportOwned = importPlan.Owned
                };
                SaveLockFile(lockFile);
                return new PluginInstallResult(
                    descriptor.Id,
                    $"Installed plugin '{descriptor.Id}' ({installedDescriptor.CompatibilityFormat ?? "native"}). " +
                    "Approve its declaration with %plugin approve before it becomes active.",
                    Fingerprint: fingerprint);
            }
            catch
            {
                if (importAttempted) RollbackImportPlan(importPlan);
                if (directoryMoved) TryDeleteDirectory(target);
                throw;
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging))
                TryDeleteDirectory(staging);
        }
    }

    private PluginInstallResult InstallJsr(SourceSpec spec)
    {
        var packageName = spec.JsrPackageName ?? throw new PluginInstallException("A JSR package name is required.");
        var version = spec.JsrVersion ?? throw new PluginInstallException("A JSR plugin install requires an exact @version.");
        var id = packageName;
        var lockFile = LoadLockFile();
        if (lockFile.Plugins.ContainsKey(id))
            throw new PluginInstallException($"Plugin '{id}' is already installed; use 'maieutics plugin update {id}'.");
        var importKey = JsrImportKey(packageName);
        var importPlan = PrepareImport(importKey, spec.SourceUri, previouslyOwned: false);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(spec.SourceUri)));
        try
        {
            ApplyImportPlan(importPlan);
            lockFile.Plugins[id] = new CompatibilityLockedPlugin(
                id,
                spec.SourceUri,
                version,
                null,
                hash,
                "registry",
                _timeProvider.GetUtcNow(),
                importPlan.Key)
            {
                ImportOwned = importPlan.Owned
            };
            SaveLockFile(lockFile);
        }
        catch
        {
            RollbackImportPlan(importPlan);
            throw;
        }
        return new PluginInstallResult(
            id,
            $"Installed JSR plugin '{spec.SourceUri}'. The Deno toolchain resolves it on next host start; " +
            "approve its declaration with %plugin approve before it becomes active.");
    }

    internal async Task<IReadOnlyList<PluginInstallResult>> UpdateAsync(string? pluginId, CancellationToken cancellationToken)
    {
        var snapshot = LoadLockFile(strict: true);
        var ids = pluginId is null
            ? snapshot.Plugins.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray()
            : [pluginId];
        var results = new List<PluginInstallResult>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshot.Plugins.TryGetValue(id, out var entry))
                throw new PluginInstallException($"No installed plugin matches '{id}'.");
            if (string.Equals(entry.CompatibilityFormat, "registry", StringComparison.Ordinal) ||
                entry.SourceUri.StartsWith("jsr:", StringComparison.Ordinal))
                throw new PluginInstallException(
                    $"Plugin '{id}' is a registry plugin pinned by exact version; install a new version explicitly.");
            results.Add(await UpdateOneAsync(entry, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<PluginInstallResult> UpdateOneAsync(
        CompatibilityLockedPlugin initialEntry,
        CancellationToken cancellationToken)
    {
        var pluginId = initialEntry.PluginId;
        var target = ManagedDirectory(pluginId);
        var spec = SourceFromLockedEntry(initialEntry);
        var stagingParent = Path.Combine(_pluginsRoot, ".installing");
        Directory.CreateDirectory(stagingParent);
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(stagingParent, Guid.NewGuid().ToString("N") + ".backup");
        try
        {
            var resolved = await FetchAsync(spec, staging, cancellationToken).ConfigureAwait(false);
            if (!CompatibilityPluginAdapters.TryLoad(
                    staging, _manifestVariables, _compatibilityOptions, allowStandalone: true,
                    out _, out var newDescriptor, out var error,
                    identityHint: pluginId) || newDescriptor is null)
                throw new PluginInstallException($"The updated source is not a valid plugin: {error}");
            if (!string.Equals(newDescriptor.Id, pluginId, StringComparison.Ordinal))
                throw new PluginInstallException(
                    $"The updated source changed plugin id from '{pluginId}' to '{newDescriptor.Id}'.");
            var newHash = ComputeContentHash(staging);

            using var writeLock = await AcquireWriteLockAsync(cancellationToken).ConfigureAwait(false);
            var lockFile = LoadLockFile(strict: true);
            if (!lockFile.Plugins.TryGetValue(pluginId, out var oldEntry))
                throw new PluginInstallException($"No installed plugin matches '{pluginId}'.");
            if (oldEntry != initialEntry)
                throw new PluginInstallException($"Plugin '{pluginId}' changed while it was being updated; retry.");

            PluginDescriptor? oldDescriptor = null;
            string? oldFingerprint = null;
            PluginDeclarationReviewItem[] oldItems = [];
            if (Directory.Exists(target) &&
                CompatibilityPluginAdapters.TryLoad(
                    target, _manifestVariables, _compatibilityOptions, allowStandalone: true,
                    out _, out oldDescriptor, out _) && oldDescriptor is not null)
            {
                oldFingerprint = PluginDeclarationFingerprint.Compute(oldDescriptor);
                oldItems = PluginDeclarationFingerprint.Describe(oldDescriptor);
            }

            if (string.Equals(newHash, oldEntry.ContentHash, StringComparison.Ordinal) &&
                string.Equals(resolved.Commit, oldEntry.ResolvedCommit, StringComparison.Ordinal) &&
                string.Equals(spec.PinnedRef, oldEntry.PinnedRef, StringComparison.Ordinal))
            {
                return new PluginInstallResult(
                    pluginId,
                    $"Plugin '{pluginId}' is already up to date.",
                    Fingerprint: oldFingerprint,
                    Changed: false);
            }

            var importKey = InstalledImportKey(pluginId);
            var importValue = InstalledImportValue(target);
            var previouslyOwned = oldEntry.ImportOwned != false &&
                                  (oldEntry.ImportKey is null ||
                                   string.Equals(oldEntry.ImportKey, importKey, StringComparison.Ordinal));
            var importPlan = PrepareImport(importKey, importValue, previouslyOwned);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var hadOld = Directory.Exists(target);
            if (hadOld) Directory.Move(target, backup);
            try
            {
                Directory.Move(staging, target);
                staging = string.Empty;
            }
            catch
            {
                RestorePreviousDirectory(target, backup, hadOld);
                throw;
            }

            try
            {
                ApplyImportPlan(importPlan);
                if (!CompatibilityPluginAdapters.TryLoad(
                        target, _manifestVariables, _compatibilityOptions, allowStandalone: true,
                        out _, out var installedDescriptor, out var installedError) ||
                    installedDescriptor is null)
                    throw new PluginInstallException(
                        $"The updated plugin could not be loaded: {installedError}");
                var newFingerprint = PluginDeclarationFingerprint.Compute(installedDescriptor);
                var diff = DescribeDiff(oldItems, PluginDeclarationFingerprint.Describe(installedDescriptor));
                lockFile.Plugins[pluginId] = new CompatibilityLockedPlugin(
                    pluginId,
                    spec.SourceUri,
                    spec.PinnedRef,
                    resolved.Commit,
                    newHash,
                    installedDescriptor.CompatibilityFormat ?? "native",
                    _timeProvider.GetUtcNow(),
                    importPlan.Key)
                {
                    ImportOwned = importPlan.Owned
                };
                SaveLockFile(lockFile);
                if (Directory.Exists(backup)) TryDeleteDirectory(backup);
                var changed = !string.Equals(oldFingerprint, newFingerprint, StringComparison.Ordinal);
                var message = changed
                    ? $"Updated plugin '{pluginId}'. Declarations changed; it is pending approval until re-approved with %plugin approve {pluginId}."
                    : $"Updated plugin '{pluginId}'. Declarations are unchanged; existing approval remains valid.";
                return new PluginInstallResult(pluginId, message, diff, newFingerprint, true);
            }
            catch
            {
                RollbackImportPlan(importPlan);
                RestorePreviousDirectory(target, backup, hadOld);
                throw;
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging))
                TryDeleteDirectory(staging);
        }
    }

    internal PluginRemoveResult Remove(string pluginId, CancellationToken cancellationToken = default)
    {
        using var writeLock = AcquireWriteLock(cancellationToken);
        var lockFile = LoadLockFile(strict: true);
        if (!lockFile.Plugins.TryGetValue(pluginId, out var removed))
            return new PluginRemoveResult(pluginId, $"No installed plugin matches '{pluginId}'.", false);

        var target = ManagedDirectory(pluginId);
        var identity = PluginModuleIdentity.ForLocalDirectory(target);
        var isRegistry = !string.IsNullOrEmpty(removed.SourceUri) &&
                         removed.SourceUri.StartsWith("jsr:", StringComparison.Ordinal);
        var approvalKeys = new List<string> { identity };
        if (isRegistry)
        {
            var spec = ParseSource(removed.SourceUri, null);
            if (spec.JsrPackageName is { } package && spec.JsrVersion is { } version)
                approvalKeys.Add(PluginModuleIdentity.ForJsr(package, version));
        }

        var importPlan = PrepareImportRemoval(removed, isRegistry, pluginId, target);
        PluginApprovalStore? approvals = null;
        var priorApprovals = new List<(string Key, PluginApprovalRecord Record)>();
        if (_lockFilePath.Length > 0)
        {
            approvals = PluginApprovalStore.Load(_pluginApprovalsPath, out var approvalError);
            if (!approvals.IsUsable)
                throw new PluginInstallException(
                    $"The plugin approval store '{_pluginApprovalsPath}' is unavailable; " +
                    $"plugin '{pluginId}' was not removed: {approvalError}");
            foreach (var key in approvalKeys)
            {
                if (approvals.TryGet(key, out var record) && record is not null)
                    priorApprovals.Add((key, record));
            }
        }

        var stagingParent = Path.Combine(_pluginsRoot, ".installing");
        var backup = Path.Combine(stagingParent, Guid.NewGuid().ToString("N") + ".removing");
        var hadDirectory = !isRegistry && Directory.Exists(target);
        var directoryMoved = false;
        var importApplied = false;
        var removedApprovals = new List<(string Key, PluginApprovalRecord Record)>();
        try
        {
            if (hadDirectory)
            {
                Directory.CreateDirectory(stagingParent);
                Directory.Move(target, backup);
                directoryMoved = true;
            }

            if (importPlan.PreparedContent is not null)
            {
                importApplied = true;
                ApplyImportPlan(importPlan);
            }

            if (approvals is not null && approvals.IsUsable)
            {
                foreach (var (key, record) in priorApprovals)
                {
                    if (approvals.Remove(key))
                        removedApprovals.Add((key, record));
                }
            }

            lockFile.Plugins.Remove(pluginId);
            SaveLockFile(lockFile);
        }
        catch (Exception exception)
        {
            if (approvals is not null && approvals.IsUsable)
            {
                for (var index = removedApprovals.Count - 1; index >= 0; index--)
                {
                    var (key, record) = removedApprovals[index];
                    try
                    {
                        approvals.Set(key, record);
                    }
                    catch (Exception restoreException) when (
                        restoreException is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                    }
                }
            }

            if (importApplied) RollbackImportPlan(importPlan);
            if (directoryMoved) RestoreMovedDirectory(target, backup);
            if (exception is PluginInstallException) throw;
            throw new PluginInstallException(
                $"The plugin '{pluginId}' could not be removed: {exception.Message}", exception);
        }

        if (Directory.Exists(backup)) TryDeleteDirectory(backup);
        return new PluginRemoveResult(pluginId, $"Removed plugin '{pluginId}' and revoked its approval.", true);
    }

    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockRetryInterval = TimeSpan.FromMilliseconds(25);

    private sealed class WriteLock(FileStream stream) : IDisposable
    {
        public void Dispose() => stream.Dispose();
    }

    private string LockFilePath => _lockFilePath + ".lock";

    private static bool IsLockContention(Exception exception) =>
        exception is IOException &&
        (exception.HResult & 0xFFFF) is 11 or 32 or 35;

    private static void EnsureLockDirectory(string lockPath)
    {
        var directory = Path.GetDirectoryName(lockPath);
        if (string.IsNullOrEmpty(directory)) return;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallException(
                $"The plugin write lock '{lockPath}' could not be prepared: {exception.Message}", exception);
        }
    }

    private async ValueTask<WriteLock> AcquireWriteLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = LockFilePath;
        EnsureLockDirectory(lockPath);
        var started = _timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new WriteLock(new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (!IsLockContention(exception))
                    throw new PluginInstallException(
                        $"The plugin write lock '{lockPath}' could not be acquired: {exception.Message}",
                        exception);
                if (_timeProvider.GetElapsedTime(started) >= LockWaitTimeout)
                    throw new PluginInstallException(
                        $"Timed out waiting for the plugin write lock '{lockPath}'.");
            }

            await Task.Delay(LockRetryInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private WriteLock AcquireWriteLock(CancellationToken cancellationToken = default)
    {
        var lockPath = LockFilePath;
        EnsureLockDirectory(lockPath);
        var started = _timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new WriteLock(new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (!IsLockContention(exception))
                    throw new PluginInstallException(
                        $"The plugin write lock '{lockPath}' could not be acquired: {exception.Message}",
                        exception);
                if (_timeProvider.GetElapsedTime(started) >= LockWaitTimeout)
                    throw new PluginInstallException(
                        $"Timed out waiting for the plugin write lock '{lockPath}'.");
            }

            Thread.Sleep(LockRetryInterval);
        }
    }

    internal CompatibilityPluginLockFile LoadLockFile(bool strict = true)
    {
        if (!File.Exists(_lockFilePath))
            return new CompatibilityPluginLockFile(1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));
        try
        {
            var file = CompatibilityJson.Deserialize(
                File.ReadAllText(_lockFilePath),
                CompatibilityJsonContext.Default.CompatibilityPluginLockFile);
            if (file is { Version: 1, Plugins: not null })
            {
                return new CompatibilityPluginLockFile(
                    1,
                    new Dictionary<string, CompatibilityLockedPlugin>(file.Plugins, StringComparer.Ordinal));
            }
            if (strict)
                throw new PluginInstallException(
                    $"The plugin lockfile '{_lockFilePath}' has an unsupported format or version.");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            if (strict)
                throw new PluginInstallException(
                    $"The plugin lockfile '{_lockFilePath}' could not be read: {exception.Message}");
        }

        return new CompatibilityPluginLockFile(1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));
    }

    private void SaveLockFile(CompatibilityPluginLockFile lockFile)
    {
        var json = JsonSerializer.Serialize(
            lockFile, CompatibilityJsonContext.Default.CompatibilityPluginLockFile);
        try
        {
            WriteAtomicFile(_lockFilePath, json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallException(
                $"The plugin lockfile '{_lockFilePath}' could not be written: {exception.Message}",
                exception);
        }
    }

    private static void WriteAtomicFile(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private SourceSpec ParseSource(string source, string? pinnedRef)
    {
        var value = (source ?? string.Empty).Trim();
        if (value.Length == 0) throw new PluginInstallException("A plugin source is required.");
        if (value.StartsWith("jsr:", StringComparison.Ordinal))
        {
            var spec = ParseJsr(value);
            return new SourceSpec("jsr", value, spec.Version, spec.Package, spec.Version);
        }

        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(value, UriKind.Absolute, out var fileUri))
        {
            var path = Path.GetFullPath(fileUri.LocalPath);
            if (Directory.Exists(path))
                return new SourceSpec("local", new Uri(path).AbsoluteUri, pinnedRef);
            throw new PluginInstallException($"Local plugin directory '{path}' does not exist.");
        }

        if (Directory.Exists(value))
        {
            var path = Path.GetFullPath(value);
            return new SourceSpec("local", new Uri(path).AbsoluteUri, pinnedRef);
        }

        if (value.StartsWith("git+", StringComparison.OrdinalIgnoreCase))
            value = value[4..];
        string? gitRef = pinnedRef;
        if (value.Contains('#'))
        {
            var index = value.IndexOf('#');
            gitRef = value[(index + 1)..];
            value = value[..index];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var gitUri) &&
                 gitUri.Scheme is "http" or "https" or "ssh" or "git" &&
                 value.LastIndexOf('@') > value.LastIndexOf('/'))
        {
            var index = value.LastIndexOf('@');
            gitRef = value[(index + 1)..];
            value = value[..index];
        }

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("git://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("git@", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            return new SourceSpec("git", value, string.IsNullOrWhiteSpace(gitRef) ? null : gitRef);
        throw new PluginInstallException(
            $"Unsupported plugin source '{source}'; use a local directory, Git URL, or pinned jsr: specifier.");
    }

    private static (string Package, string Version) ParseJsr(string value)
    {
        var specifier = value["jsr:".Length..];
        var at = specifier.StartsWith('@') ? specifier.LastIndexOf('@') : specifier.IndexOf('@');
        var package = at <= 0 ? string.Empty : specifier[..at];
        var version = at <= 0 ? string.Empty : specifier[(at + 1)..];
        if (package.Length == 0 || version.Length == 0 || !char.IsAsciiDigit(version[0]) ||
            version.Contains('^') || version.Contains('~') || version.Contains('x') || version.Contains('*'))
            throw new PluginInstallException(
                "JSR plugin installs require an exact pinned version such as jsr:@scope/pkg@1.2.3.");
        return (package, version);
    }

    private SourceSpec SourceFromLockedEntry(CompatibilityLockedPlugin entry)
    {
        if (entry.SourceUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(entry.SourceUri, UriKind.Absolute, out var uri))
            return new SourceSpec("local", entry.SourceUri, entry.PinnedRef) { };
        return ParseSource(entry.SourceUri, entry.PinnedRef);
    }

    private async Task<(string? Commit, string? ResolvedRef)> FetchAsync(
        SourceSpec spec,
        string staging,
        CancellationToken cancellationToken)
    {
        if (spec.Kind == "local")
        {
            var sourcePath = spec.SourceUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(spec.SourceUri).LocalPath
                : spec.SourceUri;
            if (!Directory.Exists(sourcePath))
                throw new PluginInstallException($"Local plugin directory '{sourcePath}' does not exist.");
            CopyDirectory(sourcePath, staging);
            return (null, null);
        }

        if (spec.Kind == "git")
        {
            var clone = await _runProcess(
                "git",
                _pluginsRoot,
                null,
                ["clone", "--quiet", spec.SourceUri, staging],
                cancellationToken).ConfigureAwait(false);
            if (clone.ExitCode != 0)
                throw new PluginInstallException($"git clone failed: {Truncate(clone.Stderr, 512)}");
            if (spec.PinnedRef is { Length: > 0 } reference)
            {
                var checkout = await _runProcess(
                    "git",
                    staging,
                    null,
                    ["checkout", "--quiet", "--detach", reference],
                    cancellationToken).ConfigureAwait(false);
                if (checkout.ExitCode != 0)
                    throw new PluginInstallException($"git checkout '{reference}' failed: {Truncate(checkout.Stderr, 512)}");
            }

            var head = await _runProcess(
                "git",
                staging,
                null,
                ["rev-parse", "HEAD"],
                cancellationToken).ConfigureAwait(false);
            if (head.ExitCode != 0)
                throw new PluginInstallException($"git rev-parse failed: {Truncate(head.Stderr, 512)}");
            var commit = head.Stdout.Trim();
            TryDeleteDirectory(Path.Combine(staging, ".git"));
            return (commit.Length == 0 ? null : commit, spec.PinnedRef);
        }

        throw new PluginInstallException($"Unsupported plugin source kind '{spec.Kind}'.");
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executable,
        string workingDirectory,
        string? _,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? Directory.GetCurrentDirectory()
                    : workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo) ??
                                throw new PluginInstallException($"Failed to start '{executable}'.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
        {
            throw new PluginInstallException($"Failed to run '{executable}': {exception.Message}");
        }
    }

    private void EnsurePluginsRoot()
    {
        Directory.CreateDirectory(_pluginsRoot);
        var denoJson = Path.Combine(_pluginsRoot, "deno.json");
        if (!File.Exists(denoJson))
        {
            File.WriteAllText(denoJson,
                """
                {
                  "name": "@maieutics/plugins",
                  "version": "0.1.0",
                  "imports": {
                    "@maieutics/plugin-sdk": "jsr:@maieutics/plugin-sdk@^0.3"
                  }
                }
                """);
        }

        var manifest = Path.Combine(_pluginsRoot, "maieutics.json");
        if (!File.Exists(manifest))
        {
            File.WriteAllText(manifest,
                """
                {
                  "isolation": "auto",
                  "entrypoints": {}
                }
                """);
        }
    }

    private sealed record ImportPlan(
        string Key,
        bool Owned,
        string? OriginalContent,
        string? PreparedContent);

    private string InstalledImportKey(string pluginId) => $"@maieutics/installed-{pluginId}";

    private string InstalledImportValue(string target) =>
        "./" + Path.GetRelativePath(_pluginsRoot, target).Replace('\\', '/');

    private static string JsrImportKey(string packageName) =>
        "@maieutics/jsr-" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(packageName));

    private static string LegacyJsrImportKey(string packageName) =>
        "@maieutics/jsr-" + SanitizeId(packageName);

    private ImportPlan PrepareImport(string key, string value, bool previouslyOwned)
    {
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        string? original = null;
        JsonObject root;
        if (File.Exists(denoJsonPath))
        {
            try
            {
                original = File.ReadAllText(denoJsonPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new PluginInstallException(
                    $"The plugins deno.json could not be read: {exception.Message}");
            }

            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(original);
            }
            catch (JsonException exception)
            {
                throw new PluginInstallException($"The plugins deno.json is invalid: {exception.Message}");
            }

            if (parsed is not JsonObject parsedObject)
                throw new PluginInstallException("The plugins deno.json must contain a JSON object.");
            root = parsedObject;
        }
        else
        {
            root = new JsonObject();
        }

        JsonObject imports;
        if (!root.TryGetPropertyValue("imports", out var importsNode))
        {
            imports = new JsonObject();
            root["imports"] = imports;
        }
        else if (importsNode is JsonObject existingImports)
        {
            imports = existingImports;
        }
        else
        {
            throw new PluginInstallException("The plugins deno.json 'imports' must be a JSON object.");
        }

        if (imports.TryGetPropertyValue(key, out var existingNode))
        {
            var sameValue = existingNode is JsonValue existingValue &&
                            existingValue.TryGetValue<string>(out var existingText) &&
                            string.Equals(existingText, value, StringComparison.Ordinal);
            if (!sameValue)
                throw new PluginInstallException(
                    $"The plugin import key '{key}' is already owned by a different import.");
            return new ImportPlan(key, previouslyOwned, original, null);
        }

        imports[key] = value;
        return new ImportPlan(
            key,
            Owned: true,
            original,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void ApplyImportPlan(ImportPlan plan)
    {
        if (plan.PreparedContent is null) return;
        try
        {
            WriteAtomicFile(Path.Combine(_pluginsRoot, "deno.json"), plan.PreparedContent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallException(
                $"The plugins deno.json could not be written: {exception.Message}", exception);
        }
    }

    private void RollbackImportPlan(ImportPlan plan)
    {
        if (plan.PreparedContent is null) return;
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        try
        {
            if (!File.Exists(denoJsonPath)) return;
            var current = File.ReadAllText(denoJsonPath);
            if (!string.Equals(current, plan.PreparedContent, StringComparison.Ordinal)) return;
            if (plan.OriginalContent is null)
                File.Delete(denoJsonPath);
            else
                WriteAtomicFile(denoJsonPath, plan.OriginalContent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private ImportPlan PrepareImportRemoval(
        CompatibilityLockedPlugin removed,
        bool isRegistry,
        string pluginId,
        string target)
    {
        if (removed.ImportOwned == false) return new ImportPlan(string.Empty, false, null, null);
        var keys = new List<string>();
        if (!string.IsNullOrEmpty(removed.ImportKey))
        {
            keys.Add(removed.ImportKey);
        }
        else if (isRegistry)
        {
            if (ParseSource(removed.SourceUri, null).JsrPackageName is { } packageName)
            {
                keys.Add(JsrImportKey(packageName));
                keys.Add(LegacyJsrImportKey(packageName));
            }
        }
        else
        {
            keys.Add(InstalledImportKey(pluginId));
        }

        if (keys.Count == 0) return new ImportPlan(string.Empty, false, null, null);
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        if (!File.Exists(denoJsonPath)) return new ImportPlan(string.Empty, false, null, null);
        string original;
        try
        {
            original = File.ReadAllText(denoJsonPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallException(
                $"The plugins deno.json could not be read: {exception.Message}", exception);
        }

        JsonObject root;
        try
        {
            root = JsonNode.Parse(original) as JsonObject ??
                   throw new PluginInstallException("The plugins deno.json must contain a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new PluginInstallException($"The plugins deno.json is invalid: {exception.Message}", exception);
        }

        if (!root.TryGetPropertyValue("imports", out var importsNode))
            return new ImportPlan(string.Empty, false, null, null);
        if (importsNode is not JsonObject imports)
            throw new PluginInstallException("The plugins deno.json 'imports' must be a JSON object.");

        var expectedValue = isRegistry ? removed.SourceUri : InstalledImportValue(target);
        var changed = false;
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (!imports.TryGetPropertyValue(key, out var value) ||
                value is not JsonValue scalar ||
                !scalar.TryGetValue<string>(out var text) ||
                !string.Equals(text, expectedValue, StringComparison.Ordinal))
                continue;
            imports.Remove(key);
            changed = true;
        }

        if (!changed) return new ImportPlan(string.Empty, false, null, null);
        return new ImportPlan(
            keys[0],
            Owned: true,
            original,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string SourceIdentity(SourceSpec spec)
    {
        if (spec.Kind == "local" &&
            Uri.TryCreate(spec.SourceUri, UriKind.Absolute, out var localUri))
            return SanitizeId(Path.GetFileName(Path.TrimEndingDirectorySeparator(localUri.LocalPath)));
        var uriText = spec.SourceUri.TrimEnd('/');
        var segments = uriText.Split('/');
        var lastSegment = segments[^1];
        if (lastSegment.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            lastSegment = lastSegment[..^4];
        if (lastSegment.Contains(':')) lastSegment = lastSegment[(lastSegment.LastIndexOf(':') + 1)..];
        return SanitizeId(lastSegment);
    }

    private static string SanitizeId(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var character in raw)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
                builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
        }

        var result = builder.ToString().Trim('-', '.');
        return result.Length == 0 ? "plugin" : result;
    }

    private string ManagedDirectory(string pluginId) => Path.Combine(_pluginsRoot, "installed", pluginId);

    private static string ComputeContentHash(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var root = Path.GetFullPath(directory);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(root, path).Replace('\\', '/'), StringComparer.Ordinal);
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal)) continue;
            hash.AppendData(Encoding.UTF8.GetBytes(relative));
            hash.AppendData([0]);
            hash.AppendData(File.ReadAllBytes(file));
            hash.AppendData([0]);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string DescribeDiff(
        IReadOnlyList<PluginDeclarationReviewItem> previous,
        IReadOnlyList<PluginDeclarationReviewItem> current)
    {
        string Key(PluginDeclarationReviewItem item) => $"{item.Kind}\n{item.Name}\n{item.Value}";
        var oldSet = previous.Select(Key).ToHashSet(StringComparer.Ordinal);
        var newSet = current.Select(Key).ToHashSet(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (var item in current.Where(item => !oldSet.Contains(Key(item))))
            lines.Add($"+ {item.Kind} {item.Name}{(item.Value is { Length: > 0 } value ? " — " + value : string.Empty)}");
        foreach (var item in previous.Where(item => !newSet.Contains(Key(item))))
            lines.Add($"- {item.Kind} {item.Name}{(item.Value is { Length: > 0 } value ? " — " + value : string.Empty)}");
        return lines.Count == 0 ? string.Empty : string.Join('\n', lines);
    }

    private static void CopyDirectory(string source, string destination)
    {
        var sourceRoot = Path.GetFullPath(source);
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, directory);
            if (relative == ".git" || relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, file);
            if (relative == ".git" || relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void RestoreMovedDirectory(string target, string backup)
    {
        if (!Directory.Exists(backup)) return;
        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(backup, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void RestorePreviousDirectory(string target, string backup, bool hadOld)
    {
        if (!hadOld)
        {
            TryDeleteDirectory(target);
            return;
        }

        if (!Directory.Exists(backup)) return;
        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(backup, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Truncate(string text, int maximum) =>
        text.Length <= maximum ? text : text[..maximum] + "…";
}

internal sealed class PluginInstallException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed record PluginCliInvocation(
    string Command,
    IReadOnlyList<string> Positionals,
    IReadOnlyList<string> ConfigurationArguments,
    string? Reference,
    int ReferenceCount = 0)
{
    internal static PluginCliInvocation Parse(IReadOnlyList<string> args)
    {
        var positionals = new List<string>();
        var configurationArguments = new List<string>();
        string? reference = null;
        var referenceCount = 0;
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (Maieutics.Configuration.MaieuticsConfigurationSources.IsCommandLineOption(argument))
            {
                configurationArguments.Add(argument);
                if (!argument.Contains('='))
                {
                    if (index + 1 >= args.Count ||
                        args[index + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new PluginInstallException($"The option '{argument}' requires a value.");
                    configurationArguments.Add(args[++index]);
                }

                continue;
            }

            if (argument == "--ref")
            {
                if (index + 1 >= args.Count ||
                    args[index + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new PluginInstallException("The option '--ref' requires a value.");
                reference = args[++index];
                referenceCount++;
                continue;
            }

            if (argument.StartsWith("--ref=", StringComparison.Ordinal))
            {
                reference = argument["--ref=".Length..];
                referenceCount++;
                continue;
            }

            positionals.Add(argument);
        }

        var command = positionals.Count > 0 ? positionals[0] : string.Empty;
        var commandArgs = positionals.Count > 1 ? positionals.Skip(1).ToArray() : [];
        return new PluginCliInvocation(command, commandArgs, configurationArguments, reference, referenceCount);
    }

    internal string? Validate()
    {
        if (ReferenceCount > 1)
            return "The option '--ref' may be specified only once.";
        if (ReferenceCount == 1 && string.IsNullOrWhiteSpace(Reference))
            return "The option '--ref' requires a value.";
        switch (Command)
        {
            case "install":
                if (Positionals.Count != 1)
                    return "The 'install' command requires exactly one plugin source.";
                return null;
            case "update":
                if (Positionals.Count > 1)
                    return "The 'update' command accepts at most one plugin id.";
                if (ReferenceCount > 0)
                    return "The option '--ref' is only valid for the 'install' command.";
                return null;
            case "remove":
                if (Positionals.Count != 1)
                    return "The 'remove' command requires exactly one plugin id.";
                if (ReferenceCount > 0)
                    return "The option '--ref' is only valid for the 'install' command.";
                return null;
            default:
                return null;
        }
    }
}

internal static class PluginCli
{
    private const string Usage =
        "Usage: maieutics plugin <install <source> [--ref <ref>] | update [id] | remove <id>> [--config <path>]";

    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        PluginCliInvocation invocation;
        try
        {
            invocation = PluginCliInvocation.Parse(args);
        }
        catch (PluginInstallException exception)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (invocation.Command.Length == 0 || invocation.Command is "help" or "--help" or "-h")
        {
            Console.Out.WriteLine(Usage);
            return invocation.Command.Length == 0 ? 2 : 0;
        }

        if (invocation.Command is not ("install" or "update" or "remove"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (invocation.Validate() is { } validationError)
        {
            Console.Error.WriteLine(validationError);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var pluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT") is
        { Length: > 0 } configuredPluginsRoot
            ? Path.GetFullPath(configuredPluginsRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Maieutics",
                "plugins");
        var applicationPaths = ApplicationPaths.Resolve();
        var approvalsPath = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS") is
        { Length: > 0 } configuredApprovals
            ? Path.GetFullPath(configuredApprovals)
            : applicationPaths.PluginApprovalsPath;
        var lockPath = Path.Combine(applicationPaths.DataRoot, "plugins.lock.json");
        var manifestVariables = PluginManifestVariables.CreateTable(pluginsRoot, applicationPaths);
        MaieuticsCompatibilityOptions compatibilityOptions;
        try
        {
            compatibilityOptions = Maieutics.Configuration.MaieuticsCompatibilityConfiguration.Resolve(
                invocation.ConfigurationArguments,
                AppContext.BaseDirectory,
                Directory.GetCurrentDirectory(),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or FormatException or
                InvalidDataException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine(
                $"The Maieutics compatibility configuration could not be loaded: {exception.Message}");
            return 1;
        }

        var manager = new PluginInstallationManager(
            pluginsRoot, lockPath, approvalsPath,
            compatibilityOptions: compatibilityOptions,
            manifestVariables: manifestVariables);
        try
        {
            switch (invocation.Command)
            {
                case "install" when invocation.Positionals.Count >= 1:
                {
                    var result = await manager.InstallAsync(
                        invocation.Positionals[0], invocation.Reference, cancellationToken).ConfigureAwait(false);
                    Console.Out.WriteLine(result.Message);
                    return 0;
                }
                case "update" when invocation.Positionals.Count <= 1:
                {
                    var results = await manager.UpdateAsync(
                        invocation.Positionals.Count == 1 ? invocation.Positionals[0] : null,
                        cancellationToken).ConfigureAwait(false);
                    foreach (var result in results)
                    {
                        Console.Out.WriteLine(result.Message);
                        if (!string.IsNullOrEmpty(result.DeclarationDiff))
                            Console.Out.WriteLine(result.DeclarationDiff);
                    }

                    return 0;
                }
                case "remove" when invocation.Positionals.Count == 1:
                {
                    var result = manager.Remove(invocation.Positionals[0], cancellationToken);
                    Console.Out.WriteLine(result.Message);
                    return result.Removed ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (PluginInstallException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }
}
