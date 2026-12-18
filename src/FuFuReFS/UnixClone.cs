using System.ComponentModel;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

// Native copy-on-write for regular files on Linux (FICLONE) and macOS (clonefile).
// Folder scheduling and the generation store's range edits keep their existing paths; the
// per-file copy path upgrades automatically once the volume probe reports a capable filesystem.
public static partial class ReFS
{
    // EPERM, EINTR, EACCES, EEXIST, EXDEV, EINVAL, ENOTTY, ETXTBSY and EROFS share values across
    // Linux and Darwin; ENOTSUP and ENOSYS do not, so those are spelled per platform below.
    private const int UnixEperm = 1, UnixEintr = 4, UnixEacces = 13, UnixEexist = 17, UnixExdev = 18,
        UnixEinval = 22, UnixEnotty = 25, UnixEtxtbsy = 26, UnixErofs = 30,
        LinuxEnosys = 38, DarwinEnotsup = 45, DarwinEnosys = 78, LinuxEopnotsupp = 95, DarwinEopnotsupp = 102;

    internal static VolumeCapabilities ProbeUnix(string path)
    {
        if (OperatingSystem.IsLinux()) return ProbeLinux(path);
        if (OperatingSystem.IsMacOS()) return ProbeDarwin(path);
        return new(null, null, 0, false, null, "Native block cloning is only implemented on Windows, Linux and macOS.");
    }

    private static VolumeCapabilities ProbeLinux(string path)
    {
        if (!Native.TryGetLinuxStatFs(path, out ulong magic, out long blockSize, out long fragmentSize,
                out ulong fsid, out int errno))
            return new(null, null, 0, false, null, new Win32Exception(errno).Message);

        string fileSystem = LinuxFileSystemName(magic);
        long reported = fragmentSize > 0 ? fragmentSize : blockSize;
        uint cluster = reported > 0 && reported <= uint.MaxValue ? (uint)reported : 0;
        string volumeId = Native.TryGetLinuxDeviceId(path, out ulong device) && device != 0
            ? $"linux:{fileSystem}:{device:x}"
            : fsid != 0 ? $"linux:{fileSystem}:{fsid:x}" : $"linux:{fileSystem}";
        bool supported = IsLinuxCopyOnWriteFileSystem(magic) && cluster != 0;
        string? reason = supported ? null
            : cluster == 0 ? "The volume reports no usable block size."
            : $"The volume uses {fileSystem}, which does not support FICLONE.";
        if (supported && magic == 0x58465342 && Native.TryGetXfsReflink(path, out bool reflink) && !reflink)
        {
            supported = false;
            reason = "The XFS volume was created without reflink support.";
        }
        return new(fileSystem, volumeId, cluster, supported, null, reason);
    }

    private static VolumeCapabilities ProbeDarwin(string path)
    {
        if (!Native.TryGetDarwinStatFs(path, out uint blockSize, out string fileSystem, out string mountPoint,
                out string mountFrom, out int errno))
            return new(null, null, 0, false, null, new Win32Exception(errno).Message);

        string name = string.IsNullOrEmpty(fileSystem) ? "unknown" : fileSystem;
        string volumeId = "darwin:" + (mountFrom.Length > 0 ? mountFrom : mountPoint.Length > 0 ? mountPoint : name);
        bool supported = string.Equals(name, "apfs", StringComparison.OrdinalIgnoreCase) && blockSize > 0;
        string? reason = supported ? null
            : blockSize == 0 ? "The volume reports no usable block size."
            : $"The volume uses {name}, which does not support clonefile.";
        return new(name, volumeId, blockSize, supported, null, reason);
    }

    private static bool IsLinuxCopyOnWriteFileSystem(ulong magic) =>
        magic is 0x9123683E or 0x58465342 or 0xCA451A4E or 0x7461636F; // btrfs, xfs, bcachefs, ocfs2

    private static string LinuxFileSystemName(ulong magic) => magic switch
    {
        0x9123683E => "btrfs",
        0x58465342 => "xfs",
        0xCA451A4E => "bcachefs",
        0x7461636F => "ocfs2",
        0xEF53 => "ext4",
        0x01021994 => "tmpfs",
        0x794C7630 => "overlay",
        0x65735546 => "fuse",
        0x6969 => "nfs",
        0xFF534D42 => "cifs",
        0xFE534D42 => "smb3",
        0x2FC12FC1 => "zfs",
        0x52654973 => "reiserfs",
        0x3153464A => "jfs",
        0xF2F52010 => "f2fs",
        0xE0F5E1E2 => "erofs",
        0x2011BAB0 => "exfat",
        0x4D44 => "vfat",
        0x5346544E => "ntfs",
        0x15013346 => "udf",
        0x9660 => "iso9660",
        0x3434 => "nilfs2",
        0x01021997 => "9p",
        0x00C36400 => "ceph",
        0x24051905 => "ubifs",
        0x4244 => "hfs",
        0x482B => "hfsplus",
        0x9FA0 => "proc",
        0x62656572 => "sysfs",
        0x1CD1 => "devpts",
        0x0187 => "autofs",
        0x64626720 => "debugfs",
        0x74726163 => "tracefs",
        0x73636673 => "securityfs",
        0x858458F6 => "ramfs",
        0x958458F6 => "hugetlbfs",
        _ => "unknown"
    };

