using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>Position in an existing volume journal. A checkpoint becomes invalid if the journal is replaced or truncated.</summary>
public readonly record struct UsnCursor(string VolumeId, ulong JournalId, long NextUsn)
{
    /// <summary>Capacity observed at capture. ReFS can reset numbering without changing the journal ID
    /// on resize. Legacy cursors without this observation must rebaseline. Not an epoch: after an
    /// external same-size reset, explicitly discard any outstanding cursors.</summary>
    public ulong MaximumSize { get; init; }
}
public readonly record struct UsnChange(Guid FileId, Guid ParentId, uint Reason, FileAttributes Attributes);
public sealed record UsnBatch(UsnCursor Next, IReadOnlyList<UsnChange> Records);

public static partial class ReFS
{
    /// <summary>Reads a checkpoint without changing the volume's journal settings.</summary>
    public static UsnCursor GetUsnCursor(string path)
    {
        using var journal = new ChangeJournal(Full(path));
        return journal.Cursor;
    }

    /// <summary>Reads volume-wide V3 changes up to a fixed high-water mark. Names may be hidden by Windows.</summary>
    public static UsnBatch ReadUsnChanges(string path, UsnCursor since, CancellationToken cancellationToken = default)
    {
        using var journal = new ChangeJournal(Full(path));
        var records = new List<UsnChange>();
        try { journal.Read(since, (change, _) => records.Add(change), cancellationToken); }
        catch (JournalGapException e) { throw new InvalidDataException(e.Message, e); }
        return new(journal.Cursor, records.AsReadOnly());
    }
}

internal sealed class JournalGapException(string message) : IOException(message);

internal sealed class ChangeJournal : IDisposable
{
    private const uint QueryJournal = 0x900f4, ReadJournal = 0x900bb, ReadUnprivileged = 0x903ab;
    private readonly SafeFileHandle? namedHandle;
    internal bool HasNames => namedHandle != null;
    private readonly SafeFileHandle handle;
    private readonly long oldest;
    internal UsnCursor Cursor { get; }

    internal ChangeJournal(string path) : this(ReFS.Probe(path)) { }

    internal ChangeJournal(VolumeCapabilities volume, bool tryNames = false)
    {
        if (!OperatingSystem.IsWindows() || volume.FileSystem != "ReFS" || volume.VolumeId == null)
            throw new NotSupportedException("USN tracking requires a Windows ReFS volume.");
        // Open the root directory, not the raw volume. No GENERIC_READ privilege is required.
        handle = CreateFileW(volume.VolumeId, 0x80, 7, 0, 3, 0x02000000, 0);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception();
            byte[] q = new byte[128];
            if (Control(QueryJournal, null, q) < 48) throw new InvalidDataException("Incomplete USN journal header.");
            oldest = Math.Max(BitConverter.ToInt64(q, 8), BitConverter.ToInt64(q, 24));
            Cursor = new(volume.VolumeId, BitConverter.ToUInt64(q), BitConverter.ToInt64(q, 16))
                { MaximumSize = BitConverter.ToUInt64(q, 40) };
            if (tryNames)
            {
                // Opening the volume without the trailing slash is optional. The default reader needs no elevation.
                var raw = CreateFileW(volume.VolumeId.TrimEnd('\\'), 0x80000000, 7, 0, 3, 0, 0);
                if (raw.IsInvalid) raw.Dispose();
                else namedHandle = raw;
            }
        }
        catch { handle.Dispose(); throw; }
    }

    // The public batch and visitors that might accumulate per-record state keep the smaller ceiling.
    // Only bounded streaming visitors should opt in to a larger window.
    internal int Read(UsnCursor since, Action<UsnChange, string?> visit, CancellationToken ct, int limit = 1_000_000)
    {
        ct.ThrowIfCancellationRequested();
        if (since.VolumeId != Cursor.VolumeId || since.JournalId != Cursor.JournalId ||
            since.MaximumSize == 0 || since.MaximumSize != Cursor.MaximumSize ||
            since.NextUsn < oldest || since.NextUsn > Cursor.NextUsn)
            throw new JournalGapException("USN cursor lost continuity.");
        long at = since.NextUsn;
        if (at == Cursor.NextUsn) return 0;
        byte[] output = ArrayPool<byte>.Shared.Rent(Cursor.NextUsn - at >= 1 << 20 ? 256 * 1024 : 65536);
        try { return ReadPages(at, visit, output, ct, limit); }
        finally { ArrayPool<byte>.Shared.Return(output); }
    }

    private int ReadPages(long at, Action<UsnChange, string?> visit, byte[] output, CancellationToken ct, int limit)
    {
        byte[] input = new byte[48];
        Array.Fill(input, (byte)0xff, 8, 4);
        BitConverter.TryWriteBytes(input.AsSpan(32), Cursor.JournalId);
        input[40] = 2;
        input[42] = 3;
        int count = 0;
        while (at < Cursor.NextUsn)
        {
            ct.ThrowIfCancellationRequested();
            BitConverter.TryWriteBytes(input, at);
            int size = Control(HasNames ? ReadJournal : ReadUnprivileged, input, output);
            if (size < 8 || BitConverter.ToInt64(output) <= at) throw new InvalidDataException("USN read did not advance.");
            for (int pos = 8, length; pos < size; pos += length)
            {
                if (size - pos < 76 || BitConverter.ToUInt16(output, pos + 4) != 3)
                    throw new InvalidDataException("Expected USN_RECORD_V3.");
                length = BitConverter.ToInt32(output, pos);
                if (length < 76 || length > size - pos) throw new InvalidDataException("Invalid USN record length.");
                if (BitConverter.ToInt64(output, pos + 40) >= Cursor.NextUsn) return count;
                if (count == limit) throw new JournalGapException("USN batch exceeds the scan budget.");
                count++;
                uint reason = BitConverter.ToUInt32(output, pos + 56);
                string? name = null;
                if (HasNames && (reason & NamespaceChange) != 0)
                {
                    int bytes = BitConverter.ToUInt16(output, pos + 72), offset = BitConverter.ToUInt16(output, pos + 74);
                    if (bytes > 0 && (bytes & 1) == 0 && offset >= 76 && offset <= length - bytes)
                    {
                        var chars = MemoryMarshal.Cast<byte, char>(output.AsSpan(pos + offset, bytes));
                        if (chars.IndexOfAny('\\', '/', ':') < 0 && !chars.Contains('\0') && chars[^1] is not ('.' or ' '))
                            name = new string(chars);
                    }
                }
                visit(new(new Guid(output.AsSpan(pos + 8, 16)), new Guid(output.AsSpan(pos + 24, 16)),
                    reason, (FileAttributes)BitConverter.ToUInt32(output, pos + 68)), name);
            }
            at = BitConverter.ToInt64(output);
        }
        return count;
    }

    internal const uint NamespaceChange = 0x100 | 0x200 | 0x1000 | 0x2000;

    public void Dispose()
    {
        namedHandle?.Dispose();
        handle.Dispose();
    }

    private int Control(uint code, byte[]? request, byte[] data)
    {
        if (!DeviceIoControl(code == ReadJournal ? namedHandle! : handle, code, request, request?.Length ?? 0, data, data.Length, out int used, 0))
            throw new Win32Exception();
        return used;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize,
        [Out] byte[] output, int size, out int used, nint overlapped);
}
