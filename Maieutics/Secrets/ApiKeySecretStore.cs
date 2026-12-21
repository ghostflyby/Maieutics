using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>
///     Stores and resolves API provider keys in the host <see cref="ISecretStore" /> under the
///     <c>api-key</c> namespace so <c>maieutics.json</c> never has to hold plaintext secrets.
/// </summary>
internal sealed class ApiKeySecretStore
{
    internal const string SecretNamespace = "api-key";

    private readonly ISecretStore _secrets;

    internal ApiKeySecretStore(ISecretStore secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    }

    internal string StorageBackendWireName => _secrets.BackendWireName;

    internal bool IsNativeProtected => _secrets.IsNativeProtected;

    internal static string NormalizeSecretName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalized = name.Trim().ToLowerInvariant();
        SecretKey.ValidateSegment(normalized, nameof(name));
        return normalized;
    }

    /// <summary>
    ///     Resolves a stored API key synchronously for configuration binding. Reads directly from
    ///     the secret store on the thread pool to avoid blocking a synchronization context and to
    ///     reflect updates made by other processes immediately.
    /// </summary>
    internal string? TryGet(string secretName)
    {
        var normalized = NormalizeSecretName(secretName);
        var key = new SecretKey(SecretNamespace, normalized);
        var bytes = Task.Run(() => _secrets.TryGetAsync(key, CancellationToken.None).AsTask())
            .GetAwaiter()
            .GetResult();
        return DecodeSecret(bytes);
    }

    internal async ValueTask<string?> TryGetAsync(string secretName, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeSecretName(secretName);
        var key = new SecretKey(SecretNamespace, normalized);
        var bytes = await _secrets.TryGetAsync(key, cancellationToken).ConfigureAwait(false);
        return DecodeSecret(bytes);
    }

    internal async ValueTask<bool> HasSecretAsync(string secretName, CancellationToken cancellationToken = default)
    {
        var value = await TryGetAsync(secretName, cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(value);
    }

    internal async ValueTask SetAsync(string secretName, string apiKey, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeSecretName(secretName);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var trimmed = apiKey.Trim();
        var key = new SecretKey(SecretNamespace, normalized);
        var bytes = Encoding.UTF8.GetBytes(trimmed);
        try
        {
            await _secrets.SetAsync(key, bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal async ValueTask<bool> DeleteAsync(string secretName, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeSecretName(secretName);
        var key = new SecretKey(SecretNamespace, normalized);
        return await _secrets.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private static string? DecodeSecret(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(bytes).Trim();
            return decoded.Length == 0 ? null : decoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
