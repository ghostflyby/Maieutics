using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Execution;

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

    internal PluginInstallationManager(
        string pluginsRoot,
        string lockFilePath,
        string pluginApprovalsPath,
        TimeProvider? timeProvider = null,
        Func<string, string, string?, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? runProcess = null,
        MaieuticsCompatibilityOptions? compatibilityOptions = null)
    {
        _pluginsRoot = Path.GetFullPath(pluginsRoot);
        _lockFilePath = Path.GetFullPath(lockFilePath);
        _pluginApprovalsPath = Path.GetFullPath(pluginApprovalsPath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runProcess = runProcess ?? RunProcessAsync;
        _compatibilityOptions = compatibilityOptions ?? new MaieuticsCompatibilityOptions();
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
        EnsurePluginsRoot();
        var spec = ParseSource(source, pinnedRef);
        if (spec.Kind == "jsr")
            return InstallJsr(spec);
        var stagingParent = Path.Combine(_pluginsRoot, ".installing");
        Directory.CreateDirectory(stagingParent);
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        try
        {
            var lockFile = LoadLockFile(strict: true);
            var resolved = await FetchAsync(spec, staging, cancellationToken).ConfigureAwait(false);
            if (!CompatibilityPluginAdapters.TryLoad(
                    staging,
                    variables: null,
                    _compatibilityOptions,
                    allowStandalone: true,
                    out _,
                    out var descriptor,
                    out var error,
                    identityHint: SourceIdentity(spec)) || descriptor is null)
                throw new PluginInstallException($"The source is not a Maieutics or compatible plugin: {error}");
            if (lockFile.Plugins.ContainsKey(descriptor.Id))
                throw new PluginInstallException(
                    $"Plugin '{descriptor.Id}' is already installed; use 'maieutics plugin update {descriptor.Id}'.");

            var target = ManagedDirectory(descriptor.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Directory.Exists(target) || File.Exists(target))
                throw new PluginInstallException(
                    $"Managed plugin directory for '{descriptor.Id}' already exists; remove it manually or use update.");
            Directory.Move(staging, target);
            staging = string.Empty;
            if (!CompatibilityPluginAdapters.TryLoad(
                    target, null, _compatibilityOptions, allowStandalone: true,
                    out _, out var installedDescriptor, out var installedError) || installedDescriptor is null)
            {
                TryDeleteDirectory(target);
                throw new PluginInstallException($"The installed plugin could not be loaded: {installedError}");
            }

            var fingerprint = PluginDeclarationFingerprint.Compute(installedDescriptor);
            AddImport(target);
            var hash = ComputeContentHash(target);
            lockFile.Plugins[descriptor.Id] = new CompatibilityLockedPlugin(
                descriptor.Id,
                spec.SourceUri,
                spec.PinnedRef,
                resolved.Commit,
                hash,
                installedDescriptor.CompatibilityFormat ?? "native",
                _timeProvider.GetUtcNow());
            SaveLockFile(lockFile);
            return new PluginInstallResult(
                descriptor.Id,
                $"Installed plugin '{descriptor.Id}' ({installedDescriptor.CompatibilityFormat ?? "native"}). " +
                "Approve its declaration with %plugin approve before it becomes active.",
                Fingerprint: fingerprint);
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
        var sanitized = SanitizeId(packageName);
        var id = packageName;
        var lockFile = LoadLockFile();
        if (lockFile.Plugins.ContainsKey(id))
            throw new PluginInstallException($"Plugin '{id}' is already installed; use 'maieutics plugin update {id}'.");
        SetRootImport($"@maieutics/jsr-{sanitized}", spec.SourceUri);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(spec.SourceUri)));
        lockFile.Plugins[id] = new CompatibilityLockedPlugin(
            id,
            spec.SourceUri,
            version,
            null,
            hash,
            "registry",
            _timeProvider.GetUtcNow());
        SaveLockFile(lockFile);
        return new PluginInstallResult(
            id,
            $"Installed JSR plugin '{spec.SourceUri}'. The Deno toolchain resolves it on next host start; " +
            "approve its declaration with %plugin approve before it becomes active.");
    }

    internal async Task<IReadOnlyList<PluginInstallResult>> UpdateAsync(string? pluginId, CancellationToken cancellationToken)
    {
        var lockFile = LoadLockFile(strict: true);
        var ids = pluginId is null
            ? lockFile.Plugins.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray()
            : [pluginId];
        var results = new List<PluginInstallResult>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!lockFile.Plugins.TryGetValue(id, out var oldEntry))
                throw new PluginInstallException($"No installed plugin matches '{id}'.");
            if (string.Equals(oldEntry.CompatibilityFormat, "registry", StringComparison.Ordinal) ||
                oldEntry.SourceUri.StartsWith("jsr:", StringComparison.Ordinal))
                throw new PluginInstallException(
                    $"Plugin '{id}' is a registry plugin pinned by exact version; install a new version explicitly.");
            results.Add(await UpdateOneAsync(lockFile, oldEntry, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<PluginInstallResult> UpdateOneAsync(
        CompatibilityPluginLockFile lockFile,
        CompatibilityLockedPlugin oldEntry,
        CancellationToken cancellationToken)
    {
        var target = ManagedDirectory(oldEntry.PluginId);
        PluginDescriptor? oldDescriptor = null;
        string? oldFingerprint = null;
        PluginDeclarationReviewItem[] oldItems = [];
        if (Directory.Exists(target) &&
            CompatibilityPluginAdapters.TryLoad(
                target, null, _compatibilityOptions, allowStandalone: true,
                out _, out oldDescriptor, out _) && oldDescriptor is not null)
        {
            oldFingerprint = PluginDeclarationFingerprint.Compute(oldDescriptor);
            oldItems = PluginDeclarationFingerprint.Describe(oldDescriptor);
        }

        var spec = SourceFromLockedEntry(oldEntry);
        var stagingParent = Path.Combine(_pluginsRoot, ".installing");
        Directory.CreateDirectory(stagingParent);
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(stagingParent, Guid.NewGuid().ToString("N") + ".backup");
        try
        {
            var resolved = await FetchAsync(spec, staging, cancellationToken).ConfigureAwait(false);
            if (!CompatibilityPluginAdapters.TryLoad(
                    staging, null, _compatibilityOptions, allowStandalone: true,
                    out _, out var newDescriptor, out var error,
                    identityHint: oldEntry.PluginId) || newDescriptor is null)
                throw new PluginInstallException($"The updated source is not a valid plugin: {error}");
            if (!string.Equals(newDescriptor.Id, oldEntry.PluginId, StringComparison.Ordinal))
                throw new PluginInstallException(
                    $"The updated source changed plugin id from '{oldEntry.PluginId}' to '{newDescriptor.Id}'.");
            var newHash = ComputeContentHash(staging);
            if (string.Equals(newHash, oldEntry.ContentHash, StringComparison.Ordinal) &&
                string.Equals(resolved.Commit, oldEntry.ResolvedCommit, StringComparison.Ordinal) &&
                string.Equals(spec.PinnedRef, oldEntry.PinnedRef, StringComparison.Ordinal))
            {
                return new PluginInstallResult(
                    oldEntry.PluginId,
                    $"Plugin '{oldEntry.PluginId}' is already up to date.",
                    Fingerprint: oldFingerprint,
                    Changed: false);
            }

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
                if (hadOld && Directory.Exists(backup) && !Directory.Exists(target))
                    Directory.Move(backup, target);
                throw;
            }

            AddImport(target);
            if (!CompatibilityPluginAdapters.TryLoad(
                    target, null, _compatibilityOptions, allowStandalone: true,
                    out _, out var installedDescriptor, out var installedError) || installedDescriptor is null)
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                if (hadOld && Directory.Exists(backup)) Directory.Move(backup, target);
                throw new PluginInstallException($"The updated plugin could not be loaded: {installedError}");
            }

            var newFingerprint = PluginDeclarationFingerprint.Compute(installedDescriptor);
            var diff = DescribeDiff(oldItems, PluginDeclarationFingerprint.Describe(installedDescriptor));
            lockFile.Plugins[oldEntry.PluginId] = new CompatibilityLockedPlugin(
                oldEntry.PluginId,
                spec.SourceUri,
                spec.PinnedRef,
                resolved.Commit,
                newHash,
                installedDescriptor.CompatibilityFormat ?? "native",
                _timeProvider.GetUtcNow());
            SaveLockFile(lockFile);
            var changed = !string.Equals(oldFingerprint, newFingerprint, StringComparison.Ordinal);
            var message = changed
                ? $"Updated plugin '{oldEntry.PluginId}'. Declarations changed; it is pending approval until re-approved with %plugin approve {oldEntry.PluginId}."
                : $"Updated plugin '{oldEntry.PluginId}'. Declarations are unchanged; existing approval remains valid.";
            return new PluginInstallResult(oldEntry.PluginId, message, diff, newFingerprint, true);
        }
        finally
        {
            if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging))
                TryDeleteDirectory(staging);
            if (Directory.Exists(backup)) TryDeleteDirectory(backup);
        }
    }

    internal PluginRemoveResult Remove(string pluginId)
    {
        var lockFile = LoadLockFile(strict: true);
        if (!lockFile.Plugins.Remove(pluginId, out var removed))
            return new PluginRemoveResult(pluginId, $"No installed plugin matches '{pluginId}'.", false);
        var target = ManagedDirectory(pluginId);
        var identity = PluginModuleIdentity.ForLocalDirectory(target);
        var isRegistry = !string.IsNullOrEmpty(removed.SourceUri) &&
                         removed.SourceUri.StartsWith("jsr:", StringComparison.Ordinal);
        if (!isRegistry) TryDeleteDirectory(target);
        if (isRegistry) RemoveImportValue(removed.SourceUri);
        else RemoveImport(target);
        if (_lockFilePath.Length > 0)
        {
            try
            {
                var approvals = PluginApprovalStore.Load(_pluginApprovalsPath, out _);
                if (approvals.IsUsable) approvals.Remove(identity);
                if (!string.IsNullOrEmpty(removed.SourceUri) && removed.SourceUri.StartsWith("jsr:", StringComparison.Ordinal))
                {
                    var spec = ParseSource(removed.SourceUri, null);
                    if (spec.JsrPackageName is { } package && spec.JsrVersion is { } version)
                        approvals.Remove(PluginModuleIdentity.ForJsr(package, version));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
        }

        SaveLockFile(lockFile);
        return new PluginRemoveResult(pluginId, $"Removed plugin '{pluginId}' and revoked its approval.", true);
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
        var directory = Path.GetDirectoryName(_lockFilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = _lockFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(
                lockFile, CompatibilityJsonContext.Default.CompatibilityPluginLockFile);
            File.WriteAllText(temporary, json);
            File.Move(temporary, _lockFilePath, overwrite: true);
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

    private void AddImport(string target)
    {
        var relative = "./" + Path.GetRelativePath(_pluginsRoot, target).Replace('\\', '/');
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(target));
        SetRootImport($"@maieutics/installed-{id}", relative);
    }

    private void SetRootImport(string key, string value)
    {
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        JsonObject root;
        try
        {
            root = File.Exists(denoJsonPath)
                ? JsonNode.Parse(File.ReadAllText(denoJsonPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            root = new JsonObject();
        }

        if (root["imports"] is not JsonObject imports)
        {
            imports = new JsonObject();
            root["imports"] = imports;
        }

        foreach (var existing in imports.Select(static pair => pair.Key).ToArray())
        {
            if (existing.StartsWith("@maieutics/installed-", StringComparison.Ordinal) &&
                imports[existing] is JsonValue existingValue &&
                existingValue.TryGetValue<string>(out var existingText) &&
                string.Equals(existingText, value, StringComparison.Ordinal))
                imports.Remove(existing);
        }

        imports[key] = value;
        File.WriteAllText(denoJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void RemoveImportValue(string valueToRemove)
    {
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        if (!File.Exists(denoJsonPath)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(denoJsonPath)) is not JsonObject root ||
                root["imports"] is not JsonObject imports) return;
            var changed = false;
            foreach (var property in imports.ToArray())
            {
                if (property.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                    string.Equals(text, valueToRemove, StringComparison.Ordinal))
                {
                    imports.Remove(property.Key);
                    changed = true;
                }
            }

            if (changed)
                File.WriteAllText(denoJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
        }
    }

    private void RemoveImport(string target)
    {
        var denoJsonPath = Path.Combine(_pluginsRoot, "deno.json");
        if (!File.Exists(denoJsonPath)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(denoJsonPath)) is not JsonObject root ||
                root["imports"] is not JsonObject imports) return;
            var relative = "./" + Path.GetRelativePath(_pluginsRoot, target).Replace('\\', '/');
            var changed = false;
            foreach (var property in imports.ToArray())
            {
                if (property.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                    (string.Equals(text, relative, StringComparison.Ordinal) ||
                     text.StartsWith("jsr:", StringComparison.Ordinal) &&
                     string.Equals(property.Key, "@maieutics/jsr-" + Path.GetFileName(target), StringComparison.Ordinal)))
                {
                    imports.Remove(property.Key);
                    changed = true;
                }
            }

            if (changed)
                File.WriteAllText(denoJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
        }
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

internal sealed class PluginInstallException(string message) : Exception(message);

internal static class PluginCli
{
    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            Console.Out.WriteLine(
                "Usage: maieutics plugin <install <source> [--ref <ref>] | update [id] | remove <id>>");
            return args.Length == 0 ? 2 : 0;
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
        var manager = new PluginInstallationManager(pluginsRoot, lockPath, approvalsPath);
        try
        {
            switch (args[0])
            {
                case "install" when args.Length >= 2:
                {
                    string? reference = null;
                    for (var index = 2; index < args.Length; index++)
                    {
                        if (args[index] == "--ref" && index + 1 < args.Length)
                            reference = args[++index];
                    }

                    var result = await manager.InstallAsync(args[1], reference, cancellationToken).ConfigureAwait(false);
                    Console.Out.WriteLine(result.Message);
                    return 0;
                }
                case "update":
                {
                    var results = await manager.UpdateAsync(args.Length >= 2 ? args[1] : null, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var result in results)
                    {
                        Console.Out.WriteLine(result.Message);
                        if (!string.IsNullOrEmpty(result.DeclarationDiff))
                            Console.Out.WriteLine(result.DeclarationDiff);
                    }

                    return 0;
                }
                case "remove" when args.Length >= 2:
                {
                    var result = manager.Remove(args[1]);
                    Console.Out.WriteLine(result.Message);
                    return result.Removed ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine(
                        "Usage: maieutics plugin <install <source> [--ref <ref>] | update [id] | remove <id>>");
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
