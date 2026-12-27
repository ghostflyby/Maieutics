using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>
///     Restricted-permission file fallback for headless environments without an OS keyring
///     (for example Linux containers or SSH sessions without a D-Bus Secret Service). Each entry
///     is written atomically with mode 0600 inside a 0700 directory under <c>DataRoot/secrets</c>,
///     which is hidden from sandboxed child processes by <c>ProcessReadProtection</c>.
/// </summary>
internal sealed class RestrictedFileSecretStore : ISecretStore
{
    private readonly Lock _gate = new();
    private readonly string _rootDirectory;

    internal RestrictedFileSecretStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
    }

    public SecretStoreBackendKind Backend => SecretStoreBackendKind.RestrictedFile;

    public bool IsNativeProtected => false;

    public string BackendWireName => SecretStoreScope.BackendWireName(Backend);

    public ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        lock (_gate)
        {
            if (!File.Exists(path)) return ValueTask.FromResult<byte[]?>(null);
            try
            {
                return ValueTask.FromResult<byte[]?>(File.ReadAllBytes(path));
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.AccessDenied,
                    "Access to the restricted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to read the restricted secret file.",
                    exception);
            }
        }
    }

    public ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        lock (_gate)
        {
            try
            {
                EnsureProtectedDirectory(_rootDirectory);
                AtomicWriteProtectedFile(path, value.Span);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.AccessDenied,
                    "Access to write the restricted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to write the restricted secret file.",
                    exception);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        lock (_gate)
        {
            if (!File.Exists(path)) return ValueTask.FromResult(false);
            try
            {
                File.Delete(path);
                return ValueTask.FromResult(true);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.AccessDenied,
                    "Access to delete the restricted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to delete the restricted secret file.",
                    exception);
            }
        }
    }

    private string ResolvePath(SecretKey key)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{key.Namespace}\0{key.Name}"))).ToLowerInvariant();
        return Path.Combine(_rootDirectory, $"{hash}.secret");
    }

    internal static void EnsureProtectedDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    internal static void AtomicWriteProtectedFile(string destinationPath, ReadOnlySpan<byte> content)
    {
        var directory = Path.GetDirectoryName(destinationPath)
                        ?? throw new InvalidOperationException("Secret path has no parent directory.");
        var temporary = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        stream.SafeFileHandle,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            MoveWithWindowsRetry(temporary, destinationPath);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of abandoned staging file.
                }
            }
        }
    }

    private static void MoveWithWindowsRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 5;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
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
}
