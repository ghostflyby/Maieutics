using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Maieutics.Secrets;

/// <summary>Creates the platform-native <see cref="ISecretStore" /> for the host process.</summary>
internal static class SecretStoreFactory
{
    internal static ISecretStore Create(
        IDataRootPath dataRoot,
        ISecretsRootPath secretsRoot,
        bool isCustomDataRoot,
        MaieuticsSecretsOptions options,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(secretsRoot);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var scope = SecretStoreScope.ForDataRoot(dataRoot.DataRoot, isCustomDataRoot);
        var mode = options.NormalizedBackend;

        if (mode == "file")
        {
            return new RestrictedFileSecretStore(secretsRoot.SecretsRoot);
        }

        if (OperatingSystem.IsMacOS())
        {
            if (mode == "native" || !options.AllowFileFallback || MacOsKeychainSecretStore.IsAvailable())
                return new MacOsKeychainSecretStore(scope);

            logger?.LogWarning(
                "macOS Keychain is unavailable in this environment; falling back to mode-0600 secret storage under {SecretsRoot}.",
                secretsRoot.SecretsRoot);
            return new RestrictedFileSecretStore(secretsRoot.SecretsRoot);
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsDpapiSecretStore(secretsRoot.SecretsRoot, scope);
        }

        if (OperatingSystem.IsLinux())
        {
            if (LinuxSecretServiceStore.TryCreate(scope, out var linuxStore) && linuxStore is not null)
                return linuxStore;

            if (mode == "native" || !options.AllowFileFallback)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.Unavailable,
                    "Linux Secret Service (libsecret / D-Bus session) is not available and file fallback is disabled.");
            }

            logger?.LogWarning(
                "Linux Secret Service is unavailable; falling back to mode-0600 secret storage under {SecretsRoot}.",
                secretsRoot.SecretsRoot);
            return new RestrictedFileSecretStore(secretsRoot.SecretsRoot);
        }

        if (mode == "native" || !options.AllowFileFallback)
        {
            throw new SecretStoreException(
                SecretStoreFailureKind.Unavailable,
                "No platform-native secret store is available on this OS and file fallback is disabled.");
        }

        return new RestrictedFileSecretStore(secretsRoot.SecretsRoot);
    }
}

/// <summary>Thread-safe in-memory secret store for deterministic tests.</summary>
internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SecretKey, byte[]> _entries = new();

    public SecretStoreBackendKind Backend => SecretStoreBackendKind.InMemory;

    public bool IsNativeProtected => true;

    public string BackendWireName => SecretStoreScope.BackendWireName(Backend);

    public ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_entries.TryGetValue(key, out var bytes) ? bytes.ToArray() : null);
        }
    }

    public ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var previous))
                CryptographicOperations.ZeroMemory(previous);
            _entries[key] = value.ToArray();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_entries.Remove(key, out var previous)) return ValueTask.FromResult(false);
            CryptographicOperations.ZeroMemory(previous);
            return ValueTask.FromResult(true);
        }
    }
}
