using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

/// <summary>Extent-layer primitives on top of the chunk store. They reuse the private recipe layout and chunk
/// objects instead of restating chunk rules: a recipe is an immutable ordered chunk list, and every extent is a
/// contiguous slice of one recipe. Callers must already hold the store gate.</summary>
public sealed partial class ChunkStore
{
    /// <summary>Chunk size bounds recorded in one recipe entry.</summary>
    internal const int MinChunk = Min;
    internal const int MaxChunk = Max;

    /// <summary>Length and digest of one stored recipe record.</summary>
    internal readonly record struct ChunkRef(int Length, string Digest);

    /// <summary>Takes the store gate. Extent operations hold it across chunk, manifest and root publication.</summary>
    internal FileStream Gate(CancellationToken ct) => Lock(ct);

    /// <summary>Reads and structurally validates every chunk record of one immutable recipe. Chunk bytes are not
    /// read, so a recipient must authenticate the records through the slice root held by a manifest.</summary>
    internal ChunkRef[] RecipeChunks(string recipe, CancellationToken ct)
    {
        if (!ReFS.IsDigest(recipe)) throw new InvalidDataException("Invalid recipe name.");
        using var file = File.OpenRead(ObjectPath("recipes", recipe, false));
        long bytes = file.Length;
        if (bytes % RecordSize != 0 || bytes / RecordSize > int.MaxValue) throw new InvalidDataException("Invalid recipe length.");
        int count = (int)(bytes / RecordSize);
        var records = new ChunkRef[count];
        Span<byte> record = stackalloc byte[RecordSize];
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            file.ReadExactly(record);
            int size = BinaryPrimitives.ReadInt32LittleEndian(record);
            if (size <= 0 || size > Max || (size < Min && i + 1 < count)) throw new InvalidDataException("Invalid chunk length.");
            records[i] = new(size, Convert.ToHexString(record[4..]));
        }
        return records;
    }

    /// <summary>Recomputes the ordered Merkle root and byte length of one chunk slice. Comparing the result with
    /// the slice root recorded in a manifest authenticates every chunk digest of the slice without reading data.</summary>
    internal (string Root, long Length) SliceRoot(ChunkRef[] records, int first, int count)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (first < 0 || count <= 0 || first > records.Length - count) throw new InvalidDataException("Invalid chunk slice.");
        var merkle = new Merkle();
        Span<byte> record = stackalloc byte[RecordSize];
        for (int i = first; i < first + count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(record, records[i].Length);
            Convert.FromHexString(records[i].Digest).CopyTo(record[4..]);
            merkle.Add(record);
        }
        return (merkle.Root(), merkle.Length);
    }

    /// <summary>Streams bytes [offset, offset+bytes) of one chunk slice to output. Every chunk read is verified
    /// against its record digest. The caller authenticates the records with SliceRoot and bounds the range; chunks
    /// outside the range are never opened, so a partial range cannot verify a whole-file digest.</summary>
    internal void ReplayChunks(ChunkRef[] records, long offset, long bytes, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(output);
        long length = 0;
        foreach (var record in records) length = checked(length + record.Length);
        if (offset < 0 || bytes < 0 || bytes > length - offset) throw new ArgumentOutOfRangeException(nameof(offset));
        if (bytes == 0) return;
        byte[] data = ArrayPool<byte>.Shared.Rent((int)Math.Min(Max, length));
        Span<byte> digest = stackalloc byte[32];
        try
        {
            long position = 0;
            foreach (var (size, id) in records)
            {
                ct.ThrowIfCancellationRequested();
                long end = position + size;
                if (end > offset && position < offset + bytes)
                {
                    var chunk = data.AsSpan(0, size);
                    using (var file = File.OpenRead(ObjectPath("chunks", id, false)))
                    {
                        if (file.Length != size) throw new InvalidDataException("Truncated chunk: " + id);
                        file.ReadExactly(chunk);
                    }
                    SHA256.HashData(chunk, digest);
                    if (!digest.SequenceEqual(Convert.FromHexString(id))) throw new InvalidDataException("Damaged chunk: " + id);
                    int from = (int)Math.Max(offset - position, 0);
                    int to = (int)Math.Min(size, offset + bytes - position);
                    output.Write(chunk[from..to]);
                }
                position = end;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    /// <summary>Deletes recipe and chunk objects outside the live sets, then removes staging recipes of interrupted
    /// writes. Recipes are retired first, so interruption can only leak objects. Callers hold the gate and have
    /// authenticated the live sets.</summary>
    internal ChunkCollection SweepLocked(HashSet<string> recipes, HashSet<string> chunks, CancellationToken ct)
    {
        var retired = Sweep("recipes", recipes);
        var removed = Sweep("chunks", chunks);
        foreach (string temp in Directory.EnumerateFiles(root, ".recipe-*.tmp"))
            if (Guid.TryParseExact(Path.GetFileName(temp)[8..^4], "N", out _)) { ReFS.NoLinks(temp); File.Delete(temp); }
        return new(retired.Count, removed.Count, removed.Bytes);

        (int Count, long Bytes) Sweep(string area, HashSet<string> live)
        {
            int count = 0;
            long bytes = 0;
            string folder = Path.Combine(root, area);
            ReFS.NoLinks(folder);
            foreach (string shard in Directory.EnumerateDirectories(folder))
            {
                ct.ThrowIfCancellationRequested();
                ReFS.NoLinks(shard);
                string prefix = Path.GetFileName(shard);
                if (prefix.Length != 2) continue;
                foreach (string path in Directory.EnumerateFiles(shard))
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(path);
                    if (!ReFS.IsDigest(name) || !name.StartsWith(prefix, StringComparison.Ordinal) || live.Contains(name)) continue;
                    ReFS.NoLinks(path);
                    bytes = checked(bytes + new FileInfo(path).Length);
                    File.Delete(path);
                    count++;
                }
            }
            return (count, bytes);
        }
    }
}
