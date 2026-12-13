using System.ComponentModel;
using System.Runtime.InteropServices;
using FuFuReFS;
using Microsoft.Win32.SafeHandles;

// Diagnostic only. Never creates or resizes a journal. Only print records matching our test file ID.
internal static class RefsChecks
{
    public static void Run(string drive)
    {
        if (drive != Path.GetPathRoot(drive) || !ReFS.Probe(drive).SupportsBlockCloning)
            throw new ArgumentException("Supply a mounted ReFS drive root.");
        var root = Directory.CreateDirectory(Path.Combine(drive, "ff-check-" + Guid.NewGuid().ToString("N")));
        try
        {
            string src = root.CreateSubdirectory("src").FullName;
            string dst = Path.Combine(root.FullName, "dst");
            string original = Path.Combine(src, "same"), copy = Path.Combine(dst, "same");
            File.WriteAllText(original, "AAA");
            ReFS.CloneDirectory(src, dst);
            File.WriteAllText(copy, "BBB");
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(original));
            var sync = ReFS.SyncDirectory(src, dst);
            Console.WriteLine($"same length + mtime: unchanged={sync.UnchangedFiles}, source={File.ReadAllText(original)}, destination={File.ReadAllText(copy)}");
            File.SetAttributes(copy, FileAttributes.ReadOnly);
            ReFS.DeleteDirectory(dst);
            Console.WriteLine($"deleted read-only tree: {!Directory.Exists(dst)}");

            string target = root.CreateSubdirectory("target").FullName;
            string moved = Path.Combine(target, "moved");
            var fileId = Id(original);
            var oldParent = Id(src);
            var newParent = Id(target);
            using var volume = Open(drive);
            var data = new byte[65536];
            if (!DeviceIoControl(volume, 0x900f4, null, 0, data, data.Length, out int size, 0) || size < 24)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "FSCTL_QUERY_USN_JOURNAL failed");
            var request = new byte[48]; // READ_USN_JOURNAL_DATA_V1, non-blocking, versions 2..3
            Array.Copy(data, 16, request, 0, 8); // NextUsn
            Array.Fill(request, (byte)255, 8, 4); // ReasonMask
            Array.Copy(data, 0, request, 32, 8); // UsnJournalID
            request[40] = 2;
            request[42] = 3;
            using (var stream = File.OpenWrite(original)) stream.WriteByte(67);
            File.Move(original, moved);
            File.Delete(moved);
            // The privileged request requires a volume handle with GENERIC_READ. A directory handle
            // opened only for FILE_READ_ATTRIBUTES returns access denied even for elevated callers.
            using var raw = CreateFileW(@"\\.\" + drive.TrimEnd('\\'), 0x80000000, 7, 0, 3, 0, 0);
            int rawError = Marshal.GetLastPInvokeError();
            foreach (uint code in new uint[] { 0x900bb, 0x903ab })
            {
                Console.WriteLine(code == 0x900bb ? "FSCTL_READ_USN_JOURNAL" : "FSCTL_READ_UNPRIVILEGED_USN_JOURNAL");
                if (code == 0x900bb && raw.IsInvalid) { Console.WriteLine($"  Volume open error {rawError}"); continue; }
                if (!DeviceIoControl(code == 0x900bb ? raw : volume, code, request, request.Length, data, data.Length, out size, 0))
                {
                    Console.WriteLine($"  Win32 error {Marshal.GetLastWin32Error()}");
                    continue;
                }
                int matches = 0;
                for (int pos = 8, length; pos + 8 <= size; pos += length)
                {
                    length = BitConverter.ToInt32(data, pos);
                    if (length < 8 || length > size - pos) throw new InvalidDataException("Invalid USN record length");
                    if (BitConverter.ToUInt16(data, pos + 4) != 3 || length < 76 || new Guid(data.AsSpan(pos + 8, 16)) != fileId) continue;
                    var parent = new Guid(data.AsSpan(pos + 24, 16));
                    string label = parent == oldParent ? "src" : parent == newParent ? "target" : "other";
                    Console.WriteLine($"  V3 parent={label} reason=0x{BitConverter.ToUInt32(data, pos + 56):x} nameBytes={BitConverter.ToUInt16(data, pos + 72)}");
                    matches++;
                }
                Console.WriteLine($"  V3 matches in first 64 KiB: {matches}");
            }
        }
        finally { ReFS.DeleteDirectory(root.FullName); }
    }

    private static Guid Id(string path)
    {
        using var handle = Open(path);
        var info = new byte[24]; // FILE_ID_INFO
        if (!GetFileInformationByHandleEx(handle, 18, info, info.Length)) throw new Win32Exception();
        return new Guid(info.AsSpan(8, 16));
    }

    private static SafeFileHandle Open(string path)
    {
        var handle = CreateFileW(path, 0x80, 7, 0, 3, 0x02000000, 0); // FILE_READ_ATTRIBUTES, BACKUP_SEMANTICS
        if (!handle.IsInvalid) return handle;
        var error = new Win32Exception();
        handle.Dispose();
        throw error;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int type, [Out] byte[] output, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? input, int inputSize, [Out] byte[] output, int size, out int used, nint overlapped);
}
