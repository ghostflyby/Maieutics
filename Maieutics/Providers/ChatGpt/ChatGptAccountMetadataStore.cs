using System.Text.Json;
using Maieutics.Secrets;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.ChatGpt;

/// <summary>
///     Persists non-secret ChatGPT account metadata under <c>DataRoot/credentials</c>. Reading
///     status and listing accounts never accesses the OS keychain. Writes serialize across
///     processes with a sibling lock file and re-read before mutating so concurrent Maieutics
///     instances never overwrite each other's account entries.
/// </summary>
internal sealed class ChatGptAccountMetadataStore
{
    private const int CurrentVersion = 1;
    private static readonly TimeSpan DefaultLockAcquireTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly string _lockPath;
    private readonly TimeSpan _lockAcquireTimeout;
    private readonly ILogger? _logger;
    private readonly Action? _onCrossProcessLockContended;

    public ChatGptAccountMetadataStore(
        IChatGptAccountsPath accountsPath,
        ILogger<ChatGptAccountMetadataStore> logger)
        : this(accountsPath.ChatGptAccountsPath, logger)
    {
    }

    internal ChatGptAccountMetadataStore(
        string path,
        ILogger? logger = null,
        TimeSpan? lockAcquireTimeout = null,
        Action? onCrossProcessLockContended = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _lockPath = _path + ".lock";
        _lockAcquireTimeout = lockAcquireTimeout ?? DefaultLockAcquireTimeout;
        _logger = logger;
        _onCrossProcessLockContended = onCrossProcessLockContended;
    }

    internal IReadOnlyList<ChatGptAccountRecord> List()
    {
        lock (_gate)
        {
            return ReadCached()
                .Values
                .OrderBy(static item => item.Account, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    internal ChatGptAccountRecord? TryGet(string account)
    {
        var normalized = ChatGptAuthService.NormalizeAccount(account);
        lock (_gate)
        {
            return ReadCached().GetValueOrDefault(normalized);
        }
    }

    internal void Upsert(ChatGptAccountRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var fileLock = AcquireCrossProcessLock();
        UpsertWithHeldLock(record);
    }

    internal bool Remove(string account)
    {
        using var fileLock = AcquireCrossProcessLock();
        return RemoveWithHeldLock(account);
    }

    internal async Task<T> ExecuteWithCrossProcessLockAsync<T>(
        Func<LockedTransaction, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var fileLock = await AcquireCrossProcessLockAsync(cancellationToken).ConfigureAwait(false);
        return await action(new LockedTransaction(this)).ConfigureAwait(false);
    }

    private void UpsertWithHeldLock(ChatGptAccountRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var normalized = ChatGptAuthService.NormalizeAccount(record.Account);
        var normalizedRecord = record with { Account = normalized };
        lock (_gate)
        {
            var map = ReadFromDisk();
            map[normalized] = normalizedRecord;
            _cached = null;
            SaveLocked(map);
        }
    }

    private bool RemoveWithHeldLock(string account)
    {
        var normalized = ChatGptAuthService.NormalizeAccount(account);
        lock (_gate)
        {
            var map = ReadFromDisk();
            if (!map.Remove(normalized)) return false;

            _cached = null;
            SaveLocked(map);
            return true;
        }
    }

    private Dictionary<string, ChatGptAccountRecord>? _cached;
    private (long Modified, long Length) _stamp;

    private Dictionary<string, ChatGptAccountRecord> ReadCached()
    {
        var file = new FileInfo(_path);
        if (!file.Exists)
        {
            _cached = null;
            return new(StringComparer.OrdinalIgnoreCase);
        }
        var stamp = (file.LastWriteTimeUtc.Ticks, file.Length);
        if (_cached is not null && stamp == _stamp) return _cached;
        var (records, succeeded) = ReadFromDiskDetailed();
        if (succeeded)
        {
            _stamp = stamp;
            _cached = records;
        }
        else
        {
            _cached = null;
        }

        return records;
    }

    private Dictionary<string, ChatGptAccountRecord> ReadFromDisk() => ReadFromDiskDetailed().Records;

    private (Dictionary<string, ChatGptAccountRecord> Records, bool Succeeded) ReadFromDiskDetailed()
    {
        var loaded = new Dictionary<string, ChatGptAccountRecord>(StringComparer.OrdinalIgnoreCase);
        var succeeded = true;
        if (File.Exists(_path))
        {
            try
            {
                var bytes = ReadAllBytesShared(_path);
                if (bytes is null) return (loaded, true);
                var parsed = JsonSerializer.Deserialize(bytes, ChatGptJsonContext.Default.ChatGptAccountMetadataFile);
                if (parsed?.Accounts is { } accounts)
                {
                    foreach (var (key, value) in accounts)
                    {
                        if (string.IsNullOrWhiteSpace(key) || value is null) continue;
                        var normalized = key.Trim().ToLowerInvariant();
                        loaded[normalized] = value with { Account = normalized };
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                succeeded = false;
                _logger?.LogWarning(exception, "Failed to read ChatGPT account metadata; starting with an empty index.");
            }
        }

        return (loaded, succeeded);
    }

    private static byte[]? ReadAllBytesShared(string path)
    {
        const int maxAttempts = 5;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (
                OperatingSystem.IsWindows() &&
                attempt + 1 < maxAttempts &&
                exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(5 * (attempt + 1));
            }
        }
    }

    private void SaveLocked(Dictionary<string, ChatGptAccountRecord> map)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            RestrictedFileSecretStore.EnsureProtectedDirectory(directory);

        var file = new ChatGptAccountMetadataFile(
            CurrentVersion,
            new Dictionary<string, ChatGptAccountRecord>(map, StringComparer.OrdinalIgnoreCase));
        var payload = JsonSerializer.SerializeToUtf8Bytes(file, ChatGptJsonContext.Default.ChatGptAccountMetadataFile);
        RestrictedFileSecretStore.AtomicWriteProtectedFile(_path, payload);
    }

    private FileStream AcquireCrossProcessLock()
    {
        var directory = Path.GetDirectoryName(_lockPath);
        if (!string.IsNullOrEmpty(directory))
            RestrictedFileSecretStore.EnsureProtectedDirectory(directory);

        var deadline = DateTime.UtcNow + _lockAcquireTimeout;
        while (true)
        {
            try
            {
                return OpenExclusiveLockStream();
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                _onCrossProcessLockContended?.Invoke();
                Thread.Sleep(10);
            }
        }
    }

    private async Task<FileStream> AcquireCrossProcessLockAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_lockPath);
        if (!string.IsNullOrEmpty(directory))
            RestrictedFileSecretStore.EnsureProtectedDirectory(directory);

        var deadline = DateTime.UtcNow + _lockAcquireTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return OpenExclusiveLockStream();
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                _onCrossProcessLockContended?.Invoke();
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private FileStream OpenExclusiveLockStream()
    {
        var stream = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                stream.SafeFileHandle,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return stream;
    }

    internal sealed class LockedTransaction(ChatGptAccountMetadataStore owner)
    {
        internal ChatGptAccountRecord? TryGet(string account) => owner.TryGet(account);

        internal void Upsert(ChatGptAccountRecord record) => owner.UpsertWithHeldLock(record);

        internal bool Remove(string account) => owner.RemoveWithHeldLock(account);
    }
}
