using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

/// <summary>Encoding of one stored slice inside a pack data file.</summary>
public enum SmallPackCompression : byte
{
    None = 0,
    Brotli = 1,
}

/// <summary>Bounds for <see cref="SmallPackStore"/>. Build and read share the same limits: one operation
/// allocates at most MaxEntryBytes plus MaxIndexBytes, so a pack must be read with limits at least as large
/// as the ones that built it.</summary>
public sealed record SmallPackOptions
{
    /// <summary>Largest logical entry accepted by Build and the largest buffer one read can allocate.</summary>
    public int MaxEntryBytes { get; init; } = 64 << 10;
    /// <summary>Largest pack data size. A batch that would exceed it publishes another immutable pack.</summary>
    public int MaxPackBytes { get; init; } = 32 << 20;
    /// <summary>Largest number of entries in one pack. A batch that would exceed it publishes another pack.</summary>
    public int MaxEntries { get; init; } = 8_192;
    /// <summary>Largest index file read into memory, including the one a batch may publish.</summary>
    public int MaxIndexBytes { get; init; } = 16 << 20;
    /// <summary>Largest UTF-8 byte length of one entry path.</summary>
    public int MaxPathBytes { get; init; } = 1_024;
    /// <summary>Optional per-slice compression. A slice that would not shrink is stored uncompressed.</summary>
    public SmallPackCompression Compression { get; init; }
}

/// <summary>One input of <see cref="SmallPackStore.Build"/>: a normalized relative path and exactly one
/// content source. The optional expected digest rejects a source that changed since it was inspected.</summary>
public sealed record SmallPackInput
{
    public required string Path { get; init; }
    /// <summary>Existing file read without following links. Exclusive with <see cref="Bytes"/>.</summary>
    public string? Source { get; init; }
    /// <summary>In-memory content. Exclusive with <see cref="Source"/> and only read during the call.</summary>
    public ReadOnlyMemory<byte>? Bytes { get; init; }
    /// <summary>Expected SHA-256 of the content, in hexadecimal. A mismatch fails the build.</summary>
    public string? Sha256 { get; init; }

    public static SmallPackInput FromFile(string path, string source, string? sha256 = null) =>
        new() { Path = path, Source = source, Sha256 = sha256 };

    public static SmallPackInput FromBytes(string path, ReadOnlyMemory<byte> bytes) =>
        new() { Path = path, Bytes = bytes };
}

/// <summary>One validated directory entry: a relative path and the immutable slice that holds its content.
/// Identical content inside one pack shares a single slice, so several entries may name the same offset.</summary>
public sealed record SmallPackEntry(string Path, string Sha256, long Offset, int Length, int StoredLength, SmallPackCompression Compression);

/// <summary>Result of one published pack. StoredBytes is the data file length, IndexBytes the index length and
/// DeduplicatedBytes the logical bytes served by an earlier identical slice in the same pack.</summary>
public sealed record SmallPackReceipt(string PackId, IReadOnlyList<SmallPackEntry> Entries, int Slices,
    long LogicalBytes, long StoredBytes, long DeduplicatedBytes, long IndexBytes);

/// <summary>Deleted files reported by <see cref="SmallPackStore.Collect"/>. RemovedBytes covers pack, index and
/// temporary files.</summary>
public sealed record SmallPackCollection(int RemovedPacks, int RemovedIndexes, int RemovedTemporary, long RemovedBytes);

/// <summary>Private directory of immutable small-file packs. Layout: a format marker, one lock file and
/// packs/&lt;packId&gt;.pack with packs/&lt;packId&gt;.index. Each pack is a tight concatenation of slices with a
/// checksummed directory index; published files are read-only and never rewritten. Readers and builders hold a
/// shared lock, collection takes an exclusive one. The caller owns which packs are live.</summary>
public sealed partial class SmallPackStore
{
    private readonly string root;
    private readonly string packs;

