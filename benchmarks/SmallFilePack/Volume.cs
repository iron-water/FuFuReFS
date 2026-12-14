using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

static class Volume
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceW(string path, out uint sectors, out uint bytes, out uint free, out uint total);

    [StructLayout(LayoutKind.Sequential)]
    struct StandardInfo { public long AllocationSize, EndOfFile; public uint Links; public byte DeletePending, Directory; }

    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out StandardInfo info, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct Range { public IntPtr Source; public long Offset, Destination, Length; }

    [DllImport("kernel32", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle target, uint code, ref Range range, int size,
        IntPtr output, int capacity, out int returned, IntPtr overlapped);

    public static int Cluster(string root)
    {
        if (!GetDiskFreeSpaceW(root, out uint sectors, out uint bytes, out _, out _)) throw new Win32Exception();
        return checked((int)(sectors * bytes));
    }

    public static long Allocated(string file)
    {
        using var handle = File.OpenHandle(file);
        if (!GetFileInformationByHandleEx(handle, 1, out var info, Marshal.SizeOf<StandardInfo>()))
            throw new Win32Exception();
        return info.AllocationSize;
    }

    // Both handles belong to newly created regular files under one private ReFS directory.
    public static int Clone(FileStream source, FileStream target, Slice entry, int cluster, out int error)
    {
        error = 0;
        int length = entry.Length / cluster * cluster;
        if (length == 0 || entry.Offset % cluster != 0 || target.Position != 0 ||
            Path.GetPathRoot(source.Name) != Path.GetPathRoot(target.Name)) return 0;
        target.SetLength(entry.Length);
        var range = new Range { Source = source.SafeFileHandle.DangerousGetHandle(), Offset = entry.Offset,
            Destination = 0, Length = length };
        bool ok = DeviceIoControl(target.SafeFileHandle, 0x00098344, ref range, Marshal.SizeOf<Range>(), 0, 0, out _, 0);
        if (!ok) error = Marshal.GetLastWin32Error();
        GC.KeepAlive(source);
        return ok ? length : 0;
    }
}
