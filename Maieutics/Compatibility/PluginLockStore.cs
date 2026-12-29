using System.Text.Json;

namespace Maieutics.Compatibility;

/// <summary>
///     Single structured store encapsulating <c>plugins.lock.json</c> reads, atomic writes,
///     and cross-process write locking under <see cref="IPluginsLockPath" />.
/// </summary>
internal sealed class PluginLockStore
{
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockRetryInterval = TimeSpan.FromMilliseconds(25);

    private readonly string _path;
    private readonly TimeProvider _timeProvider;

    public PluginLockStore(IPluginsLockPath lockPath, TimeProvider? timeProvider = null)
        : this((lockPath ?? throw new ArgumentNullException(nameof(lockPath))).PluginsLockPath, timeProvider)
    {
    }

    internal PluginLockStore(string path, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = System.IO.Path.GetFullPath(path);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal string Path => _path;

    internal string WriteLockPath => _path + ".lock";

    internal CompatibilityPluginLockFile Load(bool strict = true)
    {
        if (!File.Exists(_path))
            return EmptyLockFile();
        try
        {
            var file = CompatibilityJson.Deserialize(
                File.ReadAllText(_path),
                CompatibilityJsonContext.Default.CompatibilityPluginLockFile);
            if (file is { Version: 1, Plugins: not null })
            {
                return new CompatibilityPluginLockFile(
                    1,
                    new Dictionary<string, CompatibilityLockedPlugin>(file.Plugins, StringComparer.Ordinal));
            }

            if (strict)
                throw new PluginInstallException(
                    $"The plugin lockfile '{_path}' has an unsupported format or version.");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            if (strict)
                throw new PluginInstallException(
                    $"The plugin lockfile '{_path}' could not be read: {exception.Message}");
        }

        return EmptyLockFile();
    }

    internal void Save(CompatibilityPluginLockFile lockFile)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        var json = JsonSerializer.Serialize(
            lockFile, CompatibilityJsonContext.Default.CompatibilityPluginLockFile);
        try
        {
            WriteAtomicFile(_path, json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallException(
                $"The plugin lockfile '{_path}' could not be written: {exception.Message}",
                exception);
        }
    }

    internal async ValueTask<IDisposable> AcquireWriteLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = WriteLockPath;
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

    internal IDisposable AcquireWriteLock(CancellationToken cancellationToken = default)
    {
        var lockPath = WriteLockPath;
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

    internal static CompatibilityPluginLockFile EmptyLockFile() =>
        new(1, new Dictionary<string, CompatibilityLockedPlugin>(StringComparer.Ordinal));

    private static bool IsLockContention(Exception exception) =>
        exception is IOException &&
        (exception.HResult & 0xFFFF) is 11 or 32 or 35;

    private static void EnsureLockDirectory(string lockPath)
    {
        var directory = System.IO.Path.GetDirectoryName(lockPath);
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

    private static void WriteAtomicFile(string path, string content)
    {
        var directory = System.IO.Path.GetDirectoryName(path);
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

    private sealed class WriteLock(FileStream stream) : IDisposable
    {
        public void Dispose() => stream.Dispose();
    }
}
