using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Store;

// Readers and mutations both share the original .lock. A collector (including one from an older
// process) needs it exclusively. Only writers and collectors take .write.lock, always first.
internal static class CompactLock
{
    internal const string Draft = ".write.lock", Read = ".lock";

    internal static IDisposable Mutation(string directory, CancellationToken ct, bool collect = false)
    {
        var writer = Open(directory, Draft, true, ct);
        try { return new Pair(writer, Open(directory, Read, collect, ct)); }
        catch { writer.Dispose(); throw; }
    }

    private sealed class Pair(FileStream writer, FileStream pin) : IDisposable
    {
        public void Dispose()
        {
            try { pin.Dispose(); }
            finally { writer.Dispose(); }
        }
    }

    internal static FileStream Open(string directory, string name, bool exclusive, CancellationToken ct)
    {
        ReFS.NoLinks(directory);
        string path = Path.Combine(directory, name);
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path)) ReFS.NoLinks(path);
                return exclusive
                    ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 33 &&
                (ct.CanBeCanceled || Environment.TickCount64 < deadline))
            { ct.WaitHandle.WaitOne(20); }
        }
    }
}

/// <summary>The compact draft pointer is one small file that is only ever replaced, never edited in place.
/// Writers stage a sibling temporary file and rename it over the pointer, and readers open the pointer with
/// FileShare.Read | FileShare.Delete, so a reader always sees exactly one complete draft: a replacement in
/// flight is either invisible to it or already visible, and the handle it holds keeps the previous bytes.</summary>
internal static class CompactPointer
{
    private const uint DeleteAccess = 0x00010000, Synchronize = 0x00100000, ShareAll = 0x00000007, OpenExisting = 3, Normal = 0x80;
    private const int FileRenameInfoEx = 22, MoveAttempts = 200, MoveRetryMilliseconds = 10;
    private const uint ReplaceIfExists = 0x1, PosixSemantics = 0x2;

    internal static void Publish(string temp, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temp, target, overwrite: true);
            return;
        }
        // A Windows rename over an open name is refused by File.Move even when the reader granted
        // FileShare.Delete; the POSIX form replaces the name and leaves the open reader on the old bytes.
        if (TryRenamePosix(temp, target)) return;
        // File systems without POSIX rename fail only while a reader holds the pointer open, and a reader
        // holds it for one draft parse, so retry briefly before reporting the failure.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < MoveAttempts - 1)
            { Thread.Sleep(MoveRetryMilliseconds); }
        }
    }

    private static bool TryRenamePosix(string source, string target)
    {
        using var handle = CreateFileW(Native.LongPath(source), DeleteAccess | Synchronize, ShareAll, 0, OpenExisting, Normal, 0);
        if (handle.IsInvalid) return false;
        // FILE_RENAME_INFO starts with flags, pointer-aligned RootDirectory, then a byte count.
        int lengthOffset = 2 * IntPtr.Size;
        byte[] name = Encoding.Unicode.GetBytes(Native.LongPath(target));
        byte[] info = new byte[lengthOffset + sizeof(int) + name.Length];
        BitConverter.TryWriteBytes(info, ReplaceIfExists | PosixSemantics);
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info, lengthOffset + sizeof(int));
        return SetFileInformationByHandle(handle, FileRenameInfoEx, info, info.Length);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int cls, byte[] info, int size);
}