    [UnsupportedOSPlatform("windows")]
    private static CloneReport CopyFileUnix(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, uint cluster, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return OperatingSystem.IsMacOS()
            ? CopyFileDarwin(src, dest, lastWriteUtc, options, cluster, workerBuffer, meter, ct)
            : CopyFileLinux(src, dest, lastWriteUtc, options, cluster, workerBuffer, meter, ct);
    }

    [UnsupportedOSPlatform("windows")]
    private static CloneReport CopyFileLinux(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, uint cluster, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long threshold = Math.Max((long)cluster, options.SmallFileBytes);
        using (var input = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            long size = RandomAccess.GetLength(input);
            if (size > 0 && size >= threshold)
            {
                UnixFileMode mode = File.GetUnixFileMode(input);
                SafeFileHandle output;
                using (meter?.Time(Phase.Creation))
                    output = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    using (output)
                    {
                        bool cloned;
                        int errno;
                        using (meter?.Time(Phase.BlockClone))
                            cloned = Native.TryCloneFileLinux(input, output, out errno);
                        if (cloned)
                        {
                            // FICLONE clones the whole inode including a sub-block or unaligned tail.
                            long clonedBytes = RandomAccess.GetLength(output);
                            using (meter?.Time(Phase.Timestamps))
                            {
                                if (options.PreserveTimestamps) File.SetLastWriteTimeUtc(output, lastWriteUtc);
                                File.SetUnixFileMode(output, mode);
                            }
                            return new(1, 0, 0, clonedBytes, 0, 0);
                        }
                        if (options.Mode == CloneMode.RequireBlockClone || !IsLinuxCloneFallback(errno))
                            throw CloneFailure(errno, src, dest, linux: true);
                    }
                }
                catch
                {
                    try { File.Delete(dest); } catch { }
                    throw;
                }
                // Auto: discard our empty target before the bytewise copy recreates it with the standard path.
                try { File.Delete(dest); } catch { }
            }
        }
        return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);
    }

    [UnsupportedOSPlatform("windows")]
    private static CloneReport CopyFileDarwin(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, uint cluster, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long threshold = Math.Max((long)cluster, options.SmallFileBytes);
        long size = new FileInfo(src).Length;
        if (size == 0 || size < threshold)
            return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);

        UnixFileMode mode = File.GetUnixFileMode(src);
        bool cloned;
        int errno;
        using (meter?.Time(Phase.BlockClone))
            cloned = Native.TryCloneFileDarwin(src, dest, out errno);
        if (!cloned)
        {
            if (options.Mode == CloneMode.RequireBlockClone || !IsDarwinCloneFallback(errno))
                throw CloneFailure(errno, src, dest, linux: false);
            // clonefile failed; no destination belongs to us. Physical copy still uses CreateNew.
            return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);
        }
        try
        {
            using (meter?.Time(Phase.Timestamps))
            {
                // clonefile copies the source metadata; honor PreserveTimestamps=false and the portable
                // path's mode/ownership contract explicitly instead of trusting version differences.
                File.SetLastWriteTimeUtc(dest, options.PreserveTimestamps ? lastWriteUtc : DateTime.UtcNow);
                File.SetUnixFileMode(dest, mode);
            }
            long clonedBytes = new FileInfo(dest).Length;
            return new(1, 0, 0, clonedBytes, 0, 0);
        }
        catch
        {
            try { File.Delete(dest); } catch { }
            throw;
        }
    }

    internal static bool IsLinuxCloneFallback(int errno) =>
        errno is UnixEperm or UnixEintr or UnixExdev or UnixEinval or UnixEnotty or UnixEtxtbsy or LinuxEnosys or LinuxEopnotsupp;

    private static bool IsDarwinCloneFallback(int errno) =>
        errno is UnixEperm or UnixEintr or UnixExdev or UnixEinval or UnixEnotty or DarwinEnotsup or DarwinEnosys or DarwinEopnotsupp;

    internal static Exception CloneFailure(int errno, string source, string destination, bool linux)
    {
        string detail = new Win32Exception(errno).Message;
        string message = $"Cannot clone '{source}' to '{destination}': {detail} (errno {errno}).";
        if (errno == UnixEexist) return new IOException(message, new Win32Exception(errno));
        if (errno is UnixEperm or UnixEacces or UnixErofs)
            return new UnauthorizedAccessException(message, new Win32Exception(errno));
        if (linux
            ? errno is UnixExdev or UnixEinval or UnixEnotty or UnixEtxtbsy or LinuxEnosys or LinuxEopnotsupp
            : errno is UnixExdev or UnixEinval or UnixEnotty or DarwinEnotsup or DarwinEnosys or DarwinEopnotsupp)
            return new NotSupportedException(message, new Win32Exception(errno));
        return new IOException(message, new Win32Exception(errno));
    }
}
