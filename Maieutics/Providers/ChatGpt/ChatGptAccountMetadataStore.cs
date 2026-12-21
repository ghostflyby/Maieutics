using System.Text.Json;
using Maieutics.Secrets;
using Microsoft.Extensions.Logging;

namespace Maieutics.Providers.ChatGpt;

/// <summary>
///     Persists non-secret ChatGPT account metadata under <c>DataRoot/credentials</c>. Reading
///     status and listing accounts never accesses the OS keychain.
/// </summary>
internal sealed class ChatGptAccountMetadataStore
{
    private const int CurrentVersion = 1;

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly ILogger? _logger;
    private Dictionary<string, ChatGptAccountRecord>? _cache;

    internal ChatGptAccountMetadataStore(string path, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _logger = logger;
    }

    internal IReadOnlyList<ChatGptAccountRecord> List()
    {
        lock (_gate)
        {
            return EnsureLoaded()
                .Values
                .OrderBy(static item => item.Account, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    internal ChatGptAccountRecord? TryGet(string account)
    {
        lock (_gate)
        {
            return EnsureLoaded().GetValueOrDefault(account);
        }
    }

    internal void Upsert(ChatGptAccountRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            var map = EnsureLoaded();
            map[record.Account] = record;
            SaveLocked(map);
        }
    }

    internal bool Remove(string account)
    {
        lock (_gate)
        {
            var map = EnsureLoaded();
            if (!map.Remove(account)) return false;
            SaveLocked(map);
            return true;
        }
    }

    private Dictionary<string, ChatGptAccountRecord> EnsureLoaded()
    {
        if (_cache is not null) return _cache;
        var loaded = new Dictionary<string, ChatGptAccountRecord>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(_path))
        {
            try
            {
                var bytes = File.ReadAllBytes(_path);
                var parsed = JsonSerializer.Deserialize(bytes, ChatGptJsonContext.Default.ChatGptAccountMetadataFile);
                if (parsed?.Accounts is { } accounts)
                {
                    foreach (var (key, value) in accounts)
                    {
                        if (!string.IsNullOrWhiteSpace(key) && value is not null)
                            loaded[key] = value with { Account = key };
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger?.LogWarning(exception, "Failed to read ChatGPT account metadata; starting with an empty index.");
            }
        }

        _cache = loaded;
        return loaded;
    }

    private void SaveLocked(Dictionary<string, ChatGptAccountRecord> map)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            RestrictedFileSecretStore.EnsureProtectedDirectory(directory);

        var file = new ChatGptAccountMetadataFile(CurrentVersion, new Dictionary<string, ChatGptAccountRecord>(map, StringComparer.OrdinalIgnoreCase));
        var payload = JsonSerializer.SerializeToUtf8Bytes(file, ChatGptJsonContext.Default.ChatGptAccountMetadataFile);
        RestrictedFileSecretStore.AtomicWriteProtectedFile(_path, payload);
    }
}
