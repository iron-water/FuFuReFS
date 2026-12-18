using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>
/// Per-file versioned identity backed by Windows NTFS/ReFS change journal USNs (BuildXL Strong USN pattern).
/// Once stamped via <see cref="ReFS.TryEstablishFileVersion"/>, any subsequent write on any handle is guaranteed
/// by the filesystem to allocate a strictly greater USN.
/// </summary>
public readonly record struct FileVersionStamp(ulong VolumeSerial, Guid FileId, long Usn);

public static partial class ReFS
{
    /// <summary>
    /// Reads a file's current <see cref="FileVersionStamp"/> in O(1) without scanning the volume USN journal or
    /// requiring administrator privileges. Returns null if the platform or volume does not expose an active USN.
    /// </summary>
    public static FileVersionStamp? TryReadFileVersion(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string full = Full(path);
        NoLinks(full);
        try
        {
            using var handle = Native.OpenReadShareDelete(Native.LongPath(full), tryWrite: false);
            return TryReadFileVersion(handle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Establishes a Strong USN stamp on <paramref name="path"/> by opening without write sharing, optionally flushing
    /// cached file data to the filesystem via <c>NtFlushBuffersFileEx(FLUSH_FLAGS_FILE_DATA_ONLY)</c>, and issuing
    /// <c>FSCTL_WRITE_USN_CLOSE_RECORD</c>. Works without administrator privileges on NTFS and ReFS volumes with an active journal.
    /// </summary>
    public static FileVersionStamp? TryEstablishFileVersion(string path, bool flushPageCache = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string full = Full(path);
        NoLinks(full);
        try
        {
            using var handle = Native.OpenReadShareDelete(Native.LongPath(full), tryWrite: flushPageCache);
            return TryEstablishFileVersion(handle, flushPageCache);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Conservative O(1) change check against a previously established <see cref="FileVersionStamp"/>.
    /// Returns true if the file was modified, replaced, or its USN cannot be confirmed.
    /// </summary>
    public static bool HasFileVersionChanged(string path, FileVersionStamp expected) =>
        TryReadFileVersion(path) is not { } current || current != expected;

    internal static FileVersionStamp? TryReadFileVersion(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (Native.TryFileIdentity(handle, out ulong volume) is not Guid id || id == Guid.Empty) return null;
        if (!Native.TryReadFileUsn(handle, out long usn)) return null;
        return new(volume, id, usn);
    }

    internal static FileVersionStamp? TryEstablishFileVersion(SafeFileHandle handle, bool flushPageCache = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (Native.TryFileIdentity(handle, out ulong volume) is not Guid id || id == Guid.Empty) return null;
        if (!Native.TryEstablishFileUsn(handle, flushPageCache, out long usn)) return null;
        return new(volume, id, usn);
    }
}
