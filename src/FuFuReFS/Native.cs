using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

internal static unsafe class Native
{
    private const uint BlockRefcounting = 0x08000000, DevVolume = 0x2000;
    private const uint QueryVolumeState = 0x0009023c, DuplicateExtents = 0x00098344, DuplicateExtentsEx = 0x000983E8, SetSparseCode = 0x000900C4;
    private const uint DuplicateExtentsSourceAtomic = 0x00000001;
    private const uint GetIntegrityCode = 0x0009027C, SetIntegrityCode = 0x0009C280;
    private const uint QueryAllocatedRangesCode = 0x000940CF, GetRetrievalPointersCode = 0x00090073;
    private const uint ReadFileUsnDataCode = 0x000900EB, WriteUsnCloseRecordCode = 0x000900EF;
    private const uint FlushFileDataOnly = 0x00000001;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, SequentialScan = 0x08000000;
    private const uint FileReadData = 0x00000001, FileWriteData = 0x00000002, FileReadAttributes = 0x00000080, FileWriteAttributes = 0x00000100;
    private const uint Synchronize = 0x00100000, DeleteAccess = 0x00010000;
    private const uint FileShareRead = 0x00000001, FileShareAll = 0x00000007;
    private const uint CreateNew = 1, OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint DispositionDelete = 0x00000001, DispositionPosix = 0x00000002, DispositionIgnoreReadOnly = 0x00000010;
    internal const uint Symlink = 0xa000000c, MountPoint = 0xa0000003;

    private readonly record struct VolumeCacheKey(string VolumeId, uint Serial, uint Flags, string FileSystem);
    private static readonly ConcurrentDictionary<VolumeCacheKey, VolumeCapabilities> ProbeCache = new();

