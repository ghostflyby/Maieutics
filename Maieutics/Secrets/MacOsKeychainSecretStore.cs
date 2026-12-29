using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>
///     macOS Keychain-backed secret store using Security.framework generic-password items in the
///     user's local login keychain. Uses NativeAOT-compatible <see cref="LibraryImportAttribute" />
///     bindings without Data Protection Keychain attributes that require a signed app bundle.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed partial class MacOsKeychainSecretStore : ISecretStore
{
    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const int ErrSecSuccess = 0;
    private const int ErrSecAuthFailed = -25293;
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;
    private const int ErrSecInteractionNotAllowed = -25308;
    private const int ErrSecUserCanceled = -128;

    private const uint KcfStringEncodingUtf8 = 0x08000100;

    private static readonly Lazy<KeychainSymbols> Symbols = new(LoadSymbols);

    private readonly Lock _gate = new();
    private readonly string _scopePrefix;

    internal MacOsKeychainSecretStore(string scopePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePrefix);
        _scopePrefix = scopePrefix;
    }

    public SecretStoreBackendKind Backend => SecretStoreBackendKind.MacOsKeychain;

    public bool IsNativeProtected => true;

    public string BackendWireName => SecretStoreScope.BackendWireName(Backend);

    internal string ScopePrefix => _scopePrefix;

    /// <summary>Performs a non-destructive lookup probe to confirm SecurityServer is reachable
    /// (for example, not blocked by a headless SSH session or Seatbelt sandbox).</summary>
    internal static bool IsAvailable()
    {
        try
        {
            var symbols = Symbols.Value;
            var serviceRef = CreateCfString("ai.maieutics.availability-probe");
            var accountRef = CreateCfString("probe");
            var query = IntPtr.Zero;
            var result = IntPtr.Zero;
            try
            {
                query = CreateDictionary(
                    symbols,
                    [symbols.SecClass, symbols.SecAttrService, symbols.SecAttrAccount, symbols.SecMatchLimit],
                    [symbols.SecClassGenericPassword, serviceRef, accountRef, symbols.SecMatchLimitOne]);
                var status = SecItemCopyMatching(query, out result);
                return status is ErrSecItemNotFound or ErrSecSuccess;
            }
            finally
            {
                Release(result);
                Release(query);
                Release(accountRef);
                Release(serviceRef);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    public ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var symbols = Symbols.Value;
        var service = FormatService(key);

        lock (_gate)
        {
            var serviceRef = CreateCfString(service);
            var accountRef = CreateCfString(key.Name);
            var query = IntPtr.Zero;
            var result = IntPtr.Zero;
            try
            {
                query = CreateDictionary(
                    symbols,
                    [symbols.SecClass, symbols.SecAttrService, symbols.SecAttrAccount, symbols.SecReturnData, symbols.SecMatchLimit],
                    [symbols.SecClassGenericPassword, serviceRef, accountRef, symbols.CfBooleanTrue, symbols.SecMatchLimitOne]);

                var status = SecItemCopyMatching(query, out result);
                if (status == ErrSecItemNotFound) return ValueTask.FromResult<byte[]?>(null);
                if (status != ErrSecSuccess) throw TranslateStatus("read", status);
                if (result == IntPtr.Zero) return ValueTask.FromResult<byte[]?>(null);

                var length = CFDataGetLength(result);
                if (length <= 0) return ValueTask.FromResult<byte[]?>([]);
                var pointer = CFDataGetBytePtr(result);
                var bytes = new byte[length];
                Marshal.Copy(pointer, bytes, 0, checked((int)length));
                return ValueTask.FromResult<byte[]?>(bytes);
            }
            finally
            {
                Release(result);
                Release(query);
                Release(accountRef);
                Release(serviceRef);
            }
        }
    }

    public ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var symbols = Symbols.Value;
        var service = FormatService(key);

        lock (_gate)
        {
            var serviceRef = CreateCfString(service);
            var accountRef = CreateCfString(key.Name);
            var dataRef = CreateCfData(value.Span);
            var addQuery = IntPtr.Zero;
            var updateQuery = IntPtr.Zero;
            var updateAttrs = IntPtr.Zero;
            try
            {
                addQuery = CreateDictionary(
                    symbols,
                    [
                        symbols.SecClass,
                        symbols.SecAttrService,
                        symbols.SecAttrAccount,
                        symbols.SecValueData
                    ],
                    [
                        symbols.SecClassGenericPassword,
                        serviceRef,
                        accountRef,
                        dataRef
                    ]);

                var status = SecItemAdd(addQuery, IntPtr.Zero);
                if (status == ErrSecDuplicateItem)
                {
                    updateQuery = CreateDictionary(
                        symbols,
                        [symbols.SecClass, symbols.SecAttrService, symbols.SecAttrAccount],
                        [symbols.SecClassGenericPassword, serviceRef, accountRef]);
                    updateAttrs = CreateDictionary(
                        symbols,
                        [symbols.SecValueData],
                        [dataRef]);
                    status = SecItemUpdate(updateQuery, updateAttrs);
                }

                if (status != ErrSecSuccess) throw TranslateStatus("write", status);
            }
            finally
            {
                Release(updateAttrs);
                Release(updateQuery);
                Release(addQuery);
                Release(dataRef);
                Release(accountRef);
                Release(serviceRef);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var symbols = Symbols.Value;
        var service = FormatService(key);

        lock (_gate)
        {
            var serviceRef = CreateCfString(service);
            var accountRef = CreateCfString(key.Name);
            var query = IntPtr.Zero;
            try
            {
                query = CreateDictionary(
                    symbols,
                    [symbols.SecClass, symbols.SecAttrService, symbols.SecAttrAccount],
                    [symbols.SecClassGenericPassword, serviceRef, accountRef]);
                var status = SecItemDelete(query);
                if (status == ErrSecItemNotFound) return ValueTask.FromResult(false);
                if (status != ErrSecSuccess) throw TranslateStatus("delete", status);
                return ValueTask.FromResult(true);
            }
            finally
            {
                Release(query);
                Release(accountRef);
                Release(serviceRef);
            }
        }
    }

    private string FormatService(SecretKey key) => $"{_scopePrefix}.{key.Namespace}";

    private static SecretStoreException TranslateStatus(string operation, int status)
    {
        var kind = status switch
        {
            ErrSecInteractionNotAllowed or ErrSecAuthFailed or ErrSecUserCanceled => SecretStoreFailureKind.AccessDenied,
            _ => SecretStoreFailureKind.Unavailable
        };
        return new SecretStoreException(
            kind,
            $"macOS Keychain {operation} failed (OSStatus {status}).");
    }

    private static unsafe IntPtr CreateCfString(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* ptr = bytes)
        {
            var handle = CFStringCreateWithBytes(IntPtr.Zero, ptr, bytes.Length, KcfStringEncodingUtf8, isExternalRepresentation: 0);
            if (handle == IntPtr.Zero)
                throw new SecretStoreException(SecretStoreFailureKind.Unavailable, "Failed to allocate CoreFoundation string.");
            return handle;
        }
    }

    private static unsafe IntPtr CreateCfData(ReadOnlySpan<byte> bytes)
    {
        var copy = bytes.ToArray();
        try
        {
            fixed (byte* ptr = copy)
            {
                var handle = CFDataCreate(IntPtr.Zero, ptr, copy.Length);
                if (handle == IntPtr.Zero)
                    throw new SecretStoreException(SecretStoreFailureKind.Unavailable, "Failed to allocate CoreFoundation data.");
                return handle;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private static unsafe IntPtr CreateDictionary(KeychainSymbols symbols, ReadOnlySpan<IntPtr> keys, ReadOnlySpan<IntPtr> values)
    {
        fixed (IntPtr* keyPtr = keys)
        fixed (IntPtr* valuePtr = values)
        {
            var handle = CFDictionaryCreate(
                IntPtr.Zero,
                keyPtr,
                valuePtr,
                keys.Length,
                symbols.CfTypeDictionaryKeyCallBacks,
                symbols.CfTypeDictionaryValueCallBacks);
            if (handle == IntPtr.Zero)
                throw new SecretStoreException(SecretStoreFailureKind.Unavailable, "Failed to allocate CoreFoundation dictionary.");
            return handle;
        }
    }

    private static void Release(IntPtr handle)
    {
        if (handle != IntPtr.Zero) CFRelease(handle);
    }

    private static KeychainSymbols LoadSymbols()
    {
        var security = NativeLibrary.Load(SecurityFramework);
        var coreFoundation = NativeLibrary.Load(CoreFoundationFramework);
        return new KeychainSymbols(
            SecClass: ReadPointerConstant(security, "kSecClass"),
            SecClassGenericPassword: ReadPointerConstant(security, "kSecClassGenericPassword"),
            SecAttrService: ReadPointerConstant(security, "kSecAttrService"),
            SecAttrAccount: ReadPointerConstant(security, "kSecAttrAccount"),
            SecValueData: ReadPointerConstant(security, "kSecValueData"),
            SecReturnData: ReadPointerConstant(security, "kSecReturnData"),
            SecMatchLimit: ReadPointerConstant(security, "kSecMatchLimit"),
            SecMatchLimitOne: ReadPointerConstant(security, "kSecMatchLimitOne"),
            CfBooleanTrue: ReadPointerConstant(coreFoundation, "kCFBooleanTrue"),
            CfTypeDictionaryKeyCallBacks: NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks"),
            CfTypeDictionaryValueCallBacks: NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks"));
    }

    private static IntPtr ReadPointerConstant(IntPtr library, string symbol) =>
        Marshal.ReadIntPtr(NativeLibrary.GetExport(library, symbol));

    private sealed record KeychainSymbols(
        IntPtr SecClass,
        IntPtr SecClassGenericPassword,
        IntPtr SecAttrService,
        IntPtr SecAttrAccount,
        IntPtr SecValueData,
        IntPtr SecReturnData,
        IntPtr SecMatchLimit,
        IntPtr SecMatchLimitOne,
        IntPtr CfBooleanTrue,
        IntPtr CfTypeDictionaryKeyCallBacks,
        IntPtr CfTypeDictionaryValueCallBacks);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemAdd(IntPtr attributes, IntPtr result);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemDelete(IntPtr query);

    [LibraryImport(CoreFoundationFramework)]
    private static unsafe partial IntPtr CFStringCreateWithBytes(
        IntPtr allocator,
        byte* bytes,
        nint numBytes,
        uint encoding,
        byte isExternalRepresentation);

    [LibraryImport(CoreFoundationFramework)]
    private static unsafe partial IntPtr CFDataCreate(IntPtr allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundationFramework)]
    private static partial nint CFDataGetLength(IntPtr theData);

    [LibraryImport(CoreFoundationFramework)]
    private static partial IntPtr CFDataGetBytePtr(IntPtr theData);

    [LibraryImport(CoreFoundationFramework)]
    private static unsafe partial IntPtr CFDictionaryCreate(
        IntPtr allocator,
        IntPtr* keys,
        IntPtr* values,
        nint numValues,
        IntPtr keyCallBacks,
        IntPtr valueCallBacks);

    [LibraryImport(CoreFoundationFramework)]
    private static partial void CFRelease(IntPtr cf);
}
