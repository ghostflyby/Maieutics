using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Secrets;

/// <summary>
///     Linux Secret Service (D-Bus <c>org.freedesktop.secrets</c>) secret store backed by
///     dynamically loaded <c>libsecret-1.so.0</c> and <c>libglib-2.0.so.0</c>. Uses only
///     non-variadic <c>*v_sync</c> entry points for cross-architecture NativeAOT safety.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed unsafe class LinuxSecretServiceStore : ISecretStore
{
    private const int SecretSchemaAttributeString = 0;

    private readonly Lock _gate = new();
    private readonly LibSecretApi _api;
    private readonly string _scopePrefix;

    private LinuxSecretServiceStore(LibSecretApi api, string scopePrefix)
    {
        _api = api;
        _scopePrefix = scopePrefix;
    }

    public SecretStoreBackendKind Backend => SecretStoreBackendKind.LinuxSecretService;

    public bool IsNativeProtected => true;

    public string BackendWireName => SecretStoreScope.BackendWireName(Backend);

    internal string ScopePrefix => _scopePrefix;

    internal static bool TryCreate(string scopePrefix, out LinuxSecretServiceStore? store)
    {
        store = null;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        if (!LibSecretApi.TryLoad(out var api)) return false;

        store = new LinuxSecretServiceStore(api, scopePrefix);
        return true;
    }

    public ValueTask<byte[]?> TryGetAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var schema = NativeSchema.Create(_scopePrefix);
            using var attributes = NativeAttributeTable.Create(_api, _scopePrefix, key);
            var error = IntPtr.Zero;
            var passwordPtr = _api.LookupvSync(schema.Pointer, attributes.Pointer, IntPtr.Zero, &error);
            if (error != IntPtr.Zero)
            {
                _api.ErrorFree(error);
                throw new SecretStoreException(
                    SecretStoreFailureKind.Unavailable,
                    "Linux Secret Service lookup failed.");
            }

            if (passwordPtr == IntPtr.Zero) return ValueTask.FromResult<byte[]?>(null);
            try
            {
                var encoded = Marshal.PtrToStringUTF8(passwordPtr);
                if (string.IsNullOrEmpty(encoded)) return ValueTask.FromResult<byte[]?>([]);
                try
                {
                    return ValueTask.FromResult<byte[]?>(Convert.FromBase64String(encoded));
                }
                catch (FormatException exception)
                {
                    throw new SecretStoreException(
                        SecretStoreFailureKind.Corrupted,
                        "Stored Linux Secret Service payload is not valid Base64.",
                        exception);
                }
            }
            finally
            {
                _api.PasswordFree(passwordPtr);
            }
        }
    }

    public ValueTask SetAsync(SecretKey key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var encoded = Convert.ToBase64String(value.Span);
        var encodedBytes = Encoding.UTF8.GetBytes(encoded + "\0");
        var labelBytes = Encoding.UTF8.GetBytes($"Maieutics {key.Namespace}/{key.Name}\0");
        var collectionBytes = Encoding.UTF8.GetBytes("default\0");
        lock (_gate)
        {
            using var schema = NativeSchema.Create(_scopePrefix);
            using var attributes = NativeAttributeTable.Create(_api, _scopePrefix, key);
            var error = IntPtr.Zero;
            try
            {
                fixed (byte* passwordPtr = encodedBytes)
                fixed (byte* labelPtr = labelBytes)
                fixed (byte* collectionPtr = collectionBytes)
                {
                    var ok = _api.StorevSync(
                        schema.Pointer,
                        attributes.Pointer,
                        collectionPtr,
                        labelPtr,
                        passwordPtr,
                        IntPtr.Zero,
                        &error);
                    if (error != IntPtr.Zero)
                    {
                        _api.ErrorFree(error);
                        throw new SecretStoreException(
                            SecretStoreFailureKind.Unavailable,
                            "Linux Secret Service write failed.");
                    }

                    if (ok == 0)
                    {
                        throw new SecretStoreException(
                            SecretStoreFailureKind.Unavailable,
                            "Linux Secret Service rejected the write request.");
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encodedBytes);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(SecretKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var schema = NativeSchema.Create(_scopePrefix);
            using var attributes = NativeAttributeTable.Create(_api, _scopePrefix, key);
            var error = IntPtr.Zero;
            var removed = _api.ClearvSync(schema.Pointer, attributes.Pointer, IntPtr.Zero, &error);
            if (error != IntPtr.Zero)
            {
                _api.ErrorFree(error);
                throw new SecretStoreException(
                    SecretStoreFailureKind.Unavailable,
                    "Linux Secret Service delete failed.");
            }

            return ValueTask.FromResult(removed != 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecretSchemaAttribute
    {
        public IntPtr Name;
        public int Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecretSchema
    {
        public IntPtr Name;
        public int Flags;
        public SecretSchemaAttribute Attr0;
        public SecretSchemaAttribute Attr1;
        public SecretSchemaAttribute Attr2;
        public SecretSchemaAttribute Attr3;
        public SecretSchemaAttribute Attr4;
        public SecretSchemaAttribute Attr5;
        public SecretSchemaAttribute Attr6;
        public SecretSchemaAttribute Attr7;
        public SecretSchemaAttribute Attr8;
        public SecretSchemaAttribute Attr9;
        public SecretSchemaAttribute Attr10;
        public SecretSchemaAttribute Attr11;
        public SecretSchemaAttribute Attr12;
        public SecretSchemaAttribute Attr13;
        public SecretSchemaAttribute Attr14;
        public SecretSchemaAttribute Attr15;
        public SecretSchemaAttribute Attr16;
        public SecretSchemaAttribute Attr17;
        public SecretSchemaAttribute Attr18;
        public SecretSchemaAttribute Attr19;
        public SecretSchemaAttribute Attr20;
        public SecretSchemaAttribute Attr21;
        public SecretSchemaAttribute Attr22;
        public SecretSchemaAttribute Attr23;
        public SecretSchemaAttribute Attr24;
        public SecretSchemaAttribute Attr25;
        public SecretSchemaAttribute Attr26;
        public SecretSchemaAttribute Attr27;
        public SecretSchemaAttribute Attr28;
        public SecretSchemaAttribute Attr29;
        public SecretSchemaAttribute Attr30;
        public SecretSchemaAttribute Attr31;
        public int Reserved;
        public IntPtr Reserved1;
        public IntPtr Reserved2;
        public IntPtr Reserved3;
        public IntPtr Reserved4;
        public IntPtr Reserved5;
        public IntPtr Reserved6;
        public IntPtr Reserved7;
    }

    private sealed class NativeSchema : IDisposable
    {
        private readonly IntPtr _schemaPtr;
        private readonly IntPtr[] _strings;

        private NativeSchema(IntPtr schemaPtr, IntPtr[] strings)
        {
            _schemaPtr = schemaPtr;
            _strings = strings;
        }

        internal IntPtr Pointer => _schemaPtr;

        internal static NativeSchema Create(string scopePrefix)
        {
            var schemaName = Marshal.StringToCoTaskMemUTF8($"{scopePrefix}.secret");
            var scopeAttr = Marshal.StringToCoTaskMemUTF8("scope");
            var nsAttr = Marshal.StringToCoTaskMemUTF8("namespace");
            var nameAttr = Marshal.StringToCoTaskMemUTF8("name");
            var schemaPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SecretSchema>());
            try
            {
                var schema = new SecretSchema
                {
                    Name = schemaName,
                    Flags = 0,
                    Attr0 = new SecretSchemaAttribute { Name = scopeAttr, Type = SecretSchemaAttributeString },
                    Attr1 = new SecretSchemaAttribute { Name = nsAttr, Type = SecretSchemaAttributeString },
                    Attr2 = new SecretSchemaAttribute { Name = nameAttr, Type = SecretSchemaAttributeString }
                };
                Marshal.StructureToPtr(schema, schemaPtr, fDeleteOld: false);
                return new NativeSchema(schemaPtr, [schemaName, scopeAttr, nsAttr, nameAttr]);
            }
            catch
            {
                Marshal.FreeHGlobal(schemaPtr);
                Marshal.FreeCoTaskMem(schemaName);
                Marshal.FreeCoTaskMem(scopeAttr);
                Marshal.FreeCoTaskMem(nsAttr);
                Marshal.FreeCoTaskMem(nameAttr);
                throw;
            }
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(_schemaPtr);
            foreach (var ptr in _strings) Marshal.FreeCoTaskMem(ptr);
        }
    }

    private sealed class NativeAttributeTable : IDisposable
    {
        private readonly LibSecretApi _api;
        private readonly IntPtr _table;
        private readonly IntPtr[] _allocations;

        private NativeAttributeTable(LibSecretApi api, IntPtr table, IntPtr[] allocations)
        {
            _api = api;
            _table = table;
            _allocations = allocations;
        }

        internal IntPtr Pointer => _table;

        internal static NativeAttributeTable Create(LibSecretApi api, string scopePrefix, SecretKey key)
        {
            var table = api.HashTableNew(api.StrHash, api.StrEqual);
            var allocations = new List<IntPtr>(6);
            try
            {
                Insert(api, table, allocations, "scope", scopePrefix);
                Insert(api, table, allocations, "namespace", key.Namespace);
                Insert(api, table, allocations, "name", key.Name);
                return new NativeAttributeTable(api, table, [.. allocations]);
            }
            catch
            {
                api.HashTableUnref(table);
                foreach (var ptr in allocations) Marshal.FreeCoTaskMem(ptr);
                throw;
            }
        }

        private static void Insert(
            LibSecretApi api,
            IntPtr table,
            List<IntPtr> allocations,
            string key,
            string value)
        {
            var keyPtr = Marshal.StringToCoTaskMemUTF8(key);
            var valuePtr = Marshal.StringToCoTaskMemUTF8(value);
            allocations.Add(keyPtr);
            allocations.Add(valuePtr);
            api.HashTableInsert(table, keyPtr, valuePtr);
        }

        public void Dispose()
        {
            _api.HashTableUnref(_table);
            foreach (var ptr in _allocations) Marshal.FreeCoTaskMem(ptr);
        }
    }

    private sealed class LibSecretApi
    {
        internal required delegate* unmanaged[Cdecl]<IntPtr, IntPtr, byte*, byte*, byte*, IntPtr, IntPtr*, int> StorevSync;
        internal required delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr*, IntPtr> LookupvSync;
        internal required delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr*, int> ClearvSync;
        internal required delegate* unmanaged[Cdecl]<IntPtr, void> PasswordFree;
        internal required delegate* unmanaged[Cdecl]<IntPtr, void> ErrorFree;
        internal required delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr> HashTableNew;
        internal required delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int> HashTableInsert;
        internal required delegate* unmanaged[Cdecl]<IntPtr, void> HashTableUnref;
        internal required IntPtr StrHash;
        internal required IntPtr StrEqual;

        internal static bool TryLoad([NotNullWhen(true)] out LibSecretApi? api)
        {
            api = null;
            if (!NativeLibrary.TryLoad("libsecret-1.so.0", out var libSecret)) return false;
            if (!NativeLibrary.TryLoad("libglib-2.0.so.0", out var libGlib)) return false;

            if (!NativeLibrary.TryGetExport(libSecret, "secret_password_storev_sync", out var storev) ||
                !NativeLibrary.TryGetExport(libSecret, "secret_password_lookupv_sync", out var lookupv) ||
                !NativeLibrary.TryGetExport(libSecret, "secret_password_clearv_sync", out var clearv) ||
                !NativeLibrary.TryGetExport(libSecret, "secret_password_free", out var freePwd) ||
                !NativeLibrary.TryGetExport(libGlib, "g_error_free", out var errFree) ||
                !NativeLibrary.TryGetExport(libGlib, "g_hash_table_new", out var hashNew) ||
                !NativeLibrary.TryGetExport(libGlib, "g_hash_table_insert", out var hashInsert) ||
                !NativeLibrary.TryGetExport(libGlib, "g_hash_table_unref", out var hashUnref) ||
                !NativeLibrary.TryGetExport(libGlib, "g_str_hash", out var strHash) ||
                !NativeLibrary.TryGetExport(libGlib, "g_str_equal", out var strEqual))
            {
                return false;
            }

            api = new LibSecretApi
            {
                StorevSync = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, byte*, byte*, byte*, IntPtr, IntPtr*, int>)storev,
                LookupvSync = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr*, IntPtr>)lookupv,
                ClearvSync = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)clearv,
                PasswordFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)freePwd,
                ErrorFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)errFree,
                HashTableNew = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)hashNew,
                HashTableInsert = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)hashInsert,
                HashTableUnref = (delegate* unmanaged[Cdecl]<IntPtr, void>)hashUnref,
                StrHash = strHash,
                StrEqual = strEqual
            };
            return true;
        }
    }
}