    internal static VolumeCapabilities Probe(string path)
    {
        if (!OperatingSystem.IsWindows()) return ReFS.ProbeUnix(path);
        string? fs = null, id = null;
        try
        {
            var longPath = LongPath(path);
            char* fsBuf = stackalloc char[64];
            uint serial = 0, flags = 0;
            string root;
            if (!TryGetVolumeMountRoot(longPath, out root) ||
                !GetVolumeInformationW(root, 0, 0, out serial, out _, out flags, fsBuf, 64))
            {
                // SUBST drive letters can fail GetVolumePathNameW/GetVolumeInformationW with \\?\ prefixes;
                // resolve the real \\?\Volume{GUID}\ directly from an open handle on the path or its nearest ancestor.
                int firstErr = Marshal.GetLastPInvokeError();
                if (!TryResolveVolumeGuidByHandle(longPath, out root) ||
                    !GetVolumeInformationW(root, 0, 0, out serial, out _, out flags, fsBuf, 64))
                    throw new Win32Exception(firstErr != 0 ? firstErr : Marshal.GetLastPInvokeError());
            }
            fs = new string(fsBuf);
            bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
            bool refcounting = (flags & BlockRefcounting) != 0;
            if (!refcounting)
                return new(fs, null, 0, false, isRefs ? null : false,
                    isRefs ? "The volume does not report block refcounting." : $"The volume uses {fs}, which does not report block refcounting.");

            // Resolve a canonical volume identity across standard mount points, SUBST drives, and UNC/SMB3 shares.
            id = root.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ? root : ResolveVolumeId(longPath, root);

            // Keyed by canonical volume ID + serial + flags + fs so remounts or reformats immediately miss.
            var key = new VolumeCacheKey(id, serial, flags, fs);
            if (ProbeCache.TryGetValue(key, out var cached)) return cached;

            Check(GetDiskFreeSpaceW(root, out uint sectors, out uint bytes, out _, out _));
            uint cluster = checked(sectors * bytes);
            bool supported = refcounting && cluster > 0;

            // Dev Drive is a ReFS-specific property, not a prerequisite for ReFS or other block-clone filesystems (e.g. WinBtrfs / SMB3).
            bool? dev = null;
            if (isRefs)
            {
                string volRoot = id.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ? id : root;
                using var h = CreateFileW(volRoot, FileReadAttributes, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
                var query = new VolumeState { Mask = DevVolume, Version = 1 };
                dev = !h.IsInvalid && Query(h, QueryVolumeState, ref query, sizeof(VolumeState), out var state, sizeof(VolumeState), out _, 0)
                    ? (state.Flags & DevVolume) != 0 : null;
            }
            var result = new VolumeCapabilities(fs, id, cluster, supported, dev, supported ? null : "The volume reports no usable cluster size.");
            ProbeCache[key] = result;
            return result;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OverflowException or UnauthorizedAccessException)
        { return new(fs, id, 0, false, null, ex.Message); }
    }

    private static string ResolveVolumeId(string longPath, string root)
    {
        char* volBuf = stackalloc char[128];
        if (GetVolumeNameForVolumeMountPointW(root, volBuf, 128))
            return new string(volBuf);

        // SUBST drive letters fail GetVolumeNameForVolumeMountPointW; resolve the real \\?\Volume{GUID}\ via an open handle.
        if (TryResolveVolumeGuidByHandle(longPath, out var guidId))
            return guidId;

        // UNC/SMB3 shares have no local Volume GUID; normalize the share mount root (e.g. \\server\share\).
        string stripped = StripLongPrefix(root);
        if (stripped.StartsWith(@"\\", StringComparison.Ordinal))
            return stripped.EndsWith('\\') ? stripped : stripped + "\\";

        throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private static bool TryResolveVolumeGuidByHandle(string longPath, out string volumeId)
    {
        volumeId = "";
        string? probe = longPath;
        for (int depth = 0; depth < 32 && !string.IsNullOrEmpty(probe); depth++)
        {
            using var h = CreateFileW(probe, FileReadAttributes, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
            if (!h.IsInvalid)
            {
                char* stackBuf = stackalloc char[512];
                uint len = GetFinalPathNameByHandleW(h, stackBuf, 512, 1 /* VOLUME_NAME_GUID */);
                if (len is > 12 and < 512)
                {
                    var span = new ReadOnlySpan<char>(stackBuf, (int)len);
                    if (span.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                    {
                        int slash = span[11..].IndexOf('\\');
                        if (slash > 0)
                        {
                            volumeId = new string(span[..(11 + slash + 1)]);
                            return true;
                        }
                    }
                }
                return false;
            }
            string? parent = Path.GetDirectoryName(probe);
            if (parent == probe) break;
            probe = parent;
        }
        return false;
    }

    private static bool TryGetVolumeMountRoot(string longPath, out string root)
    {
        root = "";
        int cap = Math.Max(260, longPath.Length + 16);
        if (cap <= 512)
        {
            char* stackBuf = stackalloc char[512];
            if (!GetVolumePathNameW(longPath, stackBuf, 512)) return false;
            root = new string(stackBuf);
            return true;
        }
        char[] rented = ArrayPool<char>.Shared.Rent(cap);
        try
        {
            fixed (char* p = rented)
            {
                if (!GetVolumePathNameW(longPath, p, rented.Length)) return false;
                root = new string(p);
                return true;
            }
        }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }

    // Store paths are already absolute. Refuse redirection in the kernel path walk, including
    // intermediate junctions. Limit the native path to ordinary local drives on modern Windows.
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeName { internal ushort Length, Capacity; internal char* Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Size;
        internal nint Root;
        internal UnicodeName* Name;
        internal uint Attributes;
        internal nint Security, QualityOfService;
    }
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        nint* ioStatus, nint allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaSize);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);

    internal static SafeFileHandle OpenStoreFile(string longPath, bool create = false) =>
        OpenStoreFile(longPath, create, out _);

    internal static SafeFileHandle OpenStoreFile(string longPath, bool create, out FileAttributes attributes)
    {
        var native = TryStorePath(longPath, create, directory: false, out attributes);
        if (native != null) return native;
        ReFS.NoLinks(create ? Path.GetDirectoryName(longPath)! : longPath);
        if (create) return CreateNewWrite(longPath);
        var file = OpenRead(longPath);
        try { attributes = File.GetAttributes(file); return file; }
        catch { file.Dispose(); throw; }
    }

    internal static SafeFileHandle OpenStoreDirectory(string path)
    {
        var native = TryStorePath(LongPath(path), create: false, directory: true, out _);
        if (native != null) return native;
        ReFS.NoLinks(path);
        return OpenDirectoryList(path);
    }

    internal static bool TryEnsureStoreDirectory(string path)
    {
        using var handle = TryStorePath(LongPath(path), create: true, directory: true, out _);
        return handle != null;
    }

    private static SafeFileHandle? TryStorePath(string longPath, bool create, bool directory, out FileAttributes attributes,
        bool delete = false)
    {
        attributes = default;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && longPath.Length is > 7 and < 32767 &&
            longPath.StartsWith(@"\\?\", StringComparison.Ordinal) && char.IsAsciiLetter(longPath[4]) &&
            longPath[5] == ':' && longPath[6] == '\\')
        {
            const uint caseInsensitive = 0x40, dontReparse = 0x1000;
            const uint directoryOnly = 1, sequential = 4, synchronous = 0x20, nonDirectory = 0x40;
            const uint open = 1, createNew = 2, openIf = 3;
            // The kernel consumes a counted name synchronously. Avoid a second managed path per open
            // without letting exceptionally deep paths determine stack usage.
            Span<char> name = longPath.Length <= 512 ? stackalloc char[longPath.Length] : new char[longPath.Length];
            longPath.AsSpan().CopyTo(name);
            name[1] = '?'; // extended Win32 prefix -> NT object path
            fixed (char* ptr = name)
            {
                ushort bytes = checked((ushort)(name.Length * 2));
                var text = new UnicodeName { Length = bytes, Capacity = bytes, Buffer = ptr };
                var request = new ObjectAttributes { Size = (uint)sizeof(ObjectAttributes), Name = &text,
                    Attributes = caseInsensitive | dontReparse };
                nint* ioStatus = stackalloc nint[2];
                uint access = delete ? DeleteAccess | FileReadAttributes :
                    create ? (directory ? FileReadAttributes : FileReadData | FileReadAttributes | FileWriteData | FileWriteAttributes)
                    : FileReadData | FileReadAttributes; // FILE_LIST_DIRECTORY has the same value as FILE_READ_DATA.
                uint share = directory ? FileShareAll : create ? 0 : FileShareRead;
                uint disposition = !create ? open : directory ? openIf : createNew;
                int status = NtCreateFile(out var handle, access | Synchronize, ref request, ioStatus, 0,
                    FileAttributeNormal, share, disposition, synchronous | (directory ? directoryOnly : sequential | nonDirectory), 0, 0);
                if (status == 0)
                {
                    if (create && !directory) return handle;
                    try
                    {
                        attributes = File.GetAttributes(handle);
                        if ((attributes & FileAttributes.ReparsePoint) == 0) return handle;
                        throw new IOException("Root paths must not pass through links: " + longPath);
                    }
                    catch { handle.Dispose(); throw; }
                }
                handle.Dispose();
                if (status == unchecked((int)0xC000050B)) throw new IOException("Root paths must not pass through links: " + longPath);
                int error = RtlNtStatusToDosError(status);
                if (error is not (1 or 50 or 87 or 120)) throw IoError(error, longPath);
            }
        }
        return null;
    }

    internal static SafeFileHandle OpenRead(string longPath)
    {
        var h = CreateFileW(longPath, FileReadData | FileReadAttributes | Synchronize, FileShareRead, 0, OpenExisting, SequentialScan, 0);
        if (!h.IsInvalid) return h;
        int err = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw IoError(err, longPath);
    }

    internal static SafeFileHandle CreateNewWrite(string longPath, bool readBack = false)
    {
        // Include FileReadData|FileReadAttributes on exclusive CreateNew handles so lazy ReFS integrity stream
        // synchronization (FSCTL_SET_INTEGRITY_INFORMATION) can succeed in place without reopening the path.
        uint access = FileReadData | FileReadAttributes | FileWriteData | FileWriteAttributes | Synchronize;
        var h = CreateFileW(longPath, access, 0, 0, CreateNew, SequentialScan, 0);
        if (!h.IsInvalid) return h;
        int err = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw IoError(err, longPath);
    }

    internal static long GetFileSize(SafeFileHandle handle)
    {
        Check(GetFileSizeEx(handle, out long size));
        return size;
    }

    internal static void SetEndOfFile(SafeFileHandle handle, long size)
    {
        var info = new FileEndOfFileInfo { EndOfFile = size };
        Check(SetEndOfFileInfo(handle, 6 /* FileEndOfFileInfo */, ref info, sizeof(FileEndOfFileInfo)));
    }

    internal static void TrySetAllocationSize(SafeFileHandle handle, long size)
    {
        var info = new FileAllocationInfo { AllocationSize = size };
        _ = SetAllocationInfo(handle, 5 /* FileAllocationInfo */, ref info, sizeof(FileAllocationInfo));
    }

    internal static void TrySetSparse(SafeFileHandle handle)
    {
        var buf = new FileSetSparseBuffer { SetSparse = 1 };
        _ = SetSparseIo(handle, SetSparseCode, ref buf, sizeof(FileSetSparseBuffer), 0, 0, out _, 0);
    }

    internal static void SetLastWriteTime(SafeFileHandle handle, long fileTimeUtc, FileAttributes? attributes = null)
    {
        // Zero fields leave CreationTime/LastAccessTime/ChangeTime/Attributes untouched without extra FCB state updates.
        // Explicitly empty portable flags must clear the default archive bit. Zero means leave unchanged.
        var info = new FileBasicInfo { LastWriteTime = fileTimeUtc,
            FileAttributes = attributes is null ? 0u : (uint)(attributes == 0 ? FileAttributes.Normal : attributes.Value) };
        Check(SetBasicInfo(handle, 0 /* FileBasicInfo */, ref info, sizeof(FileBasicInfo)));
    }

    internal static void SeekBegin(SafeFileHandle handle, long offset) => Check(SetFilePointerEx(handle, offset, out _, 0));

    internal static int ReadSequential(SafeFileHandle handle, byte[] buffer, int count)
    {
        fixed (byte* p = buffer)
        {
            Check(ReadFile(handle, p, (uint)count, out uint read, 0));
            return (int)read;
        }
    }

    internal static void WriteSequential(SafeFileHandle handle, byte[] buffer, int count)
    {
        int offset = 0;
        fixed (byte* p = buffer)
        {
            while (offset < count)
            {
                Check(WriteFile(handle, p + offset, (uint)(count - offset), out uint written, 0));
                if (written == 0) throw new IOException("WriteFile made no progress.");
                offset += (int)written;
            }
        }
    }

    private static readonly ulong AllocationGranularity = GetAllocationGranularity();

    private static ulong GetAllocationGranularity()
    {
        if (!OperatingSystem.IsWindows()) return 65536;
        GetSystemInfo(out var info);
        return info.AllocationGranularity > 0 ? info.AllocationGranularity : 65536u;
    }

    // Flush dirty OS cache pages of a read-only source via a read-only view (reflink-copy / CopyOnWrite#12 mitigation).
    internal static void FlushSourceView(SafeFileHandle source, long offset, long length)
    {
        if (length <= 0) return;
        long fileLen;
        if (!GetFileSizeEx(source, out fileLen) || fileLen <= 0) return;
        long end = Math.Min(fileLen, checked(offset + length));
        if (end <= offset) return;
        nint map = CreateFileMappingW(source, 0, 0x02 /* PAGE_READONLY */, 0, 0, 0);
        if (map == 0) return;
        try
        {
            const long maxView = 64L * 1024 * 1024;
            long gran = (long)AllocationGranularity;
            long viewStart = offset - offset % gran;
            while (viewStart < end)
            {
                nuint viewLen = (nuint)Math.Min(maxView, end - viewStart);
                nint ptr = MapViewOfFile(map, 0x04 /* FILE_MAP_READ */, (uint)(viewStart >> 32), (uint)viewStart, viewLen);
                if (ptr != 0)
                {
                    try { _ = FlushViewOfFile(ptr, viewLen); }
                    finally { _ = UnmapViewOfFile(ptr); }
                }
                viewStart += (long)viewLen;
            }
        }
        finally { _ = CloseHandle(map); }
    }

    // ReFS requires source and destination integrity stream settings to match, and FSCTL_SET_INTEGRITY_INFORMATION
    // must be issued while the destination file is zero-sized on a handle with FILE_READ_DATA | FILE_WRITE_DATA.
    internal static bool TrySyncIntegrityInformation(SafeFileHandle source, SafeFileHandle destination)
    {
        if (!GetIntegrityIo(source, GetIntegrityCode, 0, 0, out var srcInfo, sizeof(IntegrityGetInfo), out _, 0))
            return false;
        if (GetIntegrityIo(destination, GetIntegrityCode, 0, 0, out var dstInfo, sizeof(IntegrityGetInfo), out _, 0) &&
            srcInfo.ChecksumAlgorithm == dstInfo.ChecksumAlgorithm && srcInfo.Flags == dstInfo.Flags)
            return false;
        SetEndOfFile(destination, 0);
        var set = new IntegritySetInfo { ChecksumAlgorithm = srcInfo.ChecksumAlgorithm, Reserved = srcInfo.Reserved, Flags = srcInfo.Flags };
        return SetIntegrityIo(destination, SetIntegrityCode, ref set, sizeof(IntegritySetInfo), 0, 0, out _, 0);
    }

    internal readonly record struct ExtentRun(long StartVcn, long NextVcn, long Lcn);

    internal static bool TryGetRetrievalPointers(SafeFileHandle handle, out ExtentRun[] runs)
    {
        runs = [];
        long startVcn = 0;
        var list = new List<ExtentRun>(8);
        byte[] rented = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            fixed (byte* p = rented)
            {
                while (true)
                {
                    bool ok = GetRetrievalPointersIo(handle, GetRetrievalPointersCode, ref startVcn, sizeof(long),
                        p, rented.Length, out uint bytesReturned, 0);
                    int err = ok ? 0 : Marshal.GetLastPInvokeError();
                    if (!ok && err != 234 /* ERROR_MORE_DATA */)
                        return err == 38 /* ERROR_HANDLE_EOF */ && list.Count == 0;
                    if (bytesReturned < 16) break;
                    uint extentCount = *(uint*)p;
                    long currentVcn = *(long*)(p + 8);
                    int offset = 16;
                    for (uint i = 0; i < extentCount && offset + 16 <= bytesReturned; i++)
                    {
                        long nextVcn = *(long*)(p + offset);
                        long lcn = *(long*)(p + offset + 8);
                        if (nextVcn <= currentVcn) return false;
                        list.Add(new(currentVcn, nextVcn, lcn));
                        currentVcn = nextVcn;
                        offset += 16;
                    }
                    if (err == 234 && list.Count > 0)
                    {
                        long nextStart = list[^1].NextVcn;
                        if (nextStart <= startVcn) return false;
                        startVcn = nextStart;
                    }
                    else break;
                }
            }
            runs = list.ToArray();
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    internal static bool TryCopySparseWindows(SafeFileHandle input, SafeFileHandle output, long size, byte[] buffer, CancellationToken ct)
    {
        TrySetSparse(output);
        SetEndOfFile(output, size);
        var ranges = new FileAllocatedRange[64];
        long cursor = 0;
        bool firstCall = true;
        fixed (FileAllocatedRange* pOut = ranges)
        {
            while (cursor < size)
            {
                ct.ThrowIfCancellationRequested();
                var query = new FileAllocatedRange { Offset = cursor, Length = size - cursor };
                bool ok = QueryAllocatedRangesIo(input, QueryAllocatedRangesCode, ref query, sizeof(FileAllocatedRange),
                    pOut, ranges.Length * sizeof(FileAllocatedRange), out uint returned, 0);
                int err = ok ? 0 : Marshal.GetLastPInvokeError();
                if (!ok && err != 234 /* ERROR_MORE_DATA */)
                {
                    if (firstCall)
                    {
                        SetEndOfFile(output, 0);
                        return false;
                    }
                    throw new Win32Exception(err);
                }
                firstCall = false;
                int count = (int)(returned / (uint)sizeof(FileAllocatedRange));
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    long off = ranges[i].Offset;
                    long len = ranges[i].Length;
                    if (off < cursor || len < 0 || off > size) throw new InvalidDataException("Invalid allocated sparse range.");
                    if (len == 0) continue;
                    long end = Math.Min(size, checked(off + len));
                    long remain = end - off;
                    SeekBegin(input, off);
                    SeekBegin(output, off);
                    while (remain > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int want = (int)Math.Min(buffer.Length, remain);
                        int read = ReadSequential(input, buffer, want);
                        if (read == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                        WriteSequential(output, buffer, read);
                        remain -= read;
                    }
                    cursor = end;
                }
                if (ok) break;
            }
        }
        return true;
    }

    internal static bool TryReadFileUsn(SafeFileHandle handle, out long usn)
    {
        usn = 0;
        var opt = new ReadFileUsnDataInput { MinMajorVersion = 2, MaxMajorVersion = 3 };
        byte* buf = stackalloc byte[1024];
        if (!ReadFileUsnIo(handle, ReadFileUsnDataCode, ref opt, sizeof(ReadFileUsnDataInput), buf, 1024, out uint ret, 0))
            return false;
        if (ret < 60) return false;
        ushort major = *(ushort*)(buf + 4);
        if (major == 3 && ret >= 76) { usn = *(long*)(buf + 40); return usn > 0; }
        if (major == 2 && ret >= 60) { usn = *(long*)(buf + 24); return usn > 0; }
        return false;
    }

    internal static bool TryEstablishFileUsn(SafeFileHandle handle, bool flushPageCache, out long usn)
    {
        usn = 0;
        if (flushPageCache)
        {
            // Flush dirty cache pages back to the filesystem without forcing a hardware barrier (BuildXL pattern).
            IoStatusBlock iosb = default;
            _ = NtFlushBuffersFileEx(handle, FlushFileDataOnly, 0, 0, &iosb);
        }
        long writtenUsn = 0;
        if (!WriteUsnCloseIo(handle, WriteUsnCloseRecordCode, 0, 0, &writtenUsn, sizeof(long), out uint ret, 0) ||
            ret < sizeof(long) || writtenUsn <= 0)
            return false;
        usn = writtenUsn;
        return true;
    }

    internal static SafeFileHandle OpenReadShareDelete(string longPath, bool tryWrite)
    {
        uint share = FileShareRead | 0x00000004u /* FILE_SHARE_DELETE */;
        if (tryWrite)
        {
            var rw = CreateFileW(longPath, FileReadData | FileWriteData | FileReadAttributes | Synchronize, share, 0, OpenExisting, 0, 0);
            if (!rw.IsInvalid) return rw;
            rw.Dispose();
        }
        var ro = CreateFileW(longPath, FileReadData | FileReadAttributes | Synchronize, share, 0, OpenExisting, 0, 0);
        if (!ro.IsInvalid) return ro;
        int err = Marshal.GetLastPInvokeError();
        ro.Dispose();
        throw IoError(err, longPath);
    }

    internal static SafeFileHandle OpenExistingReadWriteExclusive(string longPath)
    {
        var h = CreateFileW(longPath, FileReadData | FileWriteData | FileReadAttributes | FileWriteAttributes | Synchronize,
            0, 0, OpenExisting, SequentialScan, 0);
        if (!h.IsInvalid) return h;
        int err = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw IoError(err, longPath);
    }

    internal static void CloneRanges(SafeFileHandle source, SafeFileHandle destination, long aligned, CancellationToken ct,
        long sourceOffset = 0, long destinationOffset = 0, bool atomicSource = false, bool flushSource = false)
    {
        if (flushSource && aligned > 0) FlushSourceView(source, sourceOffset, aligned);
        nint srcHandle = source.DangerousGetHandle();
        bool tryEx = atomicSource;
        for (long offset = 0; offset < aligned;)
        {
            ct.ThrowIfCancellationRequested();
            long count = Math.Min(1L << 30, aligned - offset);
            long from = checked(sourceOffset + offset), to = checked(destinationOffset + offset);
            if (tryEx)
            {
                var exRange = new DuplicateEx
                {
                    StructSize = (nuint)sizeof(DuplicateEx), Source = srcHandle,
                    From = from, To = to, Length = count, Flags = DuplicateExtentsSourceAtomic
                };
                if (DuplicateRangesEx(destination, DuplicateExtentsEx, ref exRange, sizeof(DuplicateEx), 0, 0, out _, 0))
                {
                    offset += count;
                    continue;
                }
                int err = Marshal.GetLastPInvokeError();
                if (err is not (1 or 50 or 87)) throw new Win32Exception(err);
                // Fall back to standard IOCTL once; if the failure was e.g. integrity mismatch (50/87),
                // the legacy call fails identically and surfaces the exact error for recovery/fallback.
                tryEx = false;
            }
            var range = new Duplicate { Source = srcHandle, From = from, To = to, Length = count };
            Check(DuplicateRanges(destination, DuplicateExtents, ref range, sizeof(Duplicate), 0, 0, out _, 0));
            offset += count;
        }
        GC.KeepAlive(source);
    }

    // Unlike Directory.CreateDirectory, these calls fail if the last component already exists.
    internal static void NewDirectory(string path)
    {
        bool ok = OperatingSystem.IsWindows() ? CreateDirectoryW(LongPath(path), 0) : mkdir(path, 0x1ff) == 0;
        if (!ok) throw IoError(Marshal.GetLastPInvokeError(), path, "Cannot create a new directory: ");
    }

    internal static void NewDirectoryLong(string longPath)
    {
        if (!CreateDirectoryW(longPath, 0))
            throw IoError(Marshal.GetLastPInvokeError(), longPath, "Cannot create a new directory: ");
    }

    // A private incremental repair must remove the exact object it inspected. Never close and
    // retry by name if this filesystem cannot honor the guarded open or POSIX disposition.
    internal static void DeleteVerified(string path, Guid expected, bool directory)
    {
        using var handle = TryStorePath(LongPath(path), false, directory, out _, delete: true);
        if (handle == null || expected == Guid.Empty || TryFileIdentity(handle) != expected)
            throw new IOException("Cannot confirm entry identity for repair: " + path);
        var disp = new FileDispositionInfoEx { Flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly };
        if (!SetDispositionInfoEx(handle, 21, ref disp, sizeof(FileDispositionInfoEx)))
            throw IoError(Marshal.GetLastPInvokeError(), path);
    }

    internal static void DeleteEntryWindows(string longPath, bool isDirectory)
    {
        uint flags = OpenReparsePoint | (isDirectory ? BackupSemantics : 0u);
        using var h = CreateFileW(longPath, DeleteAccess, FileShareAll, 0, OpenExisting, flags, 0);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err is 2 or 3) return; // Already absent.
            FallbackDeleteWindows(longPath, isDirectory);
            return;
        }
        var disp = new FileDispositionInfoEx { Flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly };
        if (SetDispositionInfoEx(h, 21 /* FileDispositionInfoEx */, ref disp, sizeof(FileDispositionInfoEx)))
            return;
        // Older filesystems/volumes may not support POSIX disposition; fall back cleanly.
        h.Dispose();
        FallbackDeleteWindows(longPath, isDirectory);
    }

    private static void FallbackDeleteWindows(string longPath, bool isDirectory)
    {
        string path = StripLongPrefix(longPath);
        if (isDirectory)
        {
            if (Directory.Exists(path)) Directory.Delete(path);
        }
        else if (File.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if (!attrs.HasFlag(FileAttributes.ReparsePoint) && attrs.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
    }

    internal static bool ParentInsideSource(string source, string destinationParent)
    {
        // Lexical checks miss aliases such as drive letters vs. volume GUIDs or short NTFS names.
        string root = FinalDirectory(source).TrimEnd('\\');
        string parent = FinalDirectory(destinationParent).TrimEnd('\\');
        return parent.Equals(root, StringComparison.OrdinalIgnoreCase) || parent.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string FinalDirectory(string path)
    {
        using var h = CreateFileW(LongPath(path), FileReadAttributes, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
        Check(!h.IsInvalid);
        char* stackBuf = stackalloc char[512];
        uint length = GetFinalPathNameByHandleW(h, stackBuf, 512, 2); // VOLUME_NAME_NT
        Check(length != 0);
        if (length < 512) return new string(stackBuf, 0, (int)length);
        char[] rented = ArrayPool<char>.Shared.Rent(checked((int)length + 1));
        try
        {
            fixed (char* p = rented)
            {
                length = GetFinalPathNameByHandleW(h, p, (uint)rented.Length, 2);
                Check(length != 0);
                return new string(p, 0, (int)length);
            }
        }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }

    internal static uint LinkTag(string path)
    {
        using var handle = OpenLink(path, 0);
        byte[] data = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            fixed (byte* p = data)
            {
                Check(Reparse(handle, 0x900a8, null, 0, p, 16 * 1024, out _, 0));
                return *(uint*)p;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    internal static void Junction(string path, string target)
    {
        var full = Path.GetFullPath(target);
        var raw = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + full[4..]
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + full[2..] : @"\??\" + full;
        var substitute = Encoding.Unicode.GetBytes(raw);
        var display = Encoding.Unicode.GetBytes(full);
        var data = new byte[20 + substitute.Length + display.Length];
        BitConverter.GetBytes(MountPoint).CopyTo(data, 0);
        void Set(int i, int n) => BitConverter.GetBytes(checked((ushort)n)).CopyTo(data, i);
        Set(4, data.Length - 8); Set(10, substitute.Length); Set(12, substitute.Length + 2); Set(14, display.Length);
        substitute.CopyTo(data, 16); display.CopyTo(data, 18 + substitute.Length);
        NewDirectory(path);
        try
        {
            using var h = OpenLink(path, 0x40000000);
            fixed (byte* p = data) Check(Reparse(h, 0x900a4, p, data.Length, null, 0, out _, 0));
        }
        catch { Directory.Delete(path); throw; }
    }

    internal static SafeFileHandle OpenDirectoryList(string path) => OpenLink(path, FileReadData | FileReadAttributes);

    // Used while the newly created destination is still open exclusively. No second path lookup.
    internal static Guid? TryFileIdentity(SafeFileHandle handle) => TryFileIdentity(handle, out _);

    internal static Guid? TryFileIdentity(SafeFileHandle handle, out ulong volume)
    {
        bool valid = GetFileInformationByHandleEx(handle, 18, out var info, sizeof(FileIdInfo));
        volume = valid ? info.VolumeSerial : 0;
        return valid && info.Id != Guid.Empty ? info.Id : null;
    }

    internal static Guid FileIdentity(string path)
    {
        using var h = OpenLink(path, FileReadAttributes);
        Check(GetFileInformationByHandleEx(h, 18, out var info, sizeof(FileIdInfo)));
        return info.Id;
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileIdInfo { public ulong VolumeSerial; public Guid Id; }
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, out FileIdInfo info, int size);

    private static SafeFileHandle OpenLink(string path, uint access)
    {
        var h = CreateFileW(LongPath(path), access, FileShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (!h.IsInvalid) return h;
        var error = Marshal.GetLastPInvokeError(); h.Dispose(); throw new Win32Exception(error);
    }

    internal static string LongPath(string path) => !OperatingSystem.IsWindows() ? path
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    internal static string StripLongPrefix(string longPath) =>
        longPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + longPath[8..]
        : longPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? longPath[4..] : longPath;

    private const ulong FicloneRequest = 0x40049409;
    private const ulong FicloneRangeRequest = 0x4020940D;
    private const ulong FidedupeRangeRequest = 0xC0189436;
    private const ulong XfsGeometryRequest = 0x8070587C;
    private const uint XfsGeometryReflinkFlag = 0x100000;
    private const uint CloneNoOwnerCopy = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxFileCloneRange
    {
        public long SrcFd;
        public ulong SrcOffset;
        public ulong SrcLength;
        public ulong DestOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxFileDedupeRangeHeader
    {
        public ulong SrcOffset;
        public ulong SrcLength;
        public ushort DestCount;
        public ushort Reserved1;
        public uint Reserved2;
        public long DestFd;
        public ulong DestOffset;
        public ulong BytesDeduped;
        public int Status;
        public uint Reserved3;
    }

    // FICLONE takes the source descriptor by value and clones the complete file into the destination.
    internal static bool TryCloneFileLinux(SafeFileHandle source, SafeFileHandle destination, out int errno)
    {
        int sourceFd = source.DangerousGetHandle().ToInt32();
        int destinationFd = destination.DangerousGetHandle().ToInt32();
        while (true)
        {
            int result = Ioctl(destinationFd, (nuint)FicloneRequest, unchecked((nuint)(uint)sourceFd));
            if (result == 0) { errno = 0; return true; }
            errno = Marshal.GetLastPInvokeError();
            if (errno != 4) return false; // Retry EINTR.
        }
    }

    // FICLONERANGE clones a block-aligned byte span on Linux CoW filesystems (btrfs, xfs reflink, bcachefs, ocfs2).
    internal static bool TryCloneRangeLinux(SafeFileHandle source, SafeFileHandle destination,
        long sourceOffset, long destinationOffset, long length, out int errno)
    {
        var args = new LinuxFileCloneRange
        {
            SrcFd = source.DangerousGetHandle().ToInt32(),
            SrcOffset = checked((ulong)sourceOffset),
            SrcLength = checked((ulong)length),
            DestOffset = checked((ulong)destinationOffset)
        };
        int destinationFd = destination.DangerousGetHandle().ToInt32();
        while (true)
        {
            int result = Ioctl(destinationFd, (nuint)FicloneRangeRequest, (nuint)(&args));
            if (result == 0) { GC.KeepAlive(source); errno = 0; return true; }
            errno = Marshal.GetLastPInvokeError();
            if (errno != 4) { GC.KeepAlive(source); return false; } // Retry EINTR.
        }
    }

    // FIDEDUPERANGE atomically verifies byte equality and deduplicates aligned extents inside the Linux kernel.
    // Returns (ok, bytesDeduped, status, errno) where status: 0 = SAME, 1 = DIFFERS, <0 = -errno.
    internal static bool TryDedupeRangeLinux(SafeFileHandle source, SafeFileHandle destination,
        long offset, long length, out long bytesDeduped, out int status, out int errno)
    {
        var req = new LinuxFileDedupeRangeHeader
        {
            SrcOffset = checked((ulong)offset),
            SrcLength = checked((ulong)length),
            DestCount = 1,
            DestFd = destination.DangerousGetHandle().ToInt32(),
            DestOffset = checked((ulong)offset)
        };
        int sourceFd = source.DangerousGetHandle().ToInt32();
        while (true)
        {
            int result = Ioctl(sourceFd, (nuint)FidedupeRangeRequest, (nuint)(&req));
            if (result == 0)
            {
                GC.KeepAlive(destination);
                bytesDeduped = checked((long)req.BytesDeduped);
                status = req.Status;
                errno = 0;
                return true;
            }
            errno = Marshal.GetLastPInvokeError();
            if (errno != 4)
            {
                GC.KeepAlive(destination);
                bytesDeduped = 0;
                status = 0;
                return false;
            }
        }
    }

    // clonefile(2) creates the destination and fails if it already exists. CLONE_NOOWNERCOPY
    // matches the portable path's ownership rules and avoids EPERM when cloning another user's readable file.
    internal static bool TryCloneFileDarwin(string source, string destination, out int errno)
    {
        int result = DarwinCloneFile(source, destination, CloneNoOwnerCopy);
        if (result == 0) { errno = 0; return true; }
        errno = Marshal.GetLastPInvokeError();
        return false;
    }

    internal static bool TryGetLinuxStatFs(string path, out ulong type, out long blockSize, out long fragmentSize,
        out ulong fsid, out int errno)
    {
        byte* buffer = stackalloc byte[256];
        if (StatFs(path, buffer) != 0)
        {
            type = 0; blockSize = 0; fragmentSize = 0; fsid = 0;
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        errno = 0;
        if (IntPtr.Size == sizeof(long))
        {
            // Linux 64-bit statfs: f_type, f_bsize, ..., f_fsid, ..., f_frsize.
            type = *(ulong*)buffer;
            blockSize = *(long*)(buffer + 8);
            fsid = *(ulong*)(buffer + 56);
            fragmentSize = *(long*)(buffer + 72);
        }
        else
        {
            type = *(uint*)buffer;
            blockSize = *(uint*)(buffer + 4);
            fragmentSize = blockSize;
            fsid = 0;
        }
        return true;
    }

    // XFS can be formatted without reflink; FSGEOMETRY reports that before a clone is attempted.
    // Opening without blocking or leaking the descriptor keeps probing a read-only operation.
    internal static bool TryGetXfsReflink(string path, out bool hasReflink)
    {
        hasReflink = true;
        const int openReadOnly = 0, openNonBlock = 0x800, openCloseOnExec = 0x80000;
        int fd = OpenPath(path, openReadOnly | openNonBlock | openCloseOnExec);
        if (fd < 0) return false;
        try
        {
            byte* buffer = stackalloc byte[112];
            new Span<byte>(buffer, 112).Clear();
            if (Ioctl(fd, (nuint)XfsGeometryRequest, (nuint)buffer) != 0) return false;
            hasReflink = (*(uint*)(buffer + 92) & XfsGeometryReflinkFlag) != 0;
            return true;
        }
        finally { _ = CloseFd(fd); }
    }

    internal static bool TryGetLinuxDeviceId(string path, out ulong device)
    {
        byte* buffer = stackalloc byte[512];
        if (StatPath(path, buffer) != 0) { device = 0; return false; }
        // st_dev is the leading member of struct stat on Linux (64-bit dev_t on supported ABIs).
        device = *(ulong*)buffer;
        return true;
    }

    internal static bool TryGetDarwinStatFs(string path, out uint blockSize, out string fileSystem,
        out string mountPoint, out string mountFrom, out int errno)
    {
        byte* buffer = stackalloc byte[2304];
        new Span<byte>(buffer, 2304).Clear();
        // On Intel macOS the unsuffixed statfs still returns the legacy layout.
        int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? DarwinStatFs64(path, buffer) : StatFs(path, buffer);
        if (result != 0)
        {
            blockSize = 0; fileSystem = mountPoint = mountFrom = "";
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        errno = 0;
        blockSize = *(uint*)buffer;
        fileSystem = ReadUtf8(buffer, 72, 16);
        mountPoint = ReadUtf8(buffer, 88, 1024);
        mountFrom = ReadUtf8(buffer, 1112, 1024);
        return true;
    }

    private static string ReadUtf8(byte* buffer, int offset, int maxLength)
    {
        var span = new ReadOnlySpan<byte>(buffer + offset, maxLength);
        int length = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(length < 0 ? span : span[..length]);
    }

    private static IOException IoError(int win32Error, string path, string prefix = "") =>
        win32Error switch
        {
            2 => new FileNotFoundException(prefix + path, path),
            3 => new DirectoryNotFoundException(prefix + path),
            5 => new IOException(prefix + path, new UnauthorizedAccessException(path)),
            _ => new IOException(prefix + path, new Win32Exception(win32Error))
        };

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    [StructLayout(LayoutKind.Sequential)] private struct VolumeState { public uint Flags, Mask, Version, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Duplicate { public nint Source; public long From, To, Length; }
    [StructLayout(LayoutKind.Sequential)] private struct DuplicateEx { public nuint StructSize; public nint Source; public long From, To, Length; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct IntegrityGetInfo { public ushort ChecksumAlgorithm, Reserved; public uint Flags, ChecksumChunkSizeInBytes, ClusterSizeInBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct IntegritySetInfo { public ushort ChecksumAlgorithm, Reserved; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct SystemInfo { public uint OemId, PageSize; public nint MinApp, MaxApp, ActiveMask; public uint ProcessorCount, ProcessorType, AllocationGranularity; public ushort Level, Revision; }
    [StructLayout(LayoutKind.Sequential)] private struct FileBasicInfo { public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime; public uint FileAttributes; }
    [StructLayout(LayoutKind.Sequential)] private struct FileEndOfFileInfo { public long EndOfFile; }
    [StructLayout(LayoutKind.Sequential)] private struct FileAllocationInfo { public long AllocationSize; }
    [StructLayout(LayoutKind.Sequential)] private struct FileDispositionInfoEx { public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct FileSetSparseBuffer { public byte SetSparse; }
    [StructLayout(LayoutKind.Sequential)] private struct FileAllocatedRange { public long Offset, Length; }
    [StructLayout(LayoutKind.Sequential)] private struct ReadFileUsnDataInput { public ushort MinMajorVersion, MaxMajorVersion; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public nint Status; public nuint Information; }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumePathNameW(string path, char* root, int count);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeInformationW(string root, nint label, int labelSize, out uint serial, out uint max, out uint flags, char* fs, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, char* name, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateDirectoryW(string path, nint sa);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileSizeEx(SafeFileHandle h, out long size);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long pos, uint method);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte* buf, uint count, out uint read, nint ov);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, byte* buf, uint count, out uint written, nint ov);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetBasicInfo(SafeFileHandle h, int cls, ref FileBasicInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetEndOfFileInfo(SafeFileHandle h, int cls, ref FileEndOfFileInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetAllocationInfo(SafeFileHandle h, int cls, ref FileAllocationInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetDispositionInfoEx(SafeFileHandle h, int cls, ref FileDispositionInfoEx info, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, char* path, uint size, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)] private static extern int Ioctl(int fd, nuint request, nuint arg);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int CloseFd(int fd);
    [DllImport("libc", EntryPoint = "clonefile", SetLastError = true)] private static extern int DarwinCloneFile([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);
    [DllImport("libc", EntryPoint = "statfs$INODE64", SetLastError = true)] private static extern int DarwinStatFs64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);
    [DllImport("libc", EntryPoint = "statfs", SetLastError = true)] private static extern int StatFs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);
    [DllImport("libc", EntryPoint = "stat", SetLastError = true)] private static extern int StatPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool Query(SafeFileHandle h, uint code, ref VolumeState input, int size, out VolumeState output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool DuplicateRanges(SafeFileHandle h, uint code, ref Duplicate input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool DuplicateRangesEx(SafeFileHandle h, uint code, ref DuplicateEx input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool GetIntegrityIo(SafeFileHandle h, uint code, nint input, int size, out IntegrityGetInfo output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool SetIntegrityIo(SafeFileHandle h, uint code, ref IntegritySetInfo input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool SetSparseIo(SafeFileHandle h, uint code, ref FileSetSparseBuffer input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool GetRetrievalPointersIo(SafeFileHandle h, uint code, ref long startVcn, int size, byte* output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool QueryAllocatedRangesIo(SafeFileHandle h, uint code, ref FileAllocatedRange input, int size, FileAllocatedRange* output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool ReadFileUsnIo(SafeFileHandle h, uint code, ref ReadFileUsnDataInput input, int size, byte* output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool WriteUsnCloseIo(SafeFileHandle h, uint code, nint input, int size, long* output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool Reparse(SafeFileHandle h, uint code, byte* input, int size, byte* output, int capacity, out uint written, nint overlapped);
    [DllImport("ntdll", ExactSpelling = true)] private static extern int NtFlushBuffersFileEx(SafeFileHandle h, uint flags, nint parameters, uint parametersSize, IoStatusBlock* ioStatusBlock);
    [DllImport("kernel32", ExactSpelling = true)] private static extern void GetSystemInfo(out SystemInfo info);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern nint CreateFileMappingW(SafeFileHandle h, nint sa, uint protect, uint maxHi, uint maxLo, nint name);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern nint MapViewOfFile(nint map, uint access, uint offHi, uint offLo, nuint bytes);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool FlushViewOfFile(nint addr, nuint bytes);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool UnmapViewOfFile(nint addr);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool CloseHandle(nint h);
}
