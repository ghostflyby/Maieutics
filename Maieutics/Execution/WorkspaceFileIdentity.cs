using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Maieutics.Execution;

/// <summary>A file-system identity that survives renames: the device/volume and
/// inode/file-index pair a directory keeps for its lifetime on one volume, optionally
/// paired with its creation time (ADR 0027 amendment). Birth time is null on platforms or
/// file systems that do not report one.</summary>
internal sealed record WorkspaceFileIdentity(ulong Device, ulong Inode, DateTimeOffset? BirthTimeUtc)
{
    /// <summary>Whether this identity and <paramref name="other"/> can describe the same
    /// object. Birth times compare only when both sides report one, so a capture that
    /// lacks the creation time never turns a real match into a conflict.</summary>
    internal bool Matches(WorkspaceFileIdentity? other)
    {
        return other is not null &&
               Device == other.Device &&
               Inode == other.Inode &&
               (BirthTimeUtc is null || other.BirthTimeUtc is null ||
                BirthTimeUtc.Equals(other.BirthTimeUtc));
    }
}

/// <summary>Captures <see cref="WorkspaceFileIdentity"/> for directories. Every failure —
/// an unsupported file system, a vanished directory, or a platform without the identity
/// primitives — returns null and the caller falls back to path-only identity, the
/// pre-amendment ADR 0027 semantics. The captures are no-follow: a reparse point never
/// yields its target's identity (POSIX opens fail outright; Windows opens the reparse
/// point itself), so a swapped-in link can never be fingerprinted as the project.</summary>
internal static partial class WorkspaceFileIdentityReader
{
    internal static WorkspaceFileIdentity? TryRead(string directoryPath)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return TryReadWindows(directoryPath);
            if (OperatingSystem.IsMacOS()) return TryReadMacOS(directoryPath);
            if (OperatingSystem.IsLinux()) return TryReadLinux(directoryPath);
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                DirectoryNotFoundException or
                FileNotFoundException or
                DllNotFoundException or
                EntryPointNotFoundException or
                Win32Exception or
                ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Reads the identity of an already-open POSIX descriptor — the pin check for
    /// a managed hop opened through the no-follow walk. Null on failure, which skips the
    /// pin rather than failing the read (a capture that cannot run cannot be enforced).</summary>
    internal static WorkspaceFileIdentity? TryReadFromDescriptor(int descriptor)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                if (FStat(descriptor, out var stat) != 0) return null;
                return new WorkspaceFileIdentity(
                    stat.Device,
                    stat.Inode,
                    BirthTime(stat.BirthSeconds, stat.BirthNanoseconds));
            }

            if (OperatingSystem.IsLinux())
            {
                if (StatX(
                        descriptor,
                        string.Empty,
                        AtEmptyPath,
                        StatXBasicStats | StatXBirthTime,
                        out var stat) != 0)
                    return null;

                if (stat.Inode == 0) return null;
                return new WorkspaceFileIdentity(
                    ((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor,
                    stat.Inode,
                    (stat.Mask & StatXBirthTime) == 0
                        ? null
                        : BirthTime(stat.BirthSeconds, stat.BirthNanoseconds));
            }

            return null;
        }
        catch (Exception exception) when (
            exception is IOException or
                DllNotFoundException or
                EntryPointNotFoundException or
                ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Checks directly on an already-open POSIX descriptor whether it refers to a
    /// regular file (<c>S_ISREG</c>), avoiding TOCTOU races and rejecting directories, FIFOs,
    /// sockets, and device nodes without blocking. Returns null on unsupported platforms or
    /// syscall failure.</summary>
    internal static bool? IsRegularFileDescriptor(int descriptor)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                if (FStat(descriptor, out var stat) != 0) return null;
                return (stat.Mode & UnixFileTypeMask) == UnixRegularFileMode;
            }

            if (OperatingSystem.IsLinux())
            {
                if (StatX(
                        descriptor,
                        string.Empty,
                        AtEmptyPath,
                        StatXBasicStats,
                        out var stat) != 0)
                    return null;

                return (stat.Mode & UnixFileTypeMask) == UnixRegularFileMode;
            }

            return null;
        }
        catch (Exception exception) when (
            exception is IOException or
                DllNotFoundException or
                EntryPointNotFoundException or
                ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Opens a directory on Windows for attribute inspection: with
    /// <c>FILE_FLAG_OPEN_REPARSE_POINT</c> the handle is the reparse point itself (tag
    /// checks), without it the handle follows one link traversal (identity pins). An
    /// invalid handle is returned as-is; callers treat it as "cannot validate".</summary>
    internal static Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectoryHandle(
        string path,
        bool followReparse)
    {
        var flags = FileFlagBackupSemantics;
        if (!followReparse) flags |= FileFlagOpenReparsePoint;
        return CreateFile(
            path,
            FileReadAttributes,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);
    }

    /// <summary>Whether the directory handle is a reparse point (junction or symlink).</summary>
    internal static bool HasReparseTag(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        return GetFileInformationByHandleEx(
                   handle,
                   FileAttributeTagInfoClass,
                   out var info,
                   (uint)Marshal.SizeOf<FileAttributeTagInfo>()) &&
               (info.FileAttributes & 0x400) != 0; // FILE_ATTRIBUTE_REPARSE_POINT
    }

    /// <summary>Verifies directly on an already-open Windows handle that it refers to a
    /// regular disk file (not a directory, device, pipe, or reparse point).</summary>
    internal static bool IsRegularDiskFileHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (handle.IsInvalid) return false;
        if (GetFileType(handle) != FileTypeDisk) return false;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        return (info.Attributes & (FileAttributeDirectory | FileAttributeDevice | FileAttributeReparsePoint)) == 0;
    }

    /// <summary>Resolves the canonical final filesystem path of an already-open Windows
    /// handle via <c>GetFinalPathNameByHandleW</c>. Used to prove containment on the live
    /// kernel handle after opening, closing check-then-open symlink/junction races.</summary>
    internal static string? TryGetFinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (handle.IsInvalid) return null;
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, FileNameNormalized);
            if (length == 0) return null;
            if (length < buffer.Length)
                return Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)length));
            if (length > 32_768) return null;
            buffer = new char[length + 1];
        }
    }

    /// <summary>Expands Windows 8.3 short path components (for example <c>RUNNER~1</c>) to
    /// their long names via <c>GetLongPathNameW</c> without following symlinks or junctions.
    /// Returns null on non-Windows platforms or when the path does not exist.</summary>
    internal static string? TryGetLongPath(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return null;
        var buffer = new char[512];
        while (true)
        {
            var length = GetLongPathName(path, buffer, (uint)buffer.Length);
            if (length == 0) return null;
            if (length < buffer.Length)
                return Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)length));
            if (length > 32_768) return null;
            buffer = new char[length + 1];
        }
    }

    /// <summary>Reads the identity of an already-open Windows handle — the pin check for a
    /// managed hop opened through the registered target path. Null on failure, which skips
    /// the pin rather than failing the read.</summary>
    internal static WorkspaceFileIdentity? TryRead(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        try
        {
            if (!GetFileInformationByHandle(handle, out var info)) return null;

            var inode = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            if (inode == 0) return null;

            return new WorkspaceFileIdentity(
                info.VolumeSerialNumber,
                inode,
                info.CreationTime == 0 ? null : FromFileTime(info.CreationTime));
        }
        catch (Exception exception) when (exception is IOException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // The platform is spelled macOS.
    // ReSharper disable once InconsistentNaming
    private static WorkspaceFileIdentity? TryReadMacOS(string directoryPath)
    {
        var descriptor = OpenUnix(
            directoryPath,
            UnixOpenFlags.Directory | UnixOpenFlags.NoFollow);
        if (descriptor < 0) return null;

        try
        {
            if (FStat(descriptor, out var stat) != 0) return null;
            return new WorkspaceFileIdentity(
                stat.Device,
                stat.Inode,
                BirthTime(stat.BirthSeconds, stat.BirthNanoseconds));
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    private static WorkspaceFileIdentity? TryReadLinux(string directoryPath)
    {
        if (StatX(
                AtFdcwd,
                directoryPath,
                AtSymlinkNoFollow,
                StatXBasicStats | StatXBirthTime,
                out var stat) != 0)
            return null;

        // Mirror the Windows guard: a volume that cannot express an index would make
        // (device, 0) falsely match every other index-less directory on it.
        if (stat.Inode == 0) return null;

        return new WorkspaceFileIdentity(
            ((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor,
            stat.Inode,
            (stat.Mask & StatXBirthTime) == 0
                ? null
                : BirthTime(stat.BirthSeconds, stat.BirthNanoseconds));
    }

    private static WorkspaceFileIdentity? TryReadWindows(string directoryPath)
    {
        using var handle = CreateFile(
            directoryPath,
            FileReadAttributes,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid) return null;
        if (!GetFileInformationByHandle(handle, out var info)) return null;

        // A zero file index means the volume cannot express an identity (FAT-family);
        // a (volume, 0) pair would falsely match every other directory on the volume.
        var inode = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        if (inode == 0) return null;

        return new WorkspaceFileIdentity(
            info.VolumeSerialNumber,
            inode,
            info.CreationTime == 0 ? null : FromFileTime(info.CreationTime));
    }

    private static DateTimeOffset? BirthTime(long seconds, long nanoseconds)
    {
        // A zeroed birth time (a file system that does not report one, or a statx mask
        // that was consulted anyway) is "absent", not the Unix epoch. The remaining bound
        // is DateTimeOffset's representable range; an out-of-range read is a layout or
        // file-system artifact and degrades to no birth time.
        if (seconds == 0) return null;
        if (seconds is < -62_135_596_800L or > 253_402_300_799L) return null;

        // Full precision is load-bearing: identity comparison turns on sub-second
        // differences, such as a directory deleted and recreated within the same
        // wall-clock second while the file system reuses the inode number.
        return DateTimeOffset
            .FromUnixTimeMilliseconds(seconds * 1000)
            .AddTicks(nanoseconds / 100);
    }

    private static DateTimeOffset? FromFileTime(ulong fileTime)
    {
        try
        {
            return DateTimeOffset.FromFileTime(unchecked((long)fileTime));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private const int AtFdcwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatXBasicStats = 0x7FF;
    private const uint StatXBirthTime = 0x800;
    private const ushort UnixFileTypeMask = 0xF000;
    private const ushort UnixRegularFileMode = 0x8000;

    private const int FileReadAttributes = 0x00000080;
    private const int FileShareReadWriteDelete = 0x00000007;
    private const int OpenExisting = 3;
    private const int FileFlagBackupSemantics = 0x02000000;
    private const int FileFlagOpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfoClass = 2;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeDevice = 0x00000040;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileNameNormalized = 0x0;

    /// <summary>The struct the macOS <c>fstat</c> writes: 144 bytes with 16-byte timespecs;
    /// only the identity fields are read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    // The platform is spelled macOS.
    // ReSharper disable once InconsistentNaming
    internal struct StatMacOS
    {
        [FieldOffset(0)]
        public uint Device;

        [FieldOffset(4)]
        public ushort Mode;

        [FieldOffset(8)]
        public ulong Inode;

        [FieldOffset(80)]
        public long BirthSeconds;

        [FieldOffset(88)]
        public long BirthNanoseconds;
    }

    /// <summary>The buffer the Linux <c>statx</c> syscall writes. The UAPI struct is fixed
    /// at 0x100 bytes — new fields are carved from its reserved tail, never appended — so
    /// the kernel never copies more than these 256 bytes; only fields at stable offsets
    /// are read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 0x100)]
    internal struct StatLinux
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(28)]
        public ushort Mode;

        [FieldOffset(32)]
        public ulong Inode;

        [FieldOffset(80)]
        public long BirthSeconds;

        [FieldOffset(88)]
        public uint BirthNanoseconds;

        [FieldOffset(136)]
        public uint DeviceMajor;

        [FieldOffset(140)]
        public uint DeviceMinor;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ByHandleFileInformation
    {
        public uint Attributes;
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [Flags]
    private enum UnixOpenFlags
    {
        // The conventional zero member of the flags enum; no call site opens with no flags.
        // ReSharper disable once UnusedMember.Local
        None = 0,
        Directory = 1,
        NoFollow = 2
    }

    private static int OpenUnix(string path, UnixOpenFlags flags)
    {
        // O_RDONLY | O_CLOEXEC, plus the per-OS O_DIRECTORY / O_NOFOLLOW bits.
        var value = OperatingSystem.IsMacOS() ? 0x0100_0000 : 0x0008_0000;
        if ((flags & UnixOpenFlags.Directory) != 0)
            value |= OperatingSystem.IsMacOS() ? 0x0010_0000 : 0x0001_0000;
        if ((flags & UnixOpenFlags.NoFollow) != 0)
            value |= OperatingSystem.IsMacOS() ? 0x0000_0100 : 0x0002_0000;
        return Open(path, value);
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true)]
    private static partial int Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int FStat(int descriptor, out StatMacOS stat);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static partial int StatX(
        int directoryDescriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        uint mask,
        out StatLinux stat);

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "CreateFileW",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string name,
        int desiredAccess,
        int shareMode,
        IntPtr securityAttributes,
        int creationDisposition,
        int flagsAndAttributes,
        IntPtr templateFile);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        int informationClass,
        out FileAttributeTagInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileType", SetLastError = true)]
    private static partial uint GetFileType(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "GetFinalPathNameByHandleW",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        [Out] char[] filePath,
        uint filePathLength,
        uint flags);

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "GetLongPathNameW",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial uint GetLongPathName(
        string shortPath,
        [Out] char[] longPath,
        uint bufferLength);
}
