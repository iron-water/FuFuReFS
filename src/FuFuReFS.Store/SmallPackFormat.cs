using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Store;

/// <summary>Decoded, validated directory index of one immutable pack.</summary>
internal sealed class SmallPackIndex
{
    internal SmallPackIndex(string packId, long dataLength, SmallPackEntry[] entries,
        Dictionary<string, int> byPath, Dictionary<string, int> byDigest)
    {
        PackId = packId;
        DataLength = dataLength;
        Entries = entries;
        ByPath = byPath;
        ByDigest = byDigest;
    }

    internal string PackId { get; }
    internal long DataLength { get; }
    internal SmallPackEntry[] Entries { get; }
    internal Dictionary<string, int> ByPath { get; }
    internal Dictionary<string, int> ByDigest { get; }
}

public sealed partial class SmallPackStore
{
    private const string Format = "FuFuReFS.SmallPack/1";
    private const string LockName = ".pack.lock";
    private const int LockTimeoutMilliseconds = 30_000, LockRetryMilliseconds = 25;
    // Index bytes: magic(4) version(4) sha256(32) packId(16) dataLength(8) count(4), then records of
    // pathBytes(4) compression(1) zero(3) sha256(32) offset(8) length(8) storedLength(8) followed by the
    // UTF-8 path. The digest covers packId, dataLength, count and every record, so nothing in the index is
    // trusted before that check passes.
    private const int IndexHeaderBytes = 68, EntryHeaderBytes = 64, IndexVersion = 1;
    private const string EmptyDigest = "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855";
    private static readonly byte[] IndexMagic = "FSPI"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static void ValidateOptions(SmallPackOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEntryBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaxPackBytes, 1 << 30);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPackBytes, options.MaxEntryBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPathBytes, 1);
        // A fresh pack must always accept one maximal entry without exceeding its own index bound.
        if (options.MaxIndexBytes < (long)IndexHeaderBytes + EntryHeaderBytes + options.MaxPathBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxIndexBytes must hold the header and one maximal entry.");
        if (!Enum.IsDefined(options.Compression))
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown small pack compression.");
    }

    // Readers and builders hold a shared lock and only ever add new immutable names, so they overlap.
    // Collection takes the exclusive lock: it is the only operation that deletes. The lock file is never
    // deleted, so contenders always contend on one file.
    internal FileStream Enter(bool exclusive, CancellationToken ct)
    {
        string path = Path.Combine(root, LockName);
        long deadline = Environment.TickCount64 + LockTimeoutMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return exclusive
                    ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 33 && Environment.TickCount64 < deadline)
            {
                ct.WaitHandle.WaitOne(LockRetryMilliseconds);
            }
        }
    }

    private static string NewPackId() => Guid.NewGuid().ToString("N");

    internal static bool IsPackId(string? value) => value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string CheckPackId(string packId) => IsPackId(packId)
        ? packId : throw new ArgumentException("Invalid small pack ID.", nameof(packId));

    internal static string CheckDigest(string digest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digest);
        string upper = digest.ToUpperInvariant();
        return ReFS.IsDigest(upper) ? upper : throw new ArgumentException("Invalid small pack digest.", nameof(digest));
    }

    // Untrusted paths are normalized and checked before they become index keys: no rooted paths, no
    // separators inside a segment, no "." or "..", no invalid name characters.
    internal static string CheckPath(string path, int maxPathBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string relative = ReFS.CheckedRelative(path);
        if (Encoding.UTF8.GetByteCount(relative) > maxPathBytes)
            throw new ArgumentException("Small pack path exceeds MaxPathBytes: " + relative, nameof(path));
        return relative;
    }

    private static bool IsStoredPath(string path)
    {
        if (path.Length == 0) return false;
        try
        {
            return ReFS.CheckedRelative(path) == path;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private string IndexPath(string packId) => Path.Combine(packs, packId + ".index");
    private string PackPathOf(string packId) => Path.Combine(packs, packId + ".pack");

    private byte[] EncodeIndex(string packId, long dataLength, IReadOnlyList<SmallPackEntry> entries)
    {
        long size = IndexHeaderBytes;
        foreach (var entry in entries) size = checked(size + EntryHeaderBytes + Encoding.UTF8.GetByteCount(entry.Path));
        if (size > Options.MaxIndexBytes) throw new InvalidDataException("Small pack index exceeds MaxIndexBytes: " + packId);
        byte[] buffer = new byte[(int)size];
        var span = buffer.AsSpan();
        IndexMagic.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], IndexVersion);
        Guid.ParseExact(packId, "N").TryWriteBytes(span[40..56]);
        BinaryPrimitives.WriteInt64LittleEndian(span[56..], dataLength);
        BinaryPrimitives.WriteInt32LittleEndian(span[64..], entries.Count);
        int at = IndexHeaderBytes;
        foreach (var entry in entries)
        {
            var record = span[at..];
            int pathBytes = Encoding.UTF8.GetByteCount(entry.Path);
            BinaryPrimitives.WriteInt32LittleEndian(record, pathBytes);
            record[4] = (byte)entry.Compression;
            Convert.FromHexString(entry.Sha256).CopyTo(record[8..40]);
            BinaryPrimitives.WriteInt64LittleEndian(record[40..], entry.Offset);
            BinaryPrimitives.WriteInt64LittleEndian(record[48..], entry.Length);
            BinaryPrimitives.WriteInt64LittleEndian(record[56..], entry.StoredLength);
            Encoding.UTF8.GetBytes(entry.Path, record[EntryHeaderBytes..]);
            at += EntryHeaderBytes + pathBytes;
        }
        SHA256.HashData(span[40..], span[8..40]);
        return buffer;
    }

    // The index is untrusted input: the checksum must match, the record layout must be exact, paths must
    // already be canonical, lengths must fit the options and the data length, and slices must be tightly
    // packed in first-appearance order with identical content sharing one slice.
    private SmallPackIndex DecodeIndex(string packId, ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < IndexHeaderBytes || buffer.Length > Options.MaxIndexBytes ||
            !buffer[..4].SequenceEqual(IndexMagic) || BinaryPrimitives.ReadInt32LittleEndian(buffer[4..]) != IndexVersion)
            throw Invalid(packId);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(buffer[40..], digest);
        if (!digest.SequenceEqual(buffer[8..40]) || new Guid(buffer[40..56]).ToString("N") != packId) throw Invalid(packId);
        long dataLength = BinaryPrimitives.ReadInt64LittleEndian(buffer[56..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(buffer[64..]);
        if (dataLength < 0 || count < 0 || count > (buffer.Length - IndexHeaderBytes) / (EntryHeaderBytes + 1)) throw Invalid(packId);
        var entries = new SmallPackEntry[count];
        var byPath = new Dictionary<string, int>(count, ReFS.PathComparer);
        var byDigest = new Dictionary<string, int>(count, StringComparer.Ordinal);
        long end = 0;
        int at = IndexHeaderBytes;
        for (int i = 0; i < count; i++)
        {
            if (buffer.Length - at < EntryHeaderBytes) throw Invalid(packId);
            var record = buffer[at..];
            int pathBytes = BinaryPrimitives.ReadInt32LittleEndian(record);
            byte kind = record[4];
            if (pathBytes < 1 || pathBytes > Options.MaxPathBytes || pathBytes > buffer.Length - at - EntryHeaderBytes ||
                kind is not ((byte)SmallPackCompression.None or (byte)SmallPackCompression.Brotli) ||
                record[5] != 0 || record[6] != 0 || record[7] != 0) throw Invalid(packId);
            var compression = (SmallPackCompression)kind;
            string sha = Convert.ToHexString(record[8..40]);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(record[40..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(record[48..]);
            long stored = BinaryPrimitives.ReadInt64LittleEndian(record[56..]);
            string path;
            try { path = StrictUtf8.GetString(record.Slice(EntryHeaderBytes, pathBytes)); }
            catch (ArgumentException) { throw Invalid(packId); }
            if (!IsStoredPath(path) || byPath.ContainsKey(path)) throw Invalid(packId);
            if (length < 0 || length > Options.MaxEntryBytes || stored < 0 || stored > Options.MaxEntryBytes) throw Invalid(packId);
            if (compression == SmallPackCompression.None)
            {
                if (stored != length) throw Invalid(packId);
            }
            else if (length == 0 || stored == 0 || stored >= length) throw Invalid(packId);
            if (length == 0 ? sha != EmptyDigest : sha == EmptyDigest) throw Invalid(packId);
            if (offset < 0 || offset > dataLength - stored) throw Invalid(packId);
            if (byDigest.TryGetValue(sha, out int first))
            {
                // Identical content is stored once: a duplicate must name the exact same slice.
                var slice = entries[first];
                if (slice.Offset != offset || slice.StoredLength != stored || slice.Length != length || slice.Compression != compression)
                    throw Invalid(packId);
            }
            else
            {
                // Slices start at zero and follow one another without gaps or overlap.
                if (offset != end) throw Invalid(packId);
                byDigest.Add(sha, i);
                end = offset + stored;
            }
            byPath.Add(path, i);
            entries[i] = new SmallPackEntry(path, sha, offset, (int)length, (int)stored, compression);
            at += EntryHeaderBytes + pathBytes;
        }
        if (at != buffer.Length || end != dataLength) throw Invalid(packId);
        return new SmallPackIndex(packId, dataLength, entries, byPath, byDigest);
    }

    private static InvalidDataException Invalid(string packId) => new("Invalid small pack index: " + packId);

    private void CheckPackFile(string packId, long dataLength)
    {
        string path = PackPathOf(packId);
        ReFS.NoLinks(path); // Also reports a missing file.
        if (new FileInfo(path).Length != dataLength) throw new InvalidDataException("Small pack data length mismatch: " + packId);
    }

    // Builds publish the data file before its index and never overwrite either name.
    private SmallPackReceipt Publish(PackBuilder pack, CancellationToken ct)
    {
        bool published = false;
        try
        {
            pack.Stream.Flush(true);
            VerifyStaged(pack, ct);
            pack.Stream.Dispose();
            string packPath = PackPathOf(pack.Id);
            File.Move(pack.TempPath, packPath, overwrite: false);
            published = true;
            File.SetAttributes(packPath, FileAttributes.ReadOnly);
            byte[] index = EncodeIndex(pack.Id, pack.Offset, pack.Entries);
            PublishIndex(pack.Id, index);
            return new SmallPackReceipt(pack.Id, Array.AsReadOnly(pack.Entries.ToArray()), pack.ByDigest.Count,
                pack.LogicalBytes, pack.Offset, pack.DeduplicatedBytes, index.Length);
        }
        catch
        {
            if (!published) pack.Abort();
            throw;
        }
    }

    private void PublishIndex(string packId, byte[] index)
    {
        string temp = Path.Combine(packs, "." + packId + ".index.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(index);
                stream.Flush(true);
            }
            // Decode what actually reached the disk before the name becomes visible.
            byte[] readBack = ReadFile(temp, Options.MaxIndexBytes, default);
            if (!readBack.AsSpan().SequenceEqual(index)) throw new InvalidDataException("Small pack index readback mismatch: " + packId);
            _ = DecodeIndex(packId, readBack);
            File.Move(temp, IndexPath(packId), overwrite: false);
            File.SetAttributes(IndexPath(packId), FileAttributes.ReadOnly);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    // Reads the staged pack file back through the same decode and digest check used by readers, so a slice
    // that would fail verification can never be published. Each unique slice is checked once.
    private void VerifyStaged(PackBuilder pack, CancellationToken ct)
    {
        if (pack.Stream.Length != pack.Offset) throw new InvalidDataException("Staged small pack length mismatch: " + pack.Id);
        int largest = 1;
        foreach (var slice in pack.ByDigest.Values) largest = Math.Max(largest, Math.Max(slice.Length, slice.StoredLength));
        byte[] logical = ArrayPool<byte>.Shared.Rent(largest);
        byte[]? stored = null;
        try
        {
            foreach (var slice in pack.ByDigest.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (slice.Compression == SmallPackCompression.None)
                {
                    ReadAt(pack.Stream.SafeFileHandle, logical.AsSpan(0, slice.Length), slice.Offset, ct);
                }
                else
                {
                    stored ??= ArrayPool<byte>.Shared.Rent(largest);
                    ReadAt(pack.Stream.SafeFileHandle, stored.AsSpan(0, slice.StoredLength), slice.Offset, ct);
                    if (!BrotliDecoder.TryDecompress(stored.AsSpan(0, slice.StoredLength), logical.AsSpan(0, slice.Length), out int written) ||
                        written != slice.Length)
                        throw new InvalidDataException("Staged small pack slice is not decodable: " + slice.Path);
                }
                VerifyDigest(slice, logical.AsSpan(0, slice.Length), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(logical);
            if (stored != null) ArrayPool<byte>.Shared.Return(stored);
        }
    }

    // Reads one entry with its own handle. Callers hold the shared lock, so collection cannot unlink the
    // data file between the length check and the read.
    internal byte[] ReadEntry(string packId, long dataLength, SmallPackEntry entry, CancellationToken ct)
    {
        using var pack = OpenPack(packId, dataLength);
        return ReadSlice(pack, packId, dataLength, entry, ct);
    }

    private byte[] ReadSlice(FileStream pack, string packId, long dataLength, SmallPackEntry entry, CancellationToken ct)
    {
        ValidateSlice(entry, dataLength);
        byte[] content = new byte[entry.Length];
        if (entry.Compression == SmallPackCompression.None)
        {
            ReadAt(pack.SafeFileHandle, content, entry.Offset, ct);
        }
        else
        {
            byte[] stored = ArrayPool<byte>.Shared.Rent(entry.StoredLength);
            try
            {
                ReadAt(pack.SafeFileHandle, stored.AsSpan(0, entry.StoredLength), entry.Offset, ct);
                if (!BrotliDecoder.TryDecompress(stored.AsSpan(0, entry.StoredLength), content, out int written) || written != entry.Length)
                    throw new InvalidDataException("Corrupt small pack slice: " + packId);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(stored);
            }
        }
        VerifyDigest(entry, content, ct);
        return content;
    }

    // A caller may hand in any entry. Bounds come first so nothing allocates on an untrusted length; the
    // digest check in ReadEntry remains the integrity boundary for the bytes.
    private void ValidateSlice(SmallPackEntry entry, long dataLength)
    {
        if (!ReFS.IsDigest(entry.Sha256) || !Enum.IsDefined(entry.Compression))
            throw new ArgumentException("Invalid small pack slice.", nameof(entry));
        int length = entry.Length, stored = entry.StoredLength;
        bool fits = length >= 0 && length <= Options.MaxEntryBytes && stored >= 0 && stored <= Options.MaxEntryBytes &&
            (entry.Compression == SmallPackCompression.None
                ? stored == length
                : length > 0 && stored > 0 && stored < length) &&
            entry.Offset >= 0 && entry.Offset <= dataLength - stored &&
            (length == 0 ? entry.Sha256 == EmptyDigest : entry.Sha256 != EmptyDigest);
        if (!fits) throw new InvalidDataException("Invalid small pack slice: " + entry.Path);
    }

    private FileStream OpenPack(string packId, long dataLength)
    {
        string path = PackPathOf(packId);
        FileStream pack;
        if (OperatingSystem.IsWindows())
        {
            // One open refuses reparse points and reports a missing file; the FileStream owns the handle.
            pack = new FileStream(Native.OpenStoreFile(Native.LongPath(path), false, out _), FileAccess.Read, 1);
        }
        else
        {
            ReFS.NoLinks(path);
            pack = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        }
        try
        {
            if (pack.Length != dataLength) throw new InvalidDataException("Small pack data length mismatch: " + packId);
            return pack;
        }
        catch
        {
            pack.Dispose();
            throw;
        }
    }

    private static FileStream OpenRead(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(Native.OpenStoreFile(Native.LongPath(path), false, out _), FileAccess.Read, 1);
        ReFS.NoLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
    }

    private static byte[] ReadFile(string path, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = OpenRead(path);
        long length = stream.Length;
        if (length > limit) throw new InvalidDataException("Small pack file exceeds its bound: " + path);
        byte[] buffer = new byte[(int)length];
        for (int at = 0; at < buffer.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, at, buffer.Length - at);
            if (read == 0) throw new EndOfStreamException("Truncated small pack file: " + path);
            at += read;
        }
        return buffer;
    }

    private static void ReadAt(SafeFileHandle file, Span<byte> destination, long offset, CancellationToken ct)
    {
        for (int at = 0; at < destination.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(file, destination[at..], offset + at);
            if (read == 0) throw new EndOfStreamException("Truncated small pack data.");
            at += read;
        }
    }

    private static void VerifyDigest(SmallPackEntry entry, ReadOnlySpan<byte> content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(content, actual);
        if (Convert.ToHexString(actual) != entry.Sha256) throw new InvalidDataException("Small pack digest mismatch: " + entry.Path);
    }

    // Reads one source file into the bounded buffer and returns its length. Links are refused, the declared
    // length is checked before reading, and one extra byte detects a file that grew during the read.
    private int ReadSource(string source, byte[] buffer, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        int limit = Options.MaxEntryBytes;
        string full = Path.GetFullPath(source);
        if (OperatingSystem.IsWindows())
        {
            using var handle = Native.OpenStoreFile(Native.LongPath(full), false, out var attributes);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Small pack source must not be a link: " + source);
            long size = Native.GetFileSize(handle);
            if (size > limit) throw new ArgumentException("Small pack source exceeds MaxEntryBytes: " + source, nameof(source));
            int at = 0;
            while (at < size)
            {
                ct.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, buffer.AsSpan(at, (int)Math.Min(size - at, limit + 1 - at)), at);
                if (n == 0) throw new InvalidDataException("Small pack source changed: " + source);
                at += n;
            }
            if (RandomAccess.Read(handle, buffer.AsSpan(at, 1), at) != 0)
                throw new InvalidDataException("Small pack source changed: " + source);
            return at;
        }
        ReFS.NoLinks(full);
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        long length = file.Length;
        if (length > limit) throw new ArgumentException("Small pack source exceeds MaxEntryBytes: " + source, nameof(source));
        int read = 0;
        while (read < length)
        {
            ct.ThrowIfCancellationRequested();
            int n = file.Read(buffer, read, (int)Math.Min(length - read, limit + 1 - read));
            if (n == 0) throw new InvalidDataException("Small pack source changed: " + source);
            read += n;
        }
        if (file.Read(buffer, read, 1) != 0) throw new InvalidDataException("Small pack source changed: " + source);
        return read;
    }

    // Only the writer's own names are deleted: "<packId>.pack", "<packId>.index" and its two temporary
    // forms. Links and directories are never touched.
    private static bool RemoveOwnedFile(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory)) return false;
        if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
        return true;
    }

    private static bool TryOwnedName(string name, string suffix, out string id)
    {
        id = "";
        if (name.Length != 32 + suffix.Length || !name.EndsWith(suffix, StringComparison.Ordinal)) return false;
        string candidate = name[..32];
        if (!IsPackId(candidate)) return false;
        id = candidate;
        return true;
    }

    private static bool IsTempName(string name)
    {
        if (name.Length < 1 + 32 + 5 + 4 || !name.StartsWith('.') || !name.EndsWith(".tmp", StringComparison.Ordinal)) return false;
        string core = name[1..^4];
        return core.Length >= 32 + 5 && IsPackId(core[..32]) && core[32..] is ".pack" or ".index";
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