    public SmallPackStore(string root, SmallPackOptions? options = null)
    {
        Options = options ?? new SmallPackOptions();
        ValidateOptions(Options);
        this.root = ReFS.PrivateDirectory(SnapshotStore.Canonical(root));
        packs = Path.Combine(this.root, "packs");
        using var gate = Enter(exclusive: true, default);
        string marker = Path.Combine(this.root, "format");
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(this.root, "*", ReFS.AllEntries).Any(p => Path.GetFileName(p) != LockName))
                throw new IOException("Small pack store requires a private empty directory.");
            SnapshotStore.Write(marker, Format, false);
        }
        if (SnapshotStore.Read<string>(marker) != Format) throw new InvalidDataException("Incompatible small pack format.");
        ReFS.PrivateDirectory(packs);
    }

    public string Root => root;
    public SmallPackOptions Options { get; }

    /// <summary>Reads each input once and publishes one immutable pack per MaxPackBytes, MaxEntries and
    /// MaxIndexBytes window. Identical content inside one pack is stored once. Every staged slice is read back
    /// and rehashed before the pack is renamed into place, and the published index is decoded again from disk.
    /// A mid-batch failure can leave packs that were already published; they are unreferenced and Collect removes them.</summary>
    public IReadOnlyList<SmallPackReceipt> Build(IEnumerable<SmallPackInput> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        using var gate = Enter(exclusive: false, cancellationToken);
        var receipts = new List<SmallPackReceipt>();
        var paths = new HashSet<string>(ReFS.PathComparer);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Options.MaxEntryBytes + 1);
        PackBuilder? pack = null;
        try
        {
            foreach (var input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (input == null) throw new ArgumentException("Small pack input is null.", nameof(inputs));
                string path = CheckPath(input.Path, Options.MaxPathBytes);
                if (!paths.Add(path)) throw new ArgumentException("Duplicate small pack path: " + path, nameof(inputs));
                int pathBytes = Encoding.UTF8.GetByteCount(path);
                string? expected = input.Sha256 == null ? null : CheckDigest(input.Sha256);
                int length;
                ReadOnlySpan<byte> content;
                if (input.Bytes is { } bytes)
                {
                    if (input.Source != null) throw new ArgumentException("A small pack input names both a source file and bytes.", nameof(inputs));
                    if (bytes.Length > Options.MaxEntryBytes)
                        throw new ArgumentException("Small pack entry exceeds MaxEntryBytes: " + path, nameof(inputs));
                    content = bytes.Span;
                    length = content.Length;
                }
                else if (input.Source != null)
                {
                    length = ReadSource(input.Source, buffer, cancellationToken);
                    content = buffer.AsSpan(0, length);
                }
                else throw new ArgumentException("A small pack input needs a source file or bytes.", nameof(inputs));
                string digest = Convert.ToHexString(SHA256.HashData(content));
                if (expected != null && expected != digest) throw new InvalidDataException("Small pack source changed: " + path);

                if (pack != null && (pack.Entries.Count >= Options.MaxEntries ||
                    pack.IndexBytes + EntryHeaderBytes + pathBytes > Options.MaxIndexBytes))
                {
                    receipts.Add(Publish(pack, cancellationToken));
                    pack = null;
                }
                if (pack != null && pack.ByDigest.TryGetValue(digest, out var shared))
                {
                    pack.Share(path, shared, pathBytes);
                    continue;
                }
                int storedLength = length;
                var compression = SmallPackCompression.None;
                byte[]? compressed = null;
                try
                {
                    if (Options.Compression == SmallPackCompression.Brotli && length > 0)
                    {
                        compressed = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(length));
                        if (BrotliEncoder.TryCompress(content, compressed, out int written) && written < length)
                        {
                            storedLength = written;
                            compression = SmallPackCompression.Brotli;
                        }
                    }
                    if (pack != null && pack.Offset + storedLength > Options.MaxPackBytes)
                    {
                        receipts.Add(Publish(pack, cancellationToken));
                        pack = null;
                    }
                    pack ??= new PackBuilder(this, NewPackId());
                    pack.Append(path, digest, pathBytes,
                        compression == SmallPackCompression.None ? content : compressed.AsSpan(0, storedLength), compression, length);
                }
                finally
                {
                    if (compressed != null) ArrayPool<byte>.Shared.Return(compressed);
                }
            }
            if (pack != null)
            {
                receipts.Add(Publish(pack, cancellationToken));
                pack = null;
            }
            return receipts;
        }
        finally
        {
            // A failed batch never leaves staged temporary files behind; published packs stay.
            pack?.Abort();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Loads and validates one pack index and checks that its data file exists with the declared length.
    /// The returned reader holds no handle or lock: it is a snapshot of the index, useful while PackId stays live.</summary>
    public SmallPackReader Open(string packId, CancellationToken cancellationToken = default)
    {
        CheckPackId(packId);
        using var gate = Enter(exclusive: false, cancellationToken);
        return LoadReader(packId, cancellationToken);
    }

    /// <summary>Opens the pack and reads one entry's complete content, verifying its length and SHA-256.</summary>
    public byte[] Read(string packId, string path, CancellationToken cancellationToken = default) =>
        Open(packId, cancellationToken).Read(path, cancellationToken);

    /// <summary>Reads the entry whose verified SHA-256 identifies the content. Hexadecimal case is ignored.</summary>
    public byte[] ReadDigest(string packId, string sha256, CancellationToken cancellationToken = default) =>
        Open(packId, cancellationToken).ReadDigest(sha256, cancellationToken);

    /// <summary>Pack IDs that have a published index, in ordinal order. Unknown files in the pack directory are
    /// never reported or removed.</summary>
    public IReadOnlyList<string> List(CancellationToken cancellationToken = default)
    {
        using var gate = Enter(exclusive: false, cancellationToken);
        var ids = new List<string>();
        foreach (string path in Directory.EnumerateFiles(packs, "*", ReFS.AllEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryOwnedName(Path.GetFileName(path), ".index", out string id)) continue;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            ids.Add(id);
        }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>Deletes every pack whose ID is not in <paramref name="livePackIds"/>, plus stale temporary files.
    /// All IDs are validated before anything is deleted. Indexes are removed before pack data, so an interrupted
    /// collection can only leak data files that the next collection removes. Unknown files are left alone.</summary>
    public SmallPackCollection Collect(IEnumerable<string> livePackIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(livePackIds);
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in livePackIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (id == null || !IsPackId(id)) throw new ArgumentException("Invalid pack ID: " + id, nameof(livePackIds));
            live.Add(id);
        }
        using var gate = Enter(exclusive: true, cancellationToken);
        var indexes = new List<(string Path, long Length)>();
        var data = new List<(string Path, long Length)>();
        var temporary = new List<(string Path, long Length)>();
        foreach (string path in Directory.EnumerateFiles(packs, "*", ReFS.AllEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (IsTempName(name)) temporary.Add((path, new FileInfo(path).Length));
            else if (TryOwnedName(name, ".index", out string indexId) && !live.Contains(indexId)) indexes.Add((path, new FileInfo(path).Length));
            else if (TryOwnedName(name, ".pack", out string packId) && !live.Contains(packId)) data.Add((path, new FileInfo(path).Length));
        }
        int removedIndexes = 0, removedPacks = 0, removedTemporary = 0;
        long removedBytes = 0;
        foreach (var (path, length) in indexes) if (RemoveOwnedFile(path)) { removedIndexes++; removedBytes += length; }
        foreach (var (path, length) in data) if (RemoveOwnedFile(path)) { removedPacks++; removedBytes += length; }
        foreach (var (path, length) in temporary) if (RemoveOwnedFile(path)) { removedTemporary++; removedBytes += length; }
        return new(removedPacks, removedIndexes, removedTemporary, removedBytes);
    }

    private SmallPackReader LoadReader(string packId, CancellationToken ct)
    {
        var index = DecodeIndex(packId, ReadFile(IndexPath(packId), Options.MaxIndexBytes, ct));
        CheckPackFile(packId, index.DataLength);
        return new SmallPackReader(this, index);
    }

    private sealed class PackBuilder
    {
        internal PackBuilder(SmallPackStore store, string id)
        {
            Id = id;
            TempPath = Path.Combine(store.packs, "." + id + ".pack.tmp");
            Stream = new FileStream(TempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
        }

        internal string Id { get; }
        internal string TempPath { get; }
        internal FileStream Stream { get; }
        internal List<SmallPackEntry> Entries { get; } = [];
        internal Dictionary<string, SmallPackEntry> ByDigest { get; } = new(StringComparer.Ordinal);
        internal long Offset;
        internal long IndexBytes = IndexHeaderBytes;
        internal long LogicalBytes;
        internal long DeduplicatedBytes;

        internal void Append(string path, string digest, int pathBytes, ReadOnlySpan<byte> stored, SmallPackCompression compression, int length)
        {
            Stream.Write(stored);
            var entry = new SmallPackEntry(path, digest, Offset, length, stored.Length, compression);
            Entries.Add(entry);
            ByDigest.Add(digest, entry);
            Offset += stored.Length;
            IndexBytes += EntryHeaderBytes + pathBytes;
            LogicalBytes += length;
        }

        internal void Share(string path, SmallPackEntry slice, int pathBytes)
        {
            Entries.Add(new SmallPackEntry(path, slice.Sha256, slice.Offset, slice.Length, slice.StoredLength, slice.Compression));
            IndexBytes += EntryHeaderBytes + pathBytes;
            LogicalBytes += slice.Length;
            DeduplicatedBytes += slice.Length;
        }

        internal void Abort()
        {
            Stream.Dispose();
            TryDelete(TempPath);
        }
    }
}

/// <summary>Validated index snapshot of one pack. Reading opens the pack file under a shared lock and verifies
/// both the slice length and its SHA-256; nothing is trusted from the index alone.</summary>
public sealed class SmallPackReader
{
    private readonly SmallPackStore store;
    private readonly SmallPackIndex index;

    internal SmallPackReader(SmallPackStore store, SmallPackIndex index)
    {
        this.store = store;
        this.index = index;
        Entries = Array.AsReadOnly(index.Entries);
    }

    public string PackId => index.PackId;
    /// <summary>Declared and verified length of the pack data file.</summary>
    public long DataLength => index.DataLength;
    public IReadOnlyList<SmallPackEntry> Entries { get; }

    /// <summary>Looks an entry up by normalized relative path. A malformed or escaping path throws.</summary>
    public bool TryGet(string path, [NotNullWhen(true)] out SmallPackEntry? entry)
    {
        string normalized = SmallPackStore.CheckPath(path, store.Options.MaxPathBytes);
        if (!index.ByPath.TryGetValue(normalized, out int at))
        {
            entry = null;
            return false;
        }
        entry = index.Entries[at];
        return true;
    }

    /// <summary>Looks up the first entry with this content digest. A malformed digest throws.</summary>
    public bool TryGetDigest(string sha256, [NotNullWhen(true)] out SmallPackEntry? entry)
    {
        string digest = SmallPackStore.CheckDigest(sha256);
        if (!index.ByDigest.TryGetValue(digest, out int at))
        {
            entry = null;
            return false;
        }
        entry = index.Entries[at];
        return true;
    }

    public byte[] Read(string path, CancellationToken cancellationToken = default) =>
        Read(Locate(path), cancellationToken);

    public byte[] ReadDigest(string sha256, CancellationToken cancellationToken = default) =>
        Read(LocateDigest(sha256), cancellationToken);

    /// <summary>Reads one slice with the already loaded index. Bounds, storage length and SHA-256 are still
    /// verified against the entry, so a forged entry can only produce content whose digest it names.</summary>
    public byte[] Read(SmallPackEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        using var gate = store.Enter(exclusive: false, cancellationToken);
        return store.ReadEntry(index.PackId, index.DataLength, entry, cancellationToken);
    }

    private SmallPackEntry Locate(string path) =>
        TryGet(path, out var entry) ? entry : throw new FileNotFoundException("Small pack entry not found: " + path, path);

    private SmallPackEntry LocateDigest(string sha256) =>
        TryGetDigest(sha256, out var entry) ? entry : throw new FileNotFoundException("Small pack digest not found: " + sha256, sha256);
}
