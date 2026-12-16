using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>A device and file number pair that is equal for every hard link of one file.</summary>
internal readonly record struct FidelityFileId(ulong Device, ulong Inode, Guid WindowsId = default);

/// <summary>
/// Platform identity and hard-link primitives for <see cref="ReFS.CloneDirectoryFidelity"/>. Identity reads use
/// metadata-only handles that never follow reparse points and never read file data. Windows reads
/// FILE_ID_INFO and BY_HANDLE_FILE_INFORMATION, Linux uses statx and macOS reads the 64-bit
/// struct stat, resolving the ABI once because x86_64 also exports the legacy 32-bit inode variant. A platform that
/// cannot report identities degrades to independent copies and <see cref="Unavailable"/> explains why.
/// </summary>
internal static class FidelityPlatform
{
    private const uint FileReadAttributes = 0x00000080, FileShareAll = 0x00000007, OpenExisting = 3, OpenReparsePoint = 0x00200000;
    private const int AtFdcwd = -100, AtSymlinkNofollow = 0x100;
    private const uint StatxBasicStats = 0x7ff, StatxType = 0x1, StatxNlink = 0x4, StatxIno = 0x100;

    /// <summary>Identity, link count and shape of one path. Regular is false for directories and reparse points.</summary>
    internal readonly record struct FileProbe(FidelityFileId Id, uint Links, bool Regular);

    /// <summary>Null when this platform can report file identities; otherwise the reason it cannot.</summary>
    internal static string? Unavailable => OperatingSystem.IsWindows() ? null
        : OperatingSystem.IsLinux() ? LinuxReason.Value
        : OperatingSystem.IsMacOS() ? Darwin.Value.Reason
        : "File identities are not implemented for this platform.";

    /// <summary>
    /// Reads the identity and link count of one path without following links. Returns false when the entry is gone,
    /// which the caller treats like any other entry it cannot match; genuine I/O failures throw.
    /// </summary>
    internal static bool TryProbe(string path, out FileProbe probe)
    {
        probe = default;
        if (OperatingSystem.IsWindows()) return TryProbeWindows(path, out probe);
        if (OperatingSystem.IsLinux()) return TryProbeLinux(path, out probe);
        if (OperatingSystem.IsMacOS()) return TryProbeDarwin(path, out probe);
        return false;
    }

