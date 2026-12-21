using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>Identifies one secret entry inside an <see cref="ISecretStore" />.</summary>
internal readonly record struct SecretKey
{
    internal SecretKey(string @namespace, string name)
    {
        ValidateSegment(@namespace, nameof(@namespace));
        ValidateSegment(name, nameof(name));
        Namespace = @namespace;
        Name = name;
    }

    internal string Namespace { get; }

    internal string Name { get; }

    internal static void ValidateSegment(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.Length > 64 ||
            !char.IsAsciiLetterOrDigit(value[0]) ||
            value.AsSpan(1).ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"))
        {
            throw new ArgumentException(
                $"Secret key {paramName} must match [A-Za-z0-9][A-Za-z0-9._-]{{0,63}}.",
                paramName);
        }
    }
}

/// <summary>Identifies the backing storage mechanism used by an <see cref="ISecretStore" />.</summary>
internal enum SecretStoreBackendKind
{
    MacOsKeychain,
    WindowsDpapi,
    LinuxSecretService,
    RestrictedFile,
    InMemory
}

/// <summary>Typed failure categories for secret-store operations.</summary>
internal enum SecretStoreFailureKind
{
    Unavailable,
    AccessDenied,
    Corrupted,
    IoError
}

/// <summary>Thrown when a secret store cannot read, write, or delete a secret. Never carries secret values.</summary>
internal sealed class SecretStoreException(
    SecretStoreFailureKind kind,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    internal SecretStoreFailureKind Kind { get; } = kind;
}

/// <summary>
///     Platform-native secret persistence boundary. Stores sensitive payloads (such as OAuth
///     tokens) isolated from configuration files, logs, and sandboxed child processes.
/// </summary>
internal interface ISecretStore
{
    SecretStoreBackendKind Backend { get; }

    bool IsNativeProtected { get; }

    string BackendWireName { get; }

    ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default);

    ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default);

    ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default);
}

/// <summary>Derives a deterministic scope prefix so custom data roots and tests never collide
/// with the user's default platform keychain entries.</summary>
internal static class SecretStoreScope
{
    internal const string DefaultPrefix = "ai.maieutics";

    internal static string ForDataRoot(string dataRoot, bool isCustomDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        if (!isCustomDataRoot) return DefaultPrefix;

        var normalized = Path.GetFullPath(dataRoot);
        if (OperatingSystem.IsWindows()) normalized = normalized.ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        return $"{DefaultPrefix}.{hash}";
    }

    internal static string BackendWireName(SecretStoreBackendKind kind) => kind switch
    {
        SecretStoreBackendKind.MacOsKeychain => "macos-keychain",
        SecretStoreBackendKind.WindowsDpapi => "windows-dpapi",
        SecretStoreBackendKind.LinuxSecretService => "linux-secret-service",
        SecretStoreBackendKind.RestrictedFile => "restricted-file",
        SecretStoreBackendKind.InMemory => "in-memory",
        _ => "unknown"
    };
}
