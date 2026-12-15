using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

// FILE_ID_EXTD_DIR_INFO carries the same 128-bit file identity as USN_RECORD_V3.
// Read it with the directory metadata, avoiding a second open/query/close for every entry.
internal static class DirectoryIdentities
{
    internal readonly record struct Entry(string Name, FileAttributes Attributes, Guid? Id, long Length, long UtcTicks)
    {
        internal bool Directory => (Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        internal bool Link => (Attributes & FileAttributes.ReparsePoint) != 0;
    }

    internal static void Visit(string path, Action<Entry> visit, CancellationToken ct, bool rejectLinks = false)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && VisitWindows(path, visit, ct, rejectLinks: rejectLinks)) return;
        if (rejectLinks) ReFS.NoLinks(path);
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos("*", ReFS.AllEntries))
        {
            ct.ThrowIfCancellationRequested();
            Guid? id = OperatingSystem.IsWindows() ? Native.FileIdentity(item.FullName) : null;
            visit(new(item.Name, item.Attributes, id,
                item is FileInfo f && !item.Attributes.HasFlag(FileAttributes.ReparsePoint) ? f.Length : 0,
                item.LastWriteTimeUtc.Ticks));
        }
    }

    internal static bool VisitWindows(string path, Action<Entry> visit, CancellationToken ct, long maxEntries = long.MaxValue,
        bool rejectLinks = false)
    {
        const int fileIdExtdDirectoryInfo = 19, header = 88, capacity = 64 * 1024;
        using var handle = rejectLinks ? Native.OpenStoreDirectory(path) : Native.OpenDirectoryList(path);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            bool first = true;
            while (true)
            {
                if (!GetFileInformationByHandleEx(handle, fileIdExtdDirectoryInfo, buffer, capacity))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == 18) return true; // ERROR_NO_MORE_FILES
                    if (first && error is 1 or 50 or 87 or 124) return false;
                    throw new Win32Exception(error);
                }
                first = false;
                for (int offset = 0; ; )
                {
                    ct.ThrowIfCancellationRequested();
                    var span = buffer.AsSpan(offset, capacity - offset);
                    int next = BitConverter.ToInt32(span), bytes = BitConverter.ToInt32(span[60..]);
                    if (bytes <= 0 || (bytes & 1) != 0 || bytes > span.Length - header ||
                        next != 0 && (next < header + bytes || next > span.Length - header))
                        throw new InvalidDataException("Malformed FILE_ID_EXTD_DIR_INFO.");
                    var chars = MemoryMarshal.Cast<byte, char>(span.Slice(header, bytes));
                    if (!chars.SequenceEqual(".") && !chars.SequenceEqual(".."))
                    {
                        if (--maxEntries < 0) return false;
                        var id = new Guid(span.Slice(72, 16));
                        if (id == Guid.Empty) throw new InvalidDataException("No usable file ID.");
                        visit(new(new string(chars), (FileAttributes)BitConverter.ToUInt32(span[56..]), id,
                            BitConverter.ToInt64(span[40..]), DateTime.FromFileTimeUtc(BitConverter.ToInt64(span[24..])).Ticks));
                    }
                    if (next == 0) break;
                    offset += next;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, [Out] byte[] info, int size);
}