    /// <summary>Links <paramref name="link"/> to <paramref name="existing"/> on the same volume. Both are inside the copy.</summary>
    internal static void CreateHardLink(string existing, string link)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLinkW(Native.LongPath(link), Native.LongPath(existing), 0))
                throw new IOException("Cannot create a hard link inside the copy: " + link, new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        if (Link(existing, link) != 0)
            throw new IOException("Cannot create a hard link inside the copy: " + link, new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    private static bool TryProbeWindows(string path, out FileProbe probe)
    {
        probe = default;
        // Opening the reparse point itself keeps the probe from following a link that replaced the file.
        using var handle = CreateFileW(Native.LongPath(path), FileReadAttributes, FileShareAll, 0, OpenExisting, OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3 or 21) return false; // Removed or not ready: nothing left to match.
            throw new IOException("Cannot read the file identity: " + path, new Win32Exception(error));
        }
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Cannot read the file identity: " + path, new Win32Exception(Marshal.GetLastPInvokeError()));
        var attributes = (FileAttributes)info.FileAttributes;
        // ReFS file IDs are 128 bits. A truncated file index could join unrelated writable files.
        if (Native.TryFileIdentity(handle, out var volume) is not Guid id) return false;
        probe = new(new(volume, 0, id), info.NumberOfLinks,
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
        return true;
    }

    private static readonly Lazy<string?> LinuxReason = new(ResolveLinux, LazyThreadSafetyMode.ExecutionAndPublication);

    private static string? ResolveLinux()
    {
        try
        {
            if (Statx(AtFdcwd, "/", AtSymlinkNofollow, StatxBasicStats, out var root) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                return error == 38 ? "statx is not available in this kernel or C library."
                    : "statx failed: " + new Win32Exception(error).Message;
            }
            return (root.Mask & (StatxIno | StatxNlink | StatxType)) == (StatxIno | StatxNlink | StatxType) ? null
                : "statx does not report inode, link count and file type for this file system.";
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            return "statx is not exported by this C library.";
        }
    }

    private static bool TryProbeLinux(string path, out FileProbe probe)
    {
        probe = default;
        if (LinuxReason.Value is not null) return false;
        if (Statx(AtFdcwd, path, AtSymlinkNofollow, StatxBasicStats, out var info) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is 2 or 20 or 40) return false; // ENOENT, ENOTDIR, ELOOP.
            throw new IOException("Cannot read the file identity: " + path, new Win32Exception(error));
        }
        if ((info.Mask & (StatxIno | StatxNlink | StatxType)) != (StatxIno | StatxNlink | StatxType)) return false;
        probe = new(new(((ulong)info.DeviceMajor << 32) | info.DeviceMinor, info.Inode), info.Links, (info.Mode & 0xF000) == 0x8000);
        return true;
    }

    // Kind 1 is lstat$INODE64, kind 2 is lstat after confirming the 64-bit layout, kind 0 is unavailable.
    private readonly record struct DarwinAbi(int Kind, string? Reason);

    private static readonly Lazy<DarwinAbi> Darwin = new(ResolveDarwin, LazyThreadSafetyMode.ExecutionAndPublication);

    private static DarwinAbi ResolveDarwin()
    {
        try
        {
            if (StatInode64("/", out _) == 0) return new(1, null);
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { return new(0, "libc is not available."); }
        // arm64 macOS only has the 64-bit inode layout, but x86_64 still exports the legacy layout as plain stat.
        // Confirm the layout this process actually gets with a private probe file instead of assuming an ABI.
        const int length = 4097;
        string probe = Path.Combine(Path.GetTempPath(), "fufurefs-stat-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            file.SetLength(length);
            if (Stat(probe, out var info) != 0)
                return new(0, "The macOS stat probe failed: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
            bool confirmed = info.Size == length && info.Links == 1 && info.Inode != 0 && (info.Mode & 0xF000) == 0x8000;
            return confirmed ? new(2, null) : new(0, "The macOS stat ABI does not use the 64-bit inode layout.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException)
        {
            return new(0, "The macOS stat layout cannot be confirmed: " + ex.Message);
        }
    }

    private static bool TryProbeDarwin(string path, out FileProbe probe)
    {
        probe = default;
        var abi = Darwin.Value;
        if (abi.Kind == 0) return false;
        int result = abi.Kind == 1 ? StatInode64(path, out var info) : Stat(path, out info);
        if (result != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is 2 or 20 or 62) return false; // ENOENT, ENOTDIR, ELOOP.
            throw new IOException("Cannot read the file identity: " + path, new Win32Exception(error));
        }
        probe = new(new((uint)info.Device, info.Inode), info.Links, (info.Mode & 0xF000) == 0x8000);
        return true;
    }

    // BY_HANDLE_FILE_INFORMATION is 4-byte aligned: FILETIME is a pair of DWORDs, not a native 8-byte field.
    // Explicit offsets keep the layout identical to the native one instead of the 8-byte default packing.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct ByHandleFileInformation
    {
        [FieldOffset(0)] internal uint FileAttributes;
        [FieldOffset(40)] internal uint NumberOfLinks;
    }

    // The kernel ABI of struct statx: every field is at a fixed offset on every architecture.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
    }

    // Darwin's struct stat with 64-bit inodes. The 144-byte buffer also keeps a legacy 32-bit inode reply in bounds.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] internal int Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(6)] internal ushort Links;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(96)] internal long Size;
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, nint security);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatx info);
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int Stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int StatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string link);
}
