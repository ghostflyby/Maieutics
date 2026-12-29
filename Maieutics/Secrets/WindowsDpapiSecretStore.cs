using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>
///     Windows DPAPI-backed secret store. Encrypts payloads using <c>CryptProtectData</c> in
///     CurrentUser scope with <c>CRYPTPROTECT_UI_FORBIDDEN</c> and per-key entropy, avoiding
///     Windows Credential Manager's 2560-byte blob limit while keeping ciphertext bound to the
///     local Windows user account.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsDpapiSecretStore : ISecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const uint SddlRevision1 = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;
    private const uint SeFileObject = 1;

    private readonly Lock _gate = new();
    private readonly string _rootDirectory;
    private readonly string _scopePrefix;

    internal WindowsDpapiSecretStore(string rootDirectory, string scopePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePrefix);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _scopePrefix = scopePrefix;
    }

    public SecretStoreBackendKind Backend => SecretStoreBackendKind.WindowsDpapi;

    public bool IsNativeProtected => true;

    public string BackendWireName => SecretStoreScope.BackendWireName(Backend);

    internal string ScopePrefix => _scopePrefix;

    public ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        lock (_gate)
        {
            if (!File.Exists(path)) return ValueTask.FromResult<byte[]?>(null);
            byte[] encrypted;
            try
            {
                encrypted = File.ReadAllBytes(path);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.AccessDenied,
                    "Access to the encrypted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to read the encrypted secret file.",
                    exception);
            }

            if (encrypted.Length == 0) return ValueTask.FromResult<byte[]?>([]);
            return ValueTask.FromResult<byte[]?>(Unprotect(encrypted, BuildEntropy(key)));
        }
    }

    public ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        lock (_gate)
        {
            var encrypted = Protect(value.Span, BuildEntropy(key));
            try
            {
                Directory.CreateDirectory(_rootDirectory);
                TryApplyOwnerOnlyAcl(_rootDirectory);
                RestrictedFileSecretStore.AtomicWriteProtectedFile(path, encrypted);
                TryApplyOwnerOnlyAcl(path);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.AccessDenied,
                    "Access to write the encrypted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to write the encrypted secret file.",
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
                    "Access to delete the encrypted secret file was denied.",
                    exception);
            }
            catch (IOException exception)
            {
                throw new SecretStoreException(
                    SecretStoreFailureKind.IoError,
                    "Failed to delete the encrypted secret file.",
                    exception);
            }
        }
    }

    private string ResolvePath(SecretKey key)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{_scopePrefix}\0{key.Namespace}\0{key.Name}"))).ToLowerInvariant();
        return Path.Combine(_rootDirectory, $"{hash}.dpapi");
    }

    private byte[] BuildEntropy(SecretKey key) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"dpapi:v1:{_scopePrefix}:{key.Namespace}:{key.Name}"));

    private static unsafe byte[] Protect(ReadOnlySpan<byte> plaintext, byte[] entropy)
    {
        var plainCopy = plaintext.ToArray();
        var output = default(DataBlob);
        try
        {
            fixed (byte* plainPtr = plainCopy)
            fixed (byte* entropyPtr = entropy)
            {
                var inputBlob = new DataBlob { Size = plainCopy.Length, Data = (IntPtr)plainPtr };
                var entropyBlob = new DataBlob { Size = entropy.Length, Data = (IntPtr)entropyPtr };
                if (!CryptProtectData(
                        ref inputBlob,
                        null,
                        ref entropyBlob,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out output))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new SecretStoreException(
                        SecretStoreFailureKind.Unavailable,
                        $"Windows DPAPI encryption failed (Win32 error {error}).");
                }

                var encrypted = new byte[output.Size];
                if (output.Size > 0) Marshal.Copy(output.Data, encrypted, 0, output.Size);
                return encrypted;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainCopy);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    private static unsafe byte[] Unprotect(byte[] encrypted, byte[] entropy)
    {
        var output = default(DataBlob);
        try
        {
            fixed (byte* encPtr = encrypted)
            fixed (byte* entropyPtr = entropy)
            {
                var inputBlob = new DataBlob { Size = encrypted.Length, Data = (IntPtr)encPtr };
                var entropyBlob = new DataBlob { Size = entropy.Length, Data = (IntPtr)entropyPtr };
                if (!CryptUnprotectData(
                        ref inputBlob,
                        IntPtr.Zero,
                        ref entropyBlob,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out output))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new SecretStoreException(
                        SecretStoreFailureKind.Corrupted,
                        $"Windows DPAPI decryption failed (Win32 error {error}).");
                }

                var decrypted = new byte[output.Size];
                if (output.Size > 0) Marshal.Copy(output.Data, decrypted, 0, output.Size);
                return decrypted;
            }
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                if (output.Size > 0)
                {
                    new Span<byte>((void*)output.Data, output.Size).Clear();
                }

                LocalFree(output.Data);
            }
        }
    }

    private static void TryApplyOwnerOnlyAcl(string path)
    {
        // Protected DACL granting full access only to Owner Rights (OW) and SYSTEM (SY).
        const string sddl = "D:P(A;OICI;FA;;;OW)(A;OICI;FA;;;SY)";
        var sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out sd, out _))
                return;
            if (!GetSecurityDescriptorDacl(sd, out var present, out var dacl, out _) || !present)
                return;
            _ = SetNamedSecurityInfoW(
                path,
                SeFileObject,
                DaclSecurityInformation | ProtectedDaclSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                dacl,
                IntPtr.Zero);
        }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob dataIn,
        [MarshalAs(UnmanagedType.LPWStr)] string? dataDescr,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescr,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorDacl(
        IntPtr securityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool daclPresent,
        out IntPtr dacl,
        [MarshalAs(UnmanagedType.Bool)] out bool daclDefaulted);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(
        string objectName,
        uint objectType,
        uint securityInfo,
        IntPtr sidOwner,
        IntPtr sidGroup,
        IntPtr dacl,
        IntPtr sacl);

    [LibraryImport("kernel32.dll")]
    private static partial void LocalFree(IntPtr handle);
}
